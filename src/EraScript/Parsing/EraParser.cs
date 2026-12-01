using System.Globalization;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Semantics;
using Pidgin;
using Pidgin.Expression;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

/// <summary>
/// 基于 <c>Pidgin</c>（Parser Combinators）的 EraScript 语法解析器。
/// 消费 <see cref="EraLexer"/> 产出的 <see cref="EraToken"/> 序列，构建不可变强类型 AST。
/// </summary>
public static partial class EraParser
{
    [ThreadStatic]
    private static IReadOnlySet<string>? _activeCustomConfigKinds;

    private static bool IsActiveConfigKind(string name) =>
        BuiltInConfigKinds.Contains(name) || (_activeCustomConfigKinds?.Contains(name) ?? false);

    private static Parser<EraToken, EraToken> Tok(EraTokenKind kind) =>
        Token(t => t.Kind == kind).Labelled(kind.ToString());

    /// <summary>
    /// 表达式与参数/变量位允许的标识符（所有 .erc 领域名如 item/chara/flag/location/game/talent/include/defaults 均已为普通 Identifier，零关键字冲突）。
    /// </summary>
    private static Parser<EraToken, EraToken> ExprIdent =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial)
            .Labelled("identifier");

    private static Parser<EraToken, EraToken> IdentOrKeywordAsName =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial
            or EraTokenKind.From or EraTokenKind.Of
            or EraTokenKind.When or EraTokenKind.With)
            .Labelled("identifier");

    private static readonly Parser<EraToken, Unit> OptionalSemi =
        Tok(EraTokenKind.Semicolon).Optional().IgnoreResult();

    private static readonly Parser<EraToken, EraTypeRef> TypeRefParser = BuildTypeRefParser();
    private static readonly Parser<EraToken, EraExpr> ExprParser;
    private static readonly Parser<EraToken, EraStmt> StmtParser;
    private static readonly Parser<EraToken, BlockStmt> BlockParser;
    private static readonly Parser<EraToken, IReadOnlyList<EraAttribute>> AttributesParser;
    private static readonly Parser<EraToken, IReadOnlyList<EraDecl>> FileDeclsParser;
    private static readonly Parser<EraToken, (EraDecl Decl, int EndOffset)> SingleTopLevelDeclParser;
    private static readonly Parser<EraToken, (EraStmt Stmt, int EndOffset)> SingleStmtWithOffsetParser;
    private static readonly Parser<EraToken, (
        IReadOnlyList<EraAttribute> Attrs,
        bool IsExport,
        EraToken Name,
        IReadOnlyList<EraTypeParam>? TypeParams,
        IReadOnlyList<EraParam> Params,
        EraTypeRef? ReturnType,
        EraToken OpenBrace,
        int BodyStartOffset)> FunctionHeaderBeforeBraceParser;

    static EraParser()
    {
        Parser<EraToken, EraExpr>? exprRef = null;
        Parser<EraToken, EraStmt>? stmtRef = null;
        Parser<EraToken, BlockStmt>? blockRef = null;

        var lazyExpr = Rec(() => exprRef!);
        var lazyStmt = Rec(() => stmtRef!);
        var lazyBlock = Rec(() => blockRef!);

        // 函数/特性参数：支持命名参数 name: expr、.erc 符号实参 enum（如 set_kind(enum)）或位置参数 expr
        var callArg = OneOf(
            Try(IdentOrKeywordAsName.Before(Tok(EraTokenKind.Colon)).Then(lazyExpr,
                (name, val) => new EraCallArg(name.Text, val, name.Span.Merge(val.Span)))),
            Try(Tok(EraTokenKind.Enum).Before(Lookahead(OneOf(Tok(EraTokenKind.RParen), Tok(EraTokenKind.Comma))))
                .Select(tok => new EraCallArg(null, new IdentExpr("enum", tok.Span), tok.Span))),
            lazyExpr.Select(val => new EraCallArg(null, val, val.Span)));

        var argList = callArg.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))
            .Select(xs => (IReadOnlyList<EraCallArg>)xs.ToArray());

        // 对象字面量条目：{ a: 1, b, ...spread }（用于 record with { ... } 保持统一冒号语法）
        var objEntry = OneOf(
            Tok(EraTokenKind.Spread).Then(lazyExpr,
                (sp, val) => new ObjectEntry(true, null, val, sp.Span.Merge(val.Span))),
            Try(OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral))
                .Before(Tok(EraTokenKind.Colon))
                .Then(lazyExpr, (k, v) => new ObjectEntry(false, k.Text, v, k.Span.Merge(v.Span)))),
            ExprIdent.Select(k =>
                new ObjectEntry(false, k.Text, new IdentExpr(k.Text, k.Span), k.Span)));

        // 对象/Lua 表条目：{ a = 1, ["k"] = 2, b: 3, c, ...spread }
        var tableEntry = OneOf(
            Tok(EraTokenKind.Spread).Then(lazyExpr,
                (sp, val) => new ObjectEntry(true, null, val, sp.Span.Merge(val.Span))),
            Try(Tok(EraTokenKind.StringLiteral)
                .Between(Tok(EraTokenKind.LBracket), Tok(EraTokenKind.RBracket))
                .Before(Tok(EraTokenKind.Assign))
                .Then(lazyExpr, (k, v) => new ObjectEntry(false, k.Text, v, k.Span.Merge(v.Span)))),
            Try(OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral))
                .Before(OneOf(Tok(EraTokenKind.Colon), Tok(EraTokenKind.Assign)))
                .Then(lazyExpr, (k, v) => new ObjectEntry(false, k.Text, v, k.Span.Merge(v.Span)))),
            ExprIdent.Select(k =>
                new ObjectEntry(false, k.Text, new IdentExpr(k.Text, k.Span), k.Span)));

        var luaArrayTable = Try(Map(
            (open, elems, close) => (EraExpr)new ArrayLiteralExpr(elems.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBrace),
            lazyExpr.Select(e => new ArrayElement(false, e))
                .SeparatedAtLeastOnce(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon)))
                .Before(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon)).Optional()),
            Tok(EraTokenKind.RBrace)));

        var objLiteral = OneOf(
            Try(Map(
                (open, entries, close) => (EraExpr)new ObjectLiteralExpr(entries.ToArray(), open.Span.Merge(close.Span)),
                Tok(EraTokenKind.LBrace),
                tableEntry.SeparatedAndOptionallyTerminated(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon))),
                Tok(EraTokenKind.RBrace))),
            luaArrayTable);

        // 数组字面量 & 列表推导 [expr for x of xs if cond]
        var listComp = Try(Map(
            (open, proj, _, varTok, _, iter, cond, close) => (EraExpr)new ListCompExpr(
                proj,
                varTok.Text,
                iter,
                cond.GetValueOrDefault(),
                open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBracket),
            lazyExpr,
            Tok(EraTokenKind.For),
            ExprIdent,
            Tok(EraTokenKind.Of),
            lazyExpr,
            Tok(EraTokenKind.If).Then(lazyExpr).Optional(),
            Tok(EraTokenKind.RBracket)));

        var arrayElement = OneOf(
            Tok(EraTokenKind.Spread).Then(lazyExpr, (_, e) => new ArrayElement(true, e)),
            lazyExpr.Select(e => new ArrayElement(false, e)));

        var arrayLiteral = Map(
            (open, elems, close) => (EraExpr)new ArrayLiteralExpr(elems.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBracket),
            arrayElement.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBracket));

        // 参数声明（支持 C# 风格 `int x` 或 TS 风格 `x: int` 或无类型 `x`）
        var paramParser = BuildParamParser(lazyExpr, allowAccessModifier: false);
        var ctorParamParser = BuildParamParser(lazyExpr, allowAccessModifier: true);

        // 短箭头函数：x => expr / (a, b) => { ... }
        var arrowBody = OneOf(
            lazyBlock.Select(b => (Expr: (EraExpr?)null, Block: (BlockStmt?)b)),
            lazyExpr.Select(e => (Expr: (EraExpr?)e, Block: (BlockStmt?)null)));

        var singleParamArrow = Try(Map(
            (id, _, body) => (EraExpr)new ArrowFnExpr(
                [new EraParam(id.Text, null, null, null, false, id.Span)],
                body.Expr,
                body.Block,
                id.Span),
            ExprIdent,
            Tok(EraTokenKind.Arrow),
            arrowBody));

        var multiParamArrow = Try(Map(
            (open, ps, _, _, body) => (EraExpr)new ArrowFnExpr(
                ps.ToArray(),
                body.Expr,
                body.Block,
                open.Span),
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Arrow),
            arrowBody));

        // if 表达式：if (cond) { ... } else { ... }
        var ifExpr = Try(Map(
            (kw, cond, thenBlk, _, elseBlk) => (EraExpr)new IfExpr(cond, thenBlk, elseBlk, kw.Span.Merge(elseBlk.Span)),
            Tok(EraTokenKind.If),
            lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
            lazyBlock,
            Tok(EraTokenKind.Else),
            lazyBlock));

        // 泛型实参列表：<int, string>
        var typeArgList = TypeRefParser
            .SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater))
            .Select(xs => (IReadOnlyList<EraTypeRef>)xs.ToArray());

        // 泛型形参列表：<T, U: IComparable>
        var typeParam = Map(
            (name, constraint) => new EraTypeParam(name.Text, constraint.GetValueOrDefault(), name.Span),
            Tok(EraTokenKind.Identifier),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional());

        var typeParamList = typeParam
            .SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater))
            .Select(xs => (IReadOnlyList<EraTypeParam>)xs.ToArray());

        // new ClassName<T>(args) / new ClassName(args)
        var newExpr = Map(
            (kw, typeTok, typeArgs, args) => (EraExpr)new NewExpr(typeTok.Text, args, kw.Span, typeArgs.GetValueOrDefault()),
            Tok(EraTokenKind.New),
            Tok(EraTokenKind.Identifier),
            typeArgList.Optional(),
            argList);

        // Jai 风格编译期求值表达式：#run expr
        var comptimeRunExpr = Map(
            (kw, expr) => (EraExpr)new ComptimeRunExpr(expr, kw.Span.Merge(expr.Span)),
            Tok(EraTokenKind.HashRun),
            lazyExpr);

        // Lua 匿名函数表达式：function(a, b) return a + b end
        var luaEndBlock = Map(
            (stmts, endTok) => new BlockStmt(stmts.ToArray(), endTok.Span),
            lazyStmt.Many(),
            Tok(EraTokenKind.End));

        var luaAnonFunc = Map(
            (kw, _, ps, _, _, body) => (EraExpr)new ArrowFnExpr(ps.ToArray(), null, body, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OneOf(lazyBlock, luaEndBlock));

        Parser<EraToken, EraExpr>? matchExprRef = null;
        var lazyMatchExpr = Rec(() => matchExprRef!);

        // 基础原子表达式
        var primary = OneOf(
            Tok(EraTokenKind.IntLiteral).Select(t => (EraExpr)new IntLiteralExpr(ParseInt(t.Text), t.Span)),
            Tok(EraTokenKind.FloatLiteral).Select(t => (EraExpr)new FloatLiteralExpr(double.Parse(t.Text, CultureInfo.InvariantCulture), t.Span)),
            Tok(EraTokenKind.StringLiteral).Select(t => (EraExpr)new StringLiteralExpr(t.Text, t.Span)),
            Tok(EraTokenKind.TemplateString).Select(ParseTemplateString),
            Tok(EraTokenKind.True).Select(t => (EraExpr)new BoolLiteralExpr(true, t.Span)),
            Tok(EraTokenKind.False).Select(t => (EraExpr)new BoolLiteralExpr(false, t.Span)),
            Tok(EraTokenKind.Null).Select(t => (EraExpr)new NullLiteralExpr(t.Span)),
            Tok(EraTokenKind.This).Select(t => (EraExpr)new ThisExpr(t.Span)),
            comptimeRunExpr,
            newExpr,
            luaAnonFunc,
            ifExpr,
            lazyMatchExpr,
            singleParamArrow,
            multiParamArrow,
            listComp,
            arrayLiteral,
            objLiteral,
            lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
            ExprIdent.Select(t => (EraExpr)new IdentExpr(t.Text, t.Span)));

        // 模式解析（供 C# switch 表达式使用）
        Parser<EraToken, EraPattern>? patternRef = null;
        var lazyPattern = Rec(() => patternRef!);

        var patternConst = OneOf(
            Tok(EraTokenKind.IntLiteral).Select(t => (EraExpr)new IntLiteralExpr(ParseInt(t.Text), t.Span)),
            Tok(EraTokenKind.FloatLiteral).Select(t => (EraExpr)new FloatLiteralExpr(double.Parse(t.Text, CultureInfo.InvariantCulture), t.Span)),
            Tok(EraTokenKind.StringLiteral).Select(t => (EraExpr)new StringLiteralExpr(t.Text, t.Span)),
            Tok(EraTokenKind.True).Select(t => (EraExpr)new BoolLiteralExpr(true, t.Span)),
            Tok(EraTokenKind.False).Select(t => (EraExpr)new BoolLiteralExpr(false, t.Span)),
            Tok(EraTokenKind.Null).Select(t => (EraExpr)new NullLiteralExpr(t.Span)),
            Tok(EraTokenKind.Minus).Then(Tok(EraTokenKind.IntLiteral),
                (m, t) => (EraExpr)new IntLiteralExpr(-ParseInt(t.Text), m.Span.Merge(t.Span))));

        var relOp = OneOf(
            Tok(EraTokenKind.LessEqual),
            Tok(EraTokenKind.GreaterEqual),
            Tok(EraTokenKind.Less),
            Tok(EraTokenKind.Greater));

        var propPatternEntry = Map(
            (name, _, pat) => new PropertyPatternEntry(name.Text, pat, name.Span.Merge(pat.Span)),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.Colon),
            lazyPattern);

        var singlePattern = OneOf(
            Try(Tok(EraTokenKind.Identifier).Where(t => t.Text == "_"))
                .Select(t => (EraPattern)new WildcardPattern(t.Span)),
            Map((op, val) => (EraPattern)new RelationalPattern(op.Text, val, op.Span.Merge(val.Span)), relOp, patternConst),
            Map((open, entries, close) => (EraPattern)new PropertyPattern(entries.ToArray(), open.Span.Merge(close.Span)),
                Tok(EraTokenKind.LBrace),
                propPatternEntry.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
                Tok(EraTokenKind.RBrace)),
            Try(Map(
                (start, op, end) => (EraPattern)new RangePattern(start, end, op.Kind == EraTokenKind.RangeInclusive, start.Span.Merge(end.Span)),
                patternConst,
                OneOf(Tok(EraTokenKind.Range), Tok(EraTokenKind.RangeInclusive)),
                patternConst)),
            Try(Map(
                (enumTok, _, memTok) => (EraPattern)new EnumPattern(enumTok.Text, memTok.Text, enumTok.Span.Merge(memTok.Span)),
                Tok(EraTokenKind.Identifier),
                Tok(EraTokenKind.Dot),
                IdentOrKeywordAsName)),
            patternConst.Select(c => (EraPattern)new ConstantPattern(c, c.Span)));

        patternRef = singlePattern.SeparatedAtLeastOnce(Tok(EraTokenKind.Bar)).Select(ps =>
        {
            var arr = ps.ToArray();
            return arr.Length == 1
                ? arr[0]
                : (EraPattern)new OrPattern(arr, arr[0].Span.Merge(arr[^1].Span));
        });

        var switchGuard = OneOf(
            Try(Tok(EraTokenKind.Identifier).Before(Lookahead(OneOf(Tok(EraTokenKind.Arrow), Tok(EraTokenKind.Colon)))))
                .Select(id => (EraExpr)new IdentExpr(id.Text, id.Span)),
            lazyExpr);

        var switchArm = Map(
            (pat, guard, _, res) => new SwitchArm(pat, guard.GetValueOrDefault(), res, pat.Span.Merge(res.Span)),
            lazyPattern,
            Tok(EraTokenKind.When).Then(switchGuard).Optional(),
            Tok(EraTokenKind.Arrow),
            lazyExpr);

        // 上下文关键字 match 表达式：match (#complete)? (subject) { pat => expr, ... }
        // 仅在 `(expr) {` 紧随其后时才提交，绝不影响变量或函数名 `match(...)`
        matchExprRef = Map(
            (hdr, _, arms, close) => (EraExpr)new SwitchExpr(hdr.subject, arms.ToArray(), hdr.kw.Span.Merge(close.Span), hdr.complete.HasValue),
            Try(Map(
                (kw, complete, subject) => (kw, complete, subject),
                Tok(EraTokenKind.Identifier).Where(t => t.Text == "match"),
                Tok(EraTokenKind.HashComplete).Optional(),
                lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)))
                .Before(Lookahead(Tok(EraTokenKind.LBrace)))),
            Tok(EraTokenKind.LBrace),
            switchArm.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace));

        // 后缀操作链：.member / ?.member / (args) / ?.(args) / [idx] / [^idx] / [a..b] / switch { ... } / with { ... }
        var postfixMember = Map(
            (op, name) => (Func<EraExpr, EraExpr>)(target =>
                new MemberExpr(target, name.Text, op.Kind == EraTokenKind.QuestionDot, target.Span.Merge(name.Span))),
            Try(OneOf(Tok(EraTokenKind.Dot), Tok(EraTokenKind.QuestionDot)).Before(Lookahead(IdentOrKeywordAsName))),
            IdentOrKeywordAsName);

        var postfixOptCall = Map(
            (_, args) => (Func<EraExpr, EraExpr>)(target => new CallExpr(target, args, true, target.Span)),
            Try(Tok(EraTokenKind.QuestionDot).Before(Lookahead(Tok(EraTokenKind.LParen)))),
            argList);

        var postfixGenericCall = Map(
            (typeArgs, args) => (Func<EraExpr, EraExpr>)(target => new CallExpr(target, args, false, target.Span, typeArgs)),
            Try(typeArgList.Before(Lookahead(Tok(EraTokenKind.LParen)))),
            argList);

        var postfixCall = argList.Select(args =>
            (Func<EraExpr, EraExpr>)(target => new CallExpr(target, args, false, target.Span)));

        // Lua 冒号方法调用：obj:method(args)（要求 ':' 紧贴方法名，绝不与三元 `cond ? a : fn(x)` 冲突）
        var postfixColonCall = Map(
            (hdr, args) => (Func<EraExpr, EraExpr>)(target =>
                new CallExpr(
                    new MemberExpr(target, hdr.name.Text, false, target.Span.Merge(hdr.name.Span)),
                    args,
                    false,
                    target.Span.Merge(hdr.name.Span),
                    IsColonCall: true)),
            Try(Tok(EraTokenKind.Colon)
                .Then(IdentOrKeywordAsName, (c, name) => (c, name))
                .Where(x => x.c.Span.Line == x.name.Span.Line && x.c.Span.Column + 1 == x.name.Span.Column)
                .Before(Lookahead(Tok(EraTokenKind.LParen)))),
            argList);

        var postfixSlice = Try(Map(
            (open, start, _, end, close) => (Func<EraExpr, EraExpr>)(target =>
                new SliceExpr(target, start.GetValueOrDefault(), end.GetValueOrDefault(), target.Span.Merge(close.Span))),
            Tok(EraTokenKind.LBracket),
            lazyExpr.Optional(),
            Tok(EraTokenKind.Range),
            lazyExpr.Optional(),
            Tok(EraTokenKind.RBracket)));

        var postfixIndex = Map(
            (open, fromEnd, idx, close) => (Func<EraExpr, EraExpr>)(target =>
                !fromEnd.HasValue && idx is BinaryExpr { Operator: ".." } rangeBin
                    ? new SliceExpr(target, rangeBin.Left, rangeBin.Right, target.Span.Merge(close.Span))
                    : new IndexExpr(target, idx, fromEnd.HasValue, target.Span.Merge(close.Span))),
            Tok(EraTokenKind.LBracket),
            Tok(EraTokenKind.Caret).Optional(),
            lazyExpr,
            Tok(EraTokenKind.RBracket));

        var postfixSwitch = Map(
            (hdr, _, arms, close) => (Func<EraExpr, EraExpr>)(target =>
                new SwitchExpr(target, arms.ToArray(), target.Span.Merge(close.Span), hdr.HasValue)),
            Try(Tok(EraTokenKind.Switch)
                .Then(Tok(EraTokenKind.HashComplete).Optional())
                .Before(Lookahead(Tok(EraTokenKind.LBrace)))),
            Tok(EraTokenKind.LBrace),
            switchArm.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace));

        // record / object 不可变拷贝：r1 with { rank: "S" }（统一使用 : 键值语法）
        var postfixWith = Map(
            (kw, _, entries, close) => (Func<EraExpr, EraExpr>)(target =>
                new WithCopyExpr(target, entries.ToArray(), target.Span.Merge(close.Span))),
            Tok(EraTokenKind.With),
            Tok(EraTokenKind.LBrace),
            objEntry.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace));

        var postfixTerm = primary.Then(
            OneOf(postfixMember, postfixOptCall, postfixColonCall, postfixGenericCall, postfixCall, postfixSlice, postfixIndex, postfixSwitch, postfixWith).Many(),
            (head, ops) =>
            {
                var cur = head;
                foreach (var op in ops)
                {
                    cur = op(cur);
                }

                return cur;
            });

        // 利用 Pidgin ExpressionParser.Build 构建清晰运算符优先级表
        static Func<EraExpr, EraExpr, EraExpr> Bin(string op) =>
            (l, r) => new BinaryExpr(op, l, r, l.Span.Merge(r.Span));

        static Func<EraExpr, EraExpr, EraExpr> CmpBin(string op) =>
            (l, r) =>
            {
                if (l is BinaryExpr prev && prev.Operator is "<" or "<=" or ">" or ">=")
                {
                    return new ChainedComparisonExpr([prev.Left, prev.Right, r], [prev.Operator, op], l.Span.Merge(r.Span));
                }

                if (l is ChainedComparisonExpr chain)
                {
                    return new ChainedComparisonExpr(
                        [.. chain.Operands, r],
                        [.. chain.Operators, op],
                        l.Span.Merge(r.Span));
                }

                return new BinaryExpr(op, l, r, l.Span.Merge(r.Span));
            };

        var isNullPostfix = OneOf(
            Try(Tok(EraTokenKind.Is).Then(Tok(EraTokenKind.Not)).Then(Tok(EraTokenKind.Null)))
                .Select(_ => (Func<EraExpr, EraExpr>)(e => new IsNullExpr(e, true, e.Span))),
            Try(Tok(EraTokenKind.Is).Then(Tok(EraTokenKind.Null)))
                .Select(_ => (Func<EraExpr, EraExpr>)(e => new IsNullExpr(e, false, e.Span))));

        var coreExpr = ExpressionParser.Build<EraToken, EraExpr>(
            postfixTerm,
            [
                Operator.PrefixChainable(
                    Tok(EraTokenKind.Bang).Select(_ => (Func<EraExpr, EraExpr>)(e => new UnaryExpr("!", e, e.Span))),
                    Tok(EraTokenKind.Not).Select(_ => (Func<EraExpr, EraExpr>)(e => new UnaryExpr("!", e, e.Span))),
                    Tok(EraTokenKind.Hash).Select(_ => (Func<EraExpr, EraExpr>)(e => new UnaryExpr("#", e, e.Span))),
                    Tok(EraTokenKind.Minus).Select(_ => (Func<EraExpr, EraExpr>)(e => new UnaryExpr("-", e, e.Span)))),
                Operator.InfixL(Tok(EraTokenKind.Star).Select(_ => Bin("*")))
                    .And(Operator.InfixL(Tok(EraTokenKind.Slash).Select(_ => Bin("/"))))
                    .And(Operator.InfixL(Tok(EraTokenKind.Percent).Select(_ => Bin("%")))),
                Operator.InfixL(Tok(EraTokenKind.Plus).Select(_ => Bin("+")))
                    .And(Operator.InfixL(Tok(EraTokenKind.Minus).Select(_ => Bin("-")))),
                Operator.InfixR(Tok(EraTokenKind.Range).Select(_ => Bin(".."))),
                Operator.InfixL(Tok(EraTokenKind.Less).Select(_ => CmpBin("<")))
                    .And(Operator.InfixL(Tok(EraTokenKind.LessEqual).Select(_ => CmpBin("<="))))
                    .And(Operator.InfixL(Tok(EraTokenKind.Greater).Select(_ => CmpBin(">"))))
                    .And(Operator.InfixL(Tok(EraTokenKind.GreaterEqual).Select(_ => CmpBin(">=")))),
                Operator.Postfix(isNullPostfix),
                Operator.InfixL(Tok(EraTokenKind.Equal).Select(_ => Bin("==")))
                    .And(Operator.InfixL(Tok(EraTokenKind.NotEqual).Select(_ => Bin("!="))))
                    .And(Operator.InfixL(Tok(EraTokenKind.In).Select(_ =>
                        (Func<EraExpr, EraExpr, EraExpr>)((l, r) => new InExpr(l, r, false, l.Span.Merge(r.Span))))))
                    .And(Operator.InfixL(Try(Tok(EraTokenKind.Not).Then(Tok(EraTokenKind.In))).Select(_ =>
                        (Func<EraExpr, EraExpr, EraExpr>)((l, r) => new InExpr(l, r, true, l.Span.Merge(r.Span)))))),
                Operator.InfixL(Tok(EraTokenKind.And).Select(_ => Bin("&&"))),
                Operator.InfixL(Tok(EraTokenKind.Or).Select(_ => Bin("||"))),
                Operator.InfixR(Tok(EraTokenKind.Coalesce).Select(_ => Bin("??"))),
                Operator.InfixL(Tok(EraTokenKind.Pipe).Select(_ =>
                    (Func<EraExpr, EraExpr, EraExpr>)((l, r) => new PipeExpr(l, r, l.Span.Merge(r.Span))))),
            ]);

        // 三元运算符 ?: 与赋值运算符 = / += / -= / *= / /= / ??=
        var ternaryExpr = coreExpr.Then(
            Map((t, _, f) => (t, f),
                Tok(EraTokenKind.Question).Then(lazyExpr),
                Tok(EraTokenKind.Colon),
                lazyExpr).Optional(),
            (cond, branch) => branch.HasValue
                ? new ConditionalExpr(cond, branch.Value.t, branch.Value.f, cond.Span.Merge(branch.Value.f.Span))
                : cond);

        var assignOp = OneOf(
            Tok(EraTokenKind.Assign),
            Tok(EraTokenKind.PlusAssign),
            Tok(EraTokenKind.MinusAssign),
            Tok(EraTokenKind.StarAssign),
            Tok(EraTokenKind.SlashAssign),
            Tok(EraTokenKind.CoalesceAssign));

        exprRef = ternaryExpr.Then(
            assignOp.Then(lazyExpr, (op, val) => (op.Text, val)).Optional(),
            (lhs, rhs) => rhs.HasValue
                ? new AssignExpr(rhs.Value.Text, lhs, rhs.Value.val, lhs.Span.Merge(rhs.Value.val.Span))
                : lhs);

        // ==================== 语句解析 ====================

        blockRef = Map(
            (open, stmts, close) => new BlockStmt(stmts.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBrace),
            lazyStmt.Many(),
            Tok(EraTokenKind.RBrace));

        var varKeyword = OneOf(Tok(EraTokenKind.Let), Tok(EraTokenKind.Const), Tok(EraTokenKind.Local));

        var destructureObjStmt = Try(Map(
            (kw, _, names, _, _, init, _) => (EraStmt)new DestructureObjectStmt(
                kw.Kind == EraTokenKind.Const,
                names.Select(t => t.Text).ToArray(),
                init,
                kw.Span.Merge(init.Span)),
            varKeyword,
            Tok(EraTokenKind.LBrace),
            IdentOrKeywordAsName.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace),
            Tok(EraTokenKind.Assign),
            lazyExpr,
            OptionalSemi));

        var destructureArrItem = OneOf(
            Tok(EraTokenKind.Spread).Then(Tok(EraTokenKind.Identifier), (_, id) => (IsRest: true, Name: id.Text)),
            Tok(EraTokenKind.Identifier).Select(id => (IsRest: false, Name: id.Text)));

        var destructureArrStmt = Try(Map(
            (kw, _, items, _, _, init, _) =>
            {
                var list = items.ToArray();
                var names = list.Where(x => !x.IsRest).Select(x => x.Name).ToArray();
                var rest = list.FirstOrDefault(x => x.IsRest).Name;
                return (EraStmt)new DestructureArrayStmt(
                    kw.Kind == EraTokenKind.Const,
                    names,
                    rest,
                    init,
                    kw.Span.Merge(init.Span));
            },
            varKeyword,
            Tok(EraTokenKind.LBracket),
            destructureArrItem.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBracket),
            Tok(EraTokenKind.Assign),
            lazyExpr,
            OptionalSemi));

        var luaConstAttr = Try(Tok(EraTokenKind.Less).Then(Tok(EraTokenKind.Const)).Before(Tok(EraTokenKind.Greater)));

        var staticVarPrefix = Try(Tok(EraTokenKind.Static)
            .Before(Lookahead(OneOf(Tok(EraTokenKind.Let), Tok(EraTokenKind.Const)))));

        var varDeclStmt = Map(
            (stOpt, kw, id, constAttr, typeRef, initOpt, _) => (EraStmt)new VarDeclStmt(
                kw.Kind == EraTokenKind.Const || constAttr.HasValue,
                id.Text,
                typeRef.GetValueOrDefault(),
                initOpt.GetValueOrDefault(new NullLiteralExpr(id.Span)),
                (stOpt.HasValue ? stOpt.Value.Span : kw.Span).Merge(id.Span),
                IsLuaStyle: kw.Kind == EraTokenKind.Local,
                IsStatic: stOpt.HasValue),
            staticVarPrefix.Optional(),
            varKeyword,
            ExprIdent,
            luaConstAttr.Optional(),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Assign).Then(lazyExpr).Optional(),
            OptionalSemi);

        // Lua 块级局部函数语句：local function name(ps) ... end / { ... }
        var localFuncStmt = Try(Map(
            (kw, _, name, _, ps, _, _, body) => (EraStmt)new VarDeclStmt(
                false,
                name.Text,
                null,
                new ArrowFnExpr(ps.ToArray(), null, body, kw.Span.Merge(body.Span)),
                kw.Span.Merge(body.Span),
                IsLuaStyle: true),
            Tok(EraTokenKind.Local),
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.Identifier),
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OneOf(lazyBlock, luaEndBlock)));

        // Lua 成员函数语句：function M.add(a, b) ... end / function M:greet(x) ... end
        var luaMemberFuncStmt = Try(Map(
            (kw, owner, sep, name, ps, _, body) =>
            {
                var paramList = ps.ToList();
                if (sep.Kind == EraTokenKind.Colon)
                {
                    paramList.Insert(0, new EraParam("self", null, null, null, false, name.Span));
                }

                var target = new MemberExpr(new IdentExpr(owner.Text, owner.Span), name.Text, false, owner.Span.Merge(name.Span));
                var fnExpr = new ArrowFnExpr(paramList, null, body, kw.Span.Merge(body.Span));
                return (EraStmt)new ExprStmt(new AssignExpr("=", target, fnExpr, kw.Span.Merge(body.Span)), kw.Span.Merge(body.Span));
            },
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.Identifier),
            OneOf(Tok(EraTokenKind.Dot), Tok(EraTokenKind.Colon)),
            IdentOrKeywordAsName,
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
                .Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OneOf(lazyBlock, luaEndBlock)));

        // Lua 风格 if cond then ... elseif cond2 then ... else ... end
        var luaElseIfClause = Map(
            (kw, cond, _, stmts) => (kw.Span, cond, stmts: stmts.ToArray()),
            Tok(EraTokenKind.ElseIf),
            lazyExpr,
            Tok(EraTokenKind.Then),
            lazyStmt.Many());

        var luaIfStmt = Try(Map(
            (kw, cond, _, thenStmts, elseIfs, elseStmts, endTok) =>
            {
                EraStmt? tail = elseStmts.HasValue ? new BlockStmt(elseStmts.Value.ToArray(), endTok.Span) : null;
                var elifList = elseIfs.ToArray();
                for (int idx = elifList.Length - 1; idx >= 0; idx--)
                {
                    var e = elifList[idx];
                    tail = new IfStmt(e.cond, new BlockStmt(e.stmts, e.Span), tail, e.Span);
                }

                return (EraStmt)new IfStmt(cond, new BlockStmt(thenStmts.ToArray(), kw.Span), tail, kw.Span.Merge(endTok.Span), IsLuaStyle: true);
            },
            Tok(EraTokenKind.If),
            lazyExpr,
            Tok(EraTokenKind.Then),
            lazyStmt.Many(),
            luaElseIfClause.Many(),
            Tok(EraTokenKind.Else).Then(lazyStmt.Many()).Optional(),
            Tok(EraTokenKind.End)));

        var cElseIfClause = Try(Map(
            (kw, cond, branch) => (kw.Span, cond, branch),
            Tok(EraTokenKind.Else).Then(Tok(EraTokenKind.If)),
            lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
            lazyStmt));

        var cIfStmt = Map(
            (kw, cond, thenBranch, elseIfs, elseBranch) =>
            {
                EraStmt? tail = elseBranch.GetValueOrDefault();
                var elifList = elseIfs.ToArray();
                for (int idx = elifList.Length - 1; idx >= 0; idx--)
                {
                    var e = elifList[idx];
                    tail = new IfStmt(e.cond, e.branch, tail, e.Span);
                }

                return (EraStmt)new IfStmt(cond, thenBranch, tail, kw.Span);
            },
            Tok(EraTokenKind.If),
            lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
            lazyStmt,
            cElseIfClause.Many(),
            Tok(EraTokenKind.Else).Then(lazyStmt).Optional());

        var ifStmt = OneOf(luaIfStmt, cIfStmt);

        var luaWhileStmt = Try(Map(
            (kw, cond, _, body) => (EraStmt)new WhileStmt(cond, body, kw.Span.Merge(body.Span), IsLuaStyle: true),
            Tok(EraTokenKind.While),
            lazyExpr,
            Tok(EraTokenKind.Do),
            luaEndBlock));

        var whileStmt = OneOf(
            luaWhileStmt,
            Map(
                (kw, cond, body) => (EraStmt)new WhileStmt(cond, body, kw.Span.Merge(body.Span)),
                Tok(EraTokenKind.While),
                lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
                lazyBlock));

        // Lua 风格数值循环：for i = start, stop[, step] do ... end
        var luaForNumericStmt = Try(Map(
            (kw, varTok, startExpr, stopExpr, stepOpt, body) => (EraStmt)new LuaForNumericStmt(
                varTok.Text,
                startExpr,
                stopExpr,
                stepOpt.GetValueOrDefault(),
                body,
                kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.For),
            ExprIdent,
            Tok(EraTokenKind.Assign).Then(lazyExpr),
            Tok(EraTokenKind.Comma).Then(lazyExpr),
            Tok(EraTokenKind.Comma).Then(lazyExpr).Optional(),
            Tok(EraTokenKind.Do).Then(luaEndBlock)));

        // Lua 风格泛型迭代循环：for k, v in pairs(t) do ... end
        var luaForInStmt = Try(Map(
            (kw, vars, _, iter, _, body) => (EraStmt)new LuaForInStmt(
                vars.Select(t => t.Text).ToArray(),
                iter,
                body,
                kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.For),
            ExprIdent.SeparatedAtLeastOnce(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.In),
            lazyExpr,
            Tok(EraTokenKind.Do),
            luaEndBlock));

        // Lua repeat ... until cond 与 do ... end
        var repeatUntilStmt = Map(
            (kw, stmts, _, cond, _) => (EraStmt)new RepeatUntilStmt(
                new BlockStmt(stmts.ToArray(), kw.Span),
                cond,
                kw.Span.Merge(cond.Span)),
            Tok(EraTokenKind.Repeat),
            lazyStmt.Many(),
            Tok(EraTokenKind.Until),
            lazyExpr,
            OptionalSemi);

        var luaDoBlockStmt = Map(
            (kw, body) => (EraStmt)new BlockStmt(body.Statements, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Do),
            luaEndBlock);

        // Jai 增强型 for 循环（兼容 .. 被解析为 BinaryExpr("..")）
        var forVarPrefix = Try(ExprIdent.Before(Tok(EraTokenKind.Of)));

        var forRangeHeader = OneOf(
            Try(Map(
                (varOpt, revOpt, startExpr, rangeOp, endExpr) => (varOpt, revOpt, startExpr, endExpr, inclusive: rangeOp.Kind == EraTokenKind.RangeInclusive),
                forVarPrefix.Optional(),
                Tok(EraTokenKind.Less).Optional(),
                lazyExpr,
                OneOf(Tok(EraTokenKind.Range), Tok(EraTokenKind.RangeInclusive)),
                lazyExpr).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))),
            Try(Map(
                (varOpt, revOpt, rangeBin) =>
                {
                    var b = (BinaryExpr)rangeBin;
                    return (varOpt, revOpt, startExpr: b.Left, endExpr: b.Right, inclusive: false);
                },
                forVarPrefix.Optional(),
                Tok(EraTokenKind.Less).Optional(),
                lazyExpr.Where(e => e is BinaryExpr { Operator: ".." })).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))));

        var forRangeStmt = Try(Map(
            (kw, hdr, body) => (EraStmt)new ForRangeStmt(
                hdr.varOpt.HasValue ? hdr.varOpt.Value.Text : "it",
                "it_index",
                hdr.startExpr,
                hdr.endExpr,
                hdr.inclusive,
                hdr.revOpt.HasValue,
                body,
                kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.For),
            forRangeHeader,
            lazyBlock));

        var forOfHeader = Map(
            (varOpt, revOpt, iter) => (varOpt, revOpt, iter),
            forVarPrefix.Optional(),
            Tok(EraTokenKind.Less).Optional(),
            lazyExpr).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen));

        var forOfStmt = Map(
            (kw, hdr, body) => (EraStmt)new ForOfStmt(
                hdr.varOpt.HasValue ? hdr.varOpt.Value.Text : "it",
                "it_index",
                hdr.iter,
                hdr.revOpt.HasValue,
                body,
                kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.For),
            forOfHeader,
            lazyBlock);

        // Jai 风格 defer 作用域退出清理
        var deferStmt = Map(
            (kw, body) => (EraStmt)new DeferStmt(body, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Defer),
            lazyStmt);

        // Jai 风格 using 作用域成员导入（无缩进嵌套）
        var usingStmt = Map(
            (kw, target, _) => (EraStmt)new UsingStmt(target, kw.Span.Merge(target.Span)),
            Tok(EraTokenKind.Using),
            lazyExpr,
            OptionalSemi);

        // Jai 风格 #assert(cond, "msg") 编译期断言
        var comptimeAssertStmt = Map(
            (kw, _, cond, msgOpt, _, _) => (EraStmt)new ComptimeAssertStmt(
                cond,
                msgOpt.HasValue ? msgOpt.Value.Text : null,
                kw.Span.Merge(cond.Span)),
            Tok(EraTokenKind.HashAssert),
            Tok(EraTokenKind.LParen),
            lazyExpr,
            Tok(EraTokenKind.Comma).Then(Tok(EraTokenKind.StringLiteral)).Optional(),
            Tok(EraTokenKind.RParen),
            OptionalSemi);

        var returnStmt = Map(
            (kw, val, _) => (EraStmt)new ReturnStmt(val.GetValueOrDefault(), kw.Span),
            Tok(EraTokenKind.Return),
            Try(lazyExpr).Optional(),
            OptionalSemi);

        // Jai 风格 switch 语句（统一使用 case <pat>: ，无隐式穿透 + 显式 #through + #complete）
        var switchCaseBranch = Map(
            (kw, pat, guard, _, stmts) => new SwitchCaseBranch(
                pat,
                guard.GetValueOrDefault(),
                stmts.ToArray(),
                kw.Span.Merge(pat.Span)),
            Tok(EraTokenKind.Case),
            lazyPattern,
            Tok(EraTokenKind.When).Then(switchGuard).Optional(),
            Tok(EraTokenKind.Colon),
            lazyStmt.Many());

        var switchStmt = OneOf(
            Map(
                (kw, completeOpt, subject, _, cases, close) => (EraStmt)new SwitchStmt(
                    subject,
                    completeOpt.HasValue,
                    cases.ToArray(),
                    kw.Span.Merge(close.Span)),
                Tok(EraTokenKind.Switch),
                Tok(EraTokenKind.HashComplete).Optional(),
                lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
                Tok(EraTokenKind.LBrace),
                switchCaseBranch.Many(),
                Tok(EraTokenKind.RBrace)),
            // 上下文关键字 match 语句形式：match (#complete)? (subject) { case pat: ... }
            Map(
                (hdr, cases, close) => (EraStmt)new SwitchStmt(
                    hdr.subject,
                    hdr.completeOpt.HasValue,
                    cases.ToArray(),
                    hdr.kw.Span.Merge(close.Span)),
                Try(Map(
                    (kw, completeOpt, subject, _) => (kw, completeOpt, subject),
                    Tok(EraTokenKind.Identifier).Where(t => t.Text == "match"),
                    Tok(EraTokenKind.HashComplete).Optional(),
                    lazyExpr.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
                    Tok(EraTokenKind.LBrace))
                    .Before(Lookahead(Tok(EraTokenKind.Case)))),
                switchCaseBranch.Many(),
                Tok(EraTokenKind.RBrace)));

        var throughStmt = Tok(EraTokenKind.HashThrough).Before(OptionalSemi).Select(t => (EraStmt)new ThroughStmt(t.Span));

        var breakStmt = Tok(EraTokenKind.Break).Before(OptionalSemi).Select(t => (EraStmt)new BreakStmt(t.Span));
        var continueStmt = Tok(EraTokenKind.Continue).Before(OptionalSemi).Select(t => (EraStmt)new ContinueStmt(t.Span));
        var exprStmt = lazyExpr.Before(OptionalSemi).Select(e => (EraStmt)new ExprStmt(e, e.Span));

        stmtRef = OneOf([
            localFuncStmt,
            luaMemberFuncStmt,
            destructureObjStmt,
            destructureArrStmt,
            varDeclStmt,
            ifStmt,
            whileStmt,
            luaForNumericStmt,
            luaForInStmt,
            forRangeStmt,
            forOfStmt,
            repeatUntilStmt,
            luaDoBlockStmt,
            deferStmt,
            usingStmt,
            comptimeAssertStmt,
            switchStmt,
            throughStmt,
            returnStmt,
            breakStmt,
            continueStmt,
            lazyBlock.Select(b => (EraStmt)b),
            exprStmt,
        ]);

        // ==================== 顶层声明解析 ====================

        // 装饰器风格特性（.ers 与 .erk 统一）：@Talk(priority: 250, once: true) / @TALK(PRIORITY: 250, ONCE: true) / @EVENT("...")
        var atAttribute = Map(
            (at, name, args) => new EraAttribute(name.Text, args.GetValueOrDefault([]), at.Span.Merge(name.Span)),
            Tok(EraTokenKind.At),
            IdentOrKeywordAsName,
            argList.Optional());

        var attributes = atAttribute.Many()
            .Select(xs => (IReadOnlyList<EraAttribute>)xs.ToArray());

        // import { a, b } from "./mod.ers"
        var importDecl = Map(
            (kw, _, names, _, _, path, _) => (EraDecl)new ImportDecl(
                names.Select(t => t.Text).ToArray(),
                path.Text,
                kw.Span.Merge(path.Span)),
            Tok(EraTokenKind.Import),
            Tok(EraTokenKind.LBrace),
            Tok(EraTokenKind.Identifier).SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace),
            Tok(EraTokenKind.From),
            Tok(EraTokenKind.StringLiteral),
            OptionalSemi);

        var includeDecl = Try(Map(
            (kw, path, _) => (EraDecl)new IncludeDecl(path.Text, kw.Span.Merge(path.Span)),
            Tok(EraTokenKind.Identifier).Where(t => t.Text == "include"),
            Tok(EraTokenKind.StringLiteral),
            OptionalSemi));

        // 配置条目（允许省略逗号，换行或逗号皆可分隔；所有配置键统一使用英文规范）
        var configEntry = Map(
            (k, _, v, _) => new ConfigEntry(k.Text, v, k.Span.Merge(v.Span)),
            OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral)),
            Tok(EraTokenKind.Colon),
            lazyExpr,
            Tok(EraTokenKind.Comma).Optional());

        var configMethod = Try(Map(
            (name, _, ps, _, ret, body, _) => new FunctionDecl([], false, name.Text, ps.ToArray(), ret.GetValueOrDefault(), body, name.Span.Merge(body.Span)),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            lazyBlock,
            Tok(EraTokenKind.Comma).Optional()));

        var defaultsDecl = Try(Map(
            (kw, kindOpt, _, entries, close) => (EraDecl)new DefaultsDecl(
                entries.ToArray(),
                kw.Span.Merge(close.Span),
                TargetKind: kindOpt.HasValue ? kindOpt.Value.Text : null),
            Tok(EraTokenKind.Identifier).Where(t => t.Text == "defaults"),
            OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral)).Optional(),
            Tok(EraTokenKind.LBrace),
            configEntry.Many(),
            Tok(EraTokenKind.RBrace)));

        var configKind = Tok(EraTokenKind.Identifier).Where(t => IsActiveConfigKind(t.Text));

        var configItem = OneOf(
            configMethod.Select(m => (Entry: (ConfigEntry?)null, Method: (FunctionDecl?)m)),
            configEntry.Select(e => (Entry: (ConfigEntry?)e, Method: (FunctionDecl?)null)));

        var configDecl = Try(Map(
            (kind, keyOpt, _, items, close) =>
            {
                var list = items.ToArray();
                return (EraDecl)new ConfigDecl(
                    kind.Text,
                    keyOpt.HasValue ? keyOpt.Value.Text : null,
                    list.Where(x => x.Entry is not null).Select(x => x.Entry!).ToArray(),
                    list.Where(x => x.Method is not null).Select(x => x.Method!).ToArray(),
                    kind.Span.Merge(close.Span));
            },
            configKind,
            OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral)).Optional(),
            Tok(EraTokenKind.LBrace),
            configItem.Many(),
            Tok(EraTokenKind.RBrace)));

        // function / local function（同时支持花括号 { ... } 与 Lua 风格 ... end！）
        var funcHeader = Map(
            (_, _, name, tps) => (name, tps: tps.GetValueOrDefault()),
            Tok(EraTokenKind.Local).Optional(),
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.Identifier),
            typeParamList.Optional());

        var funcAfterHeader = Map(
            (hdr, _, ps, _, ret, body) => (Func<IReadOnlyList<EraAttribute>, bool, EraDecl>)((attrs, isExport) =>
                new FunctionDecl(attrs, isExport, hdr.name.Text, ps.ToArray(), ret.GetValueOrDefault(), body, hdr.name.Span.Merge(body.Span), hdr.tps)),
            funcHeader,
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OneOf(lazyBlock, luaEndBlock));

        var recordHeader = Map(
            (_, name, tps) => (name, tps: tps.GetValueOrDefault()),
            Tok(EraTokenKind.Record),
            Tok(EraTokenKind.Identifier),
            typeParamList.Optional());

        var recordAfterHeader = Map(
            (hdr, _, fields, _, _) => (Func<IReadOnlyList<EraAttribute>, bool, EraDecl>)((attrs, isExport) =>
                new RecordDecl(attrs, isExport, hdr.name.Text, fields.ToArray(), hdr.name.Span, hdr.tps)),
            recordHeader,
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            OptionalSemi);

        // Class 成员：get 属性 / 方法 / 字段
        var accessMod = OneOf(Tok(EraTokenKind.Public), Tok(EraTokenKind.Private)).Optional();

        var classPropMember = Try(Map(
            (acc, isStatic, _, name, typeRef, exprBody, blkBody, _) => (ClassMember)new ClassPropertyMember(
                acc.HasValue ? acc.Value.Text : "public",
                isStatic.HasValue,
                name.Text,
                typeRef.GetValueOrDefault(),
                exprBody.GetValueOrDefault(),
                blkBody.GetValueOrDefault(),
                name.Span),
            accessMod,
            Tok(EraTokenKind.Static).Optional(),
            Tok(EraTokenKind.Get),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Arrow).Then(lazyExpr).Optional(),
            lazyBlock.Optional(),
            OptionalSemi));

        var classMethodHeader = Map(
            (acc, isStatic, name, tps) => (acc, isStatic, name, tps: tps.GetValueOrDefault()),
            accessMod,
            Tok(EraTokenKind.Static).Optional(),
            OneOf(Tok(EraTokenKind.Constructor), IdentOrKeywordAsName),
            typeParamList.Optional());

        var classMethodMember = Try(Map(
            (hdr, _, ps, _, ret, body) => (ClassMember)new ClassMethodMember(
                hdr.acc.HasValue ? hdr.acc.Value.Text : "public",
                hdr.isStatic.HasValue,
                hdr.name.Text,
                ps.ToArray(),
                ret.GetValueOrDefault(),
                body,
                hdr.name.Span.Merge(body.Span),
                hdr.tps),
            classMethodHeader,
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            lazyBlock));

        var classFieldMember = Map(
            (acc, isStatic, isReadOnly, name, typeRef, init, _) => (ClassMember)new ClassFieldMember(
                acc.HasValue ? acc.Value.Text : "public",
                isStatic.HasValue,
                isReadOnly.HasValue,
                name.Text,
                typeRef.GetValueOrDefault(),
                init.GetValueOrDefault(),
                name.Span),
            accessMod,
            Tok(EraTokenKind.Static).Optional(),
            Tok(EraTokenKind.ReadOnly).Optional(),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Assign).Then(lazyExpr).Optional(),
            OptionalSemi);

        var classMember = OneOf(classPropMember, classMethodMember, classFieldMember);

        var primaryCtor = ctorParamParser
            .SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen));

        var implementsClause = Tok(EraTokenKind.Colon)
            .Then(TypeRefParser.Separated(Tok(EraTokenKind.Comma)));

        var classHeader = Map(
            (partialOpt, _, name, tps) => (isPartial: partialOpt.HasValue, name, tps: tps.GetValueOrDefault()),
            Tok(EraTokenKind.Partial).Optional(),
            Tok(EraTokenKind.Class),
            Tok(EraTokenKind.Identifier),
            typeParamList.Optional());

        var classAfterHeader = Try(Map(
            (hdr, ctor, ifaces, _, members, close) => (Func<IReadOnlyList<EraAttribute>, bool, EraDecl>)((attrs, isExport) =>
            {
                var ifaceRefs = ifaces.HasValue ? ifaces.Value.ToArray() : [];
                var ifaceNames = ifaceRefs.Select(r => r switch
                {
                    SimpleTypeRef s => s.Name,
                    GenericTypeRef g => g.Name,
                    _ => r.ToString(),
                }).ToArray();

                return new ClassDecl(
                    attrs,
                    isExport,
                    hdr.name.Text,
                    ctor.HasValue ? ctor.Value.ToArray() : [],
                    ifaceNames,
                    members.ToArray(),
                    hdr.name.Span.Merge(close.Span),
                    hdr.tps,
                    ifaceRefs,
                    IsPartial: hdr.isPartial);
            }),
            classHeader,
            primaryCtor.Optional(),
            implementsClause.Optional(),
            Tok(EraTokenKind.LBrace),
            classMember.Many(),
            Tok(EraTokenKind.RBrace)));

        var ifaceMethodHeader = Map(
            (name, tps) => (name, tps: tps.GetValueOrDefault()),
            IdentOrKeywordAsName,
            typeParamList.Optional());

        var ifaceMethodSig = Map(
            (hdr, _, ps, _, ret, _) => new InterfaceMethodSig(hdr.name.Text, ps.ToArray(), ret.GetValueOrDefault(), hdr.name.Span, hdr.tps),
            ifaceMethodHeader,
            Tok(EraTokenKind.LParen),
            paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OptionalSemi);

        var ifaceHeader = Map(
            (partialOpt, _, name, tps) => (isPartial: partialOpt.HasValue, name, tps: tps.GetValueOrDefault()),
            Tok(EraTokenKind.Partial).Optional(),
            Tok(EraTokenKind.Interface),
            Tok(EraTokenKind.Identifier),
            typeParamList.Optional());

        var ifaceAfterHeader = Try(Map(
            (hdr, _, sigs, close) => (Func<IReadOnlyList<EraAttribute>, bool, EraDecl>)((_, isExport) =>
                new InterfaceDecl(isExport, hdr.name.Text, sigs.ToArray(), hdr.name.Span.Merge(close.Span), hdr.tps, IsPartial: hdr.isPartial)),
            ifaceHeader,
            Tok(EraTokenKind.LBrace),
            ifaceMethodSig.Many(),
            Tok(EraTokenKind.RBrace)));

        var enumMember = Map(
            (name, valOpt) => new EnumMemberDecl(name.Text, valOpt.GetValueOrDefault(), name.Span),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.Assign).Then(lazyExpr).Optional());

        var enumAfterHeader = Try(Map(
            (partialOpt, _, name, _, members, close) => (Func<IReadOnlyList<EraAttribute>, bool, EraDecl>)((_, isExport) =>
                new EnumDecl(isExport, name.Text, members.ToArray(), name.Span.Merge(close.Span), IsPartial: partialOpt.HasValue)),
            Tok(EraTokenKind.Partial).Optional(),
            Tok(EraTokenKind.Enum),
            Tok(EraTokenKind.Identifier),
            Tok(EraTokenKind.LBrace),
            enumMember.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace)));

        var attributedDecl = Try(Map(
            (attrs, exp, factory) => factory(attrs, exp.HasValue),
            attributes,
            Tok(EraTokenKind.Export).Optional(),
            OneOf(funcAfterHeader, recordAfterHeader, classAfterHeader, ifaceAfterHeader, enumAfterHeader)));

        var exportVarDecl = Try(Map(
            (exp, v) => (EraDecl)new TopLevelStmtDecl(v, exp.Span.Merge(v.Span), IsExport: true),
            Tok(EraTokenKind.Export),
            varDeclStmt));

        var topLevelDecl = OneOf(
            importDecl,
            includeDecl,
            defaultsDecl,
            configDecl,
            attributedDecl,
            exportVarDecl,
            lazyStmt.Select(s => (EraDecl)new TopLevelStmtDecl(s, s.Span)));

        var funcHeaderBeforeBrace = Try(Map(
                (attrs, exp, hdr, ps, ret, openBrace) => (
                    Attrs: attrs,
                    IsExport: exp.HasValue,
                    Name: hdr.name,
                    TypeParams: (IReadOnlyList<EraTypeParam>?)hdr.tps,
                    Params: (IReadOnlyList<EraParam>)ps.ToArray(),
                    ReturnType: (EraTypeRef?)ret.GetValueOrDefault(),
                    OpenBrace: openBrace),
                attributes,
                Tok(EraTokenKind.Export).Optional(),
                funcHeader,
                paramParser.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
                    .Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen)),
                Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
                Tok(EraTokenKind.LBrace))
            .Then(CurrentOffset, (h, offset) => (h.Attrs, h.IsExport, h.Name, h.TypeParams, h.Params, h.ReturnType, h.OpenBrace, BodyStartOffset: offset)));

        ExprParser = exprRef;
        StmtParser = stmtRef;
        BlockParser = blockRef;
        AttributesParser = attributes;
        FileDeclsParser = topLevelDecl.Many().Before(End).Select(xs => (IReadOnlyList<EraDecl>)xs.ToArray());
        SingleTopLevelDeclParser = topLevelDecl.Then(CurrentOffset, (decl, offset) => (decl, offset));
        SingleStmtWithOffsetParser = stmtRef.Then(CurrentOffset, (stmt, offset) => (stmt, offset));
        FunctionHeaderBeforeBraceParser = funcHeaderBeforeBrace;
    }

    public static (EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> Diagnostics) Parse(
        string source,
        string filePath = "<memory>",
        HostTypeCatalog? catalog = null)
    {
        var fileKind = EraFileKindExtensions.FromFilePath(filePath);
        if (fileKind == EraFileKind.Kojo)
        {
            return ErkKojoParser.Parse(source, filePath, catalog);
        }

        return ParseEraCode(
            source,
            filePath,
            fileKind,
            customConfigKinds: catalog?.CustomConfigKinds,
            customConfigKindAliases: catalog?.CustomConfigKindAliases);
    }

    internal static (EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> Diagnostics) ParseEraCode(
        string source,
        string filePath,
        EraFileKind fileKind,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null,
        IReadOnlyDictionary<string, string>? customConfigKindAliases = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds, customConfigKindAliases);
        if (lexDiags.Count > 0)
        {
            return (null, lexDiags);
        }

        var prevCustom = _activeCustomConfigKinds;
        _activeCustomConfigKinds = customConfigKinds;
        try
        {
            // 快速路径：无语法错误时零额外开销直接返回
            var result = FileDeclsParser.Parse(tokens);
            if (result.Success)
            {
                IReadOnlyList<EraDecl> finalDecls = result.Value;
                if (fileKind == EraFileKind.Config)
                {
                    var desugarDiags = new List<EraDiagnostic>();
                    finalDecls = ErcXmakeDesugarer.Desugar(finalDecls, customConfigKinds, desugarDiags);
                    if (desugarDiags.Count > 0)
                    {
                        return (new EraScriptFile(filePath, finalDecls, fileKind), desugarDiags);
                    }
                }

                return (new EraScriptFile(filePath, finalDecls, fileKind), []);
            }

            // 多错误恢复路径：在顶层声明与函数语句块边界同步恢复，一次性收集全部语法错误并保留有效部分 AST
            var tokenArray = tokens as EraToken[] ?? tokens.ToArray();
            var (recoveredDecls, parseDiags) = ParseDeclsWithRecovery(tokenArray, filePath, startLine, result.Error!);
            IReadOnlyList<EraDecl> finalRecovered = recoveredDecls;
            if (fileKind == EraFileKind.Config && recoveredDecls.Count > 0)
            {
                finalRecovered = ErcXmakeDesugarer.Desugar(recoveredDecls, customConfigKinds, parseDiags);
            }

            var partialAst = finalRecovered.Count > 0 ? new EraScriptFile(filePath, finalRecovered, fileKind) : null;
            return (partialAst, parseDiags);
        }
        finally
        {
            _activeCustomConfigKinds = prevCustom;
        }
    }

    private static readonly HashSet<string> BuiltInConfigKinds = new(EraLexer.BuiltInConfigKinds, StringComparer.Ordinal);
}
