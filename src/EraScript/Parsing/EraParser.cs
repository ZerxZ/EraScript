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
public static class EraParser
{
    private static Parser<EraToken, EraToken> Tok(EraTokenKind kind) =>
        Token(t => t.Kind == kind).Labelled(kind.ToString());

    /// <summary>
    /// 表达式与参数/变量位允许的标识符（包含仅在顶层配置块或类属性位才作关键字的上下文词，如 item / chara / flag / location）。
    /// </summary>
    private static Parser<EraToken, EraToken> ExprIdent =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Chara or EraTokenKind.Talent
            or EraTokenKind.Flag or EraTokenKind.Item or EraTokenKind.Location
            or EraTokenKind.Game or EraTokenKind.CustomConfigKind
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial)
            .Labelled("identifier");

    private static Parser<EraToken, EraToken> IdentOrKeywordAsName =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Chara or EraTokenKind.Talent
            or EraTokenKind.Flag or EraTokenKind.Item or EraTokenKind.Location
            or EraTokenKind.Game or EraTokenKind.CustomConfigKind
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial
            or EraTokenKind.From or EraTokenKind.Of or EraTokenKind.Defaults
            or EraTokenKind.Include or EraTokenKind.When or EraTokenKind.With)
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

        var includeDecl = Map(
            (kw, path, _) => (EraDecl)new IncludeDecl(path.Text, kw.Span.Merge(path.Span)),
            Tok(EraTokenKind.Include),
            Tok(EraTokenKind.StringLiteral),
            OptionalSemi);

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

        var defaultsDecl = Map(
            (kw, _, entries, close) => (EraDecl)new DefaultsDecl(entries.ToArray(), kw.Span.Merge(close.Span)),
            Tok(EraTokenKind.Defaults),
            Tok(EraTokenKind.LBrace),
            configEntry.Many(),
            Tok(EraTokenKind.RBrace));

        var configKind = OneOf(
            Tok(EraTokenKind.Chara),
            Tok(EraTokenKind.Talent),
            Tok(EraTokenKind.Flag),
            Tok(EraTokenKind.Item),
            Tok(EraTokenKind.Location),
            Tok(EraTokenKind.Game),
            Tok(EraTokenKind.CustomConfigKind));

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

        // 快速路径：无语法错误时零额外开销直接返回
        var result = FileDeclsParser.Parse(tokens);
        if (result.Success)
        {
            IReadOnlyList<EraDecl> finalDecls = result.Value;
            if (fileKind == EraFileKind.Config)
            {
                var desugarDiags = new List<EraDiagnostic>();
                finalDecls = DesugarXmakeConfigDecls(finalDecls, customConfigKinds, desugarDiags);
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
            finalRecovered = DesugarXmakeConfigDecls(recoveredDecls, customConfigKinds, parseDiags);
        }

        var partialAst = finalRecovered.Count > 0 ? new EraScriptFile(filePath, finalRecovered, fileKind) : null;
        return (partialAst, parseDiags);
    }

    private static readonly HashSet<string> BuiltInConfigKinds = new(StringComparer.Ordinal)
    {
        "game", "chara", "talent", "item", "location", "flag",
    };

    /// <summary>
    /// 在 <c>.erc</c> 文件中将 Xmake 风格声明式作用域语句（<c>includes(...)</c>、顶层 <c>set_*</c>/<c>add_*</c>、
    /// <c>chara("aria")</c> / <c>talent("bravery")</c> / <c>set_range(min, max)</c> / <c>set_talent(k, v)</c> /
    /// <c>set_*</c> / <c>add_*</c> / <c>remove_*</c> / <c>*_end()</c>）无损去糖为标准 <see cref="IncludeDecl"/> /
    /// <see cref="DefaultsDecl"/> / <see cref="ConfigDecl"/> AST 节点，与花括号风格无损共存且零运行期开销。
    /// </summary>
    private static readonly HashSet<string> SymbolicConfigFields = new(StringComparer.Ordinal)
    {
        "kind", "scope", "type", "category", "kojo_style", "default",
        "values", "talents", "expressions", "connections", "tags", "schedule",
    };

    private static readonly HashSet<string> ArrayConfigFields = new(StringComparer.Ordinal)
    {
        "values", "talents", "expressions", "connections", "tags",
    };

    private static EraExpr NormalizeSymbolicConfigExpr(EraExpr expr, HashSet<string> declaredConsts, bool recurseObjects = false)
    {
        switch (expr)
        {
            case IdentExpr id when !declaredConsts.Contains(id.Name):
                return new StringLiteralExpr(id.Name, id.Span);

            case MemberExpr { Target: IdentExpr owner, MemberName: var mem }
                when owner.Name is "TalentKind" or "FlagScope" or "FlagType":
                return new StringLiteralExpr(mem.ToLowerInvariant(), expr.Span);

            case ArrayLiteralExpr arr:
                return new ArrayLiteralExpr(
                    arr.Elements.Select(el => el.IsSpread
                        ? el
                        : el with { Expression = NormalizeSymbolicConfigExpr(el.Expression, declaredConsts, recurseObjects) }).ToArray(),
                    arr.Span);

            case ObjectLiteralExpr obj when recurseObjects:
                return new ObjectLiteralExpr(
                    obj.Entries.Select(e => e.IsSpread
                        ? e
                        : e with { Value = NormalizeSymbolicConfigExpr(e.Value, declaredConsts, recurseObjects: false) }).ToArray(),
                    obj.Span);

            default:
                return expr;
        }
    }

    private static IReadOnlyList<EraDecl> DesugarXmakeConfigDecls(
        IReadOnlyList<EraDecl> decls,
        IReadOnlySet<string>? customConfigKinds,
        List<EraDiagnostic> diagnostics)
    {
        bool IsConfigKindName(string name) =>
            BuiltInConfigKinds.Contains(name) || (customConfigKinds?.Contains(name) ?? false);

        var declaredConsts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in decls)
        {
            if (d is TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v })
            {
                declaredConsts.Add(v.Name);
            }
        }

        var output = new List<EraDecl>(decls.Count);
        var rootDefaultEntries = new List<ConfigEntry>();
        SourceSpan? rootDefaultStartSpan = null;
        SourceSpan? rootDefaultEndSpan = null;

        string? openKind = null;
        string? openKey = null;
        SourceSpan? openStartSpan = null;
        SourceSpan? openEndSpan = null;
        List<ConfigEntry>? openEntries = null;
        List<ObjectEntry>? pendingTalentPairs = null;
        SourceSpan? pendingTalentStartSpan = null;
        SourceSpan? pendingTalentEndSpan = null;

        void FlushPendingTalentPairs()
        {
            if (pendingTalentPairs is null || pendingTalentPairs.Count == 0) return;
            var span = pendingTalentStartSpan!.Value.Merge(pendingTalentEndSpan!.Value);
            var objExpr = new ObjectLiteralExpr(pendingTalentPairs.ToArray(), span);
            var entry = new ConfigEntry("add_talents", objExpr, span);
            if (openEntries is not null)
            {
                openEntries.Add(entry);
                openEndSpan = span;
            }
            else
            {
                rootDefaultEntries.Add(entry);
                rootDefaultStartSpan ??= span;
                rootDefaultEndSpan = span;
            }

            pendingTalentPairs = null;
            pendingTalentStartSpan = null;
            pendingTalentEndSpan = null;
        }

        void FlushRootDefaults()
        {
            FlushPendingTalentPairs();
            if (rootDefaultEntries.Count == 0) return;
            var span = rootDefaultStartSpan!.Value.Merge(rootDefaultEndSpan!.Value);
            output.Add(new DefaultsDecl(rootDefaultEntries.ToArray(), span));
            rootDefaultEntries.Clear();
            rootDefaultStartSpan = null;
            rootDefaultEndSpan = null;
        }

        void FlushOpenEntity()
        {
            FlushPendingTalentPairs();
            if (openKind is null || openEntries is null) return;
            var span = openStartSpan!.Value.Merge(openEndSpan ?? openStartSpan.Value);
            output.Add(new ConfigDecl(openKind, openKey, openEntries.ToArray(), [], span));
            openKind = null;
            openKey = null;
            openStartSpan = null;
            openEndSpan = null;
            openEntries = null;
        }

        void AppendEntry(ConfigEntry entry)
        {
            FlushPendingTalentPairs();
            if (openEntries is not null)
            {
                openEntries.Add(entry);
                openEndSpan = entry.Span;
            }
            else
            {
                rootDefaultEntries.Add(entry);
                rootDefaultStartSpan ??= entry.Span;
                rootDefaultEndSpan = entry.Span;
            }
        }

        foreach (var decl in decls)
        {
            if (decl is TopLevelStmtDecl
                {
                    IsExport: false,
                    Statement: ExprStmt
                    {
                        Expression: CallExpr
                        {
                            IsOptional: false,
                            IsColonCall: false,
                            TypeArguments: null,
                            Callee: IdentExpr callee,
                        } call
                    }
                })
            {
                string name = callee.Name;

                // 1. includes("a.erc", "b.erc") -> IncludeDecl[]
                if (name == "includes")
                {
                    FlushOpenEntity();
                    FlushRootDefaults();
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "includes() 至少需要一个配置文件路径字符串。", call.Span));
                        continue;
                    }

                    foreach (var arg in call.Arguments)
                    {
                        if (arg.Name is null && arg.Value is StringLiteralExpr s)
                        {
                            output.Add(new IncludeDecl(s.Value, arg.Span));
                        }
                        else
                        {
                            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                                "includes() 仅接受字符串路径字面量。", arg.Span));
                        }
                    }

                    continue;
                }

                // 2. <kind>_end() -> 显式闭合当前配置块作用域
                if (name.EndsWith("_end", StringComparison.Ordinal) && name.Length > 4 && call.Arguments.Count == 0)
                {
                    string kindPrefix = name[..^4];
                    if (IsConfigKindName(kindPrefix))
                    {
                        FlushOpenEntity();
                        continue;
                    }
                }

                // 3. <kind>("key") / <kind>() -> 开启新的 Xmake 风格配置块作用域
                if (IsConfigKindName(name))
                {
                    FlushOpenEntity();
                    FlushRootDefaults();

                    string? key = null;
                    if (call.Arguments.Count == 1 && call.Arguments[0].Name is null)
                    {
                        key = call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id => id.Name,
                            _ => null,
                        };
                        if (key is null)
                        {
                            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                                $"{name}(...) 的键名必须是字符串字面量或标识符。", call.Arguments[0].Span));
                        }
                    }
                    else if (call.Arguments.Count > 1)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}(...) 最多接受一个键名参数。", call.Span));
                    }

                    openKind = name;
                    openKey = key;
                    openStartSpan = call.Span;
                    openEndSpan = call.Span;
                    openEntries = [];
                    continue;
                }

                // 4. set_range(min, max) -> min + max 两个配置条目
                if (name == "set_range")
                {
                    if (call.Arguments.Count == 2 && call.Arguments[0].Name is null && call.Arguments[1].Name is null)
                    {
                        AppendEntry(new ConfigEntry("min", call.Arguments[0].Value, call.Arguments[0].Span));
                        AppendEntry(new ConfigEntry("max", call.Arguments[1].Value, call.Arguments[1].Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "set_range(min, max) 需要正好传入 2 个边界参数。", call.Span));
                    }

                    continue;
                }

                // 5. set_talent("bravery", 1) / set_talent(bravery, 1) / set_talent(element, light) -> 聚合进 add_talents 对象
                if (name == "set_talent")
                {
                    string? talentKeyName = call.Arguments.Count is 1 or 2 && call.Arguments[0].Name is null
                        ? call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id when !declaredConsts.Contains(id.Name) => id.Name,
                            _ => null,
                        }
                        : null;

                    if (talentKeyName is not null &&
                        (call.Arguments.Count == 1 || call.Arguments[1].Name is null))
                    {
                        EraExpr valExpr = call.Arguments.Count == 2
                            ? NormalizeSymbolicConfigExpr(call.Arguments[1].Value, declaredConsts)
                            : new BoolLiteralExpr(true, call.Span);
                        pendingTalentPairs ??= [];
                        pendingTalentStartSpan ??= call.Span;
                        pendingTalentEndSpan = call.Span;
                        pendingTalentPairs.Add(new ObjectEntry(false, talentKeyName, valExpr, call.Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "set_talent(key, value?) 的第一个参数必须是素質标识符或字符串。", call.Span));
                    }

                    continue;
                }

                // 6. set_<key>(v) / set_<key>(v1, v2, ...)
                if (name.StartsWith("set_", StringComparison.Ordinal) && name.Length > 4)
                {
                    string fieldKey = name[4..];
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    bool recurseObj = fieldKey is "schedule" or "talents";
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr;
                    if (call.Arguments.Count == 1)
                    {
                        var single = Wrap(call.Arguments[0].Value);
                        valExpr = ArrayConfigFields.Contains(fieldKey) && single is not ArrayLiteralExpr and not ObjectLiteralExpr
                            ? new ArrayLiteralExpr([new ArrayElement(false, single)], call.Span)
                            : single;
                    }
                    else
                    {
                        valExpr = new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    }
                    AppendEntry(new ConfigEntry(fieldKey, valExpr, call.Span));
                    continue;
                }

                // 7. add_<key>(a, b, ...)
                if (name.StartsWith("add_", StringComparison.Ordinal) && name.Length > 4)
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = name[4..];
                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    bool recurseObj = fieldKey is "schedule" or "talents";
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr or ObjectLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry(name, valExpr, call.Span));
                    continue;
                }

                // 8. remove_<key>(a, b, ...)
                if (name.StartsWith("remove_", StringComparison.Ordinal) && name.Length > 7)
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = name[7..];
                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry(name, valExpr, call.Span));
                    continue;
                }
            }

            // 非 Xmake 指令（标准花括号 ConfigDecl / DefaultsDecl / IncludeDecl / const / enum / #assert 或非法运行期语句）
            FlushOpenEntity();
            FlushRootDefaults();
            output.Add(decl);
        }

        FlushOpenEntity();
        FlushRootDefaults();
        return output;
    }

    private const int MaxRecoveredErrors = 32;

    private static (List<EraDecl> Decls, List<EraDiagnostic> Diagnostics) ParseDeclsWithRecovery(
        EraToken[] tokens,
        string filePath,
        int startLine,
        ParseError<EraToken> initialError)
    {
        var decls = new List<EraDecl>();
        var diagnostics = new List<EraDiagnostic>();
        var seenLocations = new HashSet<(int Line, int Col)>();
        int pos = 0;

        while (pos < tokens.Length && diagnostics.Count < MaxRecoveredErrors)
        {
            var slice = tokens.AsSpan(pos);
            var declResult = SingleTopLevelDeclParser.Parse(slice);
            if (declResult.Success && declResult.Value.EndOffset > 0)
            {
                decls.Add(declResult.Value.Decl);
                pos += declResult.Value.EndOffset;
                continue;
            }

            // 若当前位置是函数头 + `{`，深入函数体执行语句级错误恢复，保留有效语句并收集函数内所有语法错误
            var fnHdrResult = FunctionHeaderBeforeBraceParser.Parse(slice);
            if (fnHdrResult.Success && fnHdrResult.Value.BodyStartOffset > 0)
            {
                var h = fnHdrResult.Value;
                int openBraceIdx = pos + h.BodyStartOffset - 1;
                int bodyStart = pos + h.BodyStartOffset;
                int closeBraceIdx = FindMatchingCloseBrace(tokens, openBraceIdx);
                int bodyEnd = closeBraceIdx >= 0 ? closeBraceIdx : tokens.Length;

                var bodyStmts = ParseStatementsWithRecovery(
                    tokens, bodyStart, bodyEnd, filePath, startLine, diagnostics, seenLocations);

                if (closeBraceIdx < 0)
                {
                    var eofSpan = tokens.Length > 0
                        ? tokens[^1].Span
                        : new SourceSpan(filePath, startLine, 1, 0);
                    AddUniqueSyntaxError(
                        diagnostics,
                        seenLocations,
                        eofSpan,
                        $"函数 '{h.Name.Text}' 缺少闭合花括号 '}}'。");
                }

                var endSpan = closeBraceIdx >= 0 ? tokens[closeBraceIdx].Span : h.OpenBrace.Span;
                var block = new BlockStmt(bodyStmts, h.OpenBrace.Span.Merge(endSpan));
                decls.Add(new FunctionDecl(
                    h.Attrs,
                    h.IsExport,
                    h.Name.Text,
                    h.Params,
                    h.ReturnType,
                    block,
                    h.Name.Span.Merge(endSpan),
                    h.TypeParams));

                pos = closeBraceIdx >= 0 ? closeBraceIdx + 1 : tokens.Length;
                continue;
            }

            // 顶层声明或顶层语句失败：记录精确诊断并同步跳转到下一个顶层声明边界
            var err = declResult.Error ?? initialError;
            var errSpan = ResolveErrorSpan(err, tokens, pos, tokens.Length, filePath, startLine);
            AddUniqueSyntaxError(diagnostics, seenLocations, errSpan, $"语法错误: {err.RenderErrorMessage()}");

            int nextPos = AdvanceToNextTopLevelSync(tokens, pos);
            pos = nextPos > pos ? nextPos : pos + 1;
        }

        if (diagnostics.Count == 0)
        {
            var fallbackSpan = ResolveErrorSpan(initialError, tokens, 0, tokens.Length, filePath, startLine);
            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"语法错误: {initialError.RenderErrorMessage()}", fallbackSpan));
        }

        return (decls, diagnostics);
    }

    private static List<EraStmt> ParseStatementsWithRecovery(
        EraToken[] tokens,
        int start,
        int end,
        string filePath,
        int startLine,
        List<EraDiagnostic> diagnostics,
        HashSet<(int Line, int Col)> seenLocations)
    {
        var stmts = new List<EraStmt>();
        int cur = start;

        while (cur < end && diagnostics.Count < MaxRecoveredErrors)
        {
            // 跳过孤立分号
            if (tokens[cur].Kind == EraTokenKind.Semicolon)
            {
                cur++;
                continue;
            }

            var slice = tokens.AsSpan(cur, end - cur);
            var stmtResult = SingleStmtWithOffsetParser.Parse(slice);
            if (stmtResult.Success && stmtResult.Value.EndOffset > 0)
            {
                stmts.Add(stmtResult.Value.Stmt);
                cur += stmtResult.Value.EndOffset;
                continue;
            }

            var err = stmtResult.Error!;
            var errSpan = ResolveErrorSpan(err, tokens, cur, end, filePath, startLine);
            AddUniqueSyntaxError(diagnostics, seenLocations, errSpan, $"语法错误: {err.RenderErrorMessage()}");

            int nextCur = AdvanceToNextStatementSync(tokens, cur, end);
            cur = nextCur > cur ? nextCur : cur + 1;
        }

        return stmts;
    }

    private static int FindMatchingCloseBrace(EraToken[] tokens, int openBraceIdx)
    {
        int depth = 1;
        for (int i = openBraceIdx + 1; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == EraTokenKind.LBrace) depth++;
            else if (tokens[i].Kind == EraTokenKind.RBrace)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static int AdvanceToNextTopLevelSync(EraToken[] tokens, int start)
    {
        if (start >= tokens.Length) return tokens.Length;

        int startLine = tokens[start].Span.Line;
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;

        if (tokens[start].Kind == EraTokenKind.LBrace) braceDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LParen) parenDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LBracket) bracketDepth = 1;
        else if (tokens[start].Kind is EraTokenKind.RBrace or EraTokenKind.Semicolon) return start + 1;

        for (int i = start + 1; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            int totalDepth = braceDepth + parenDepth + bracketDepth;

            if (totalDepth == 0)
            {
                if (tok.Kind == EraTokenKind.Semicolon) return i + 1;
                if (tok.Kind == EraTokenKind.RBrace) return i + 1;
                if (IsTopLevelDeclarationStarter(tok.Kind) && tok.Span.Line > startLine) return i;
                if (tok.Span.Line > startLine) return i;
            }

            switch (tok.Kind)
            {
                case EraTokenKind.LBrace:
                    braceDepth++;
                    break;
                case EraTokenKind.RBrace:
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0) return i + 1;
                    }
                    break;
                case EraTokenKind.LParen:
                    parenDepth++;
                    break;
                case EraTokenKind.RParen:
                    if (parenDepth > 0) parenDepth--;
                    break;
                case EraTokenKind.LBracket:
                    bracketDepth++;
                    break;
                case EraTokenKind.RBracket:
                    if (bracketDepth > 0) bracketDepth--;
                    break;
            }
        }

        return tokens.Length;
    }

    private static int AdvanceToNextStatementSync(EraToken[] tokens, int start, int end)
    {
        if (start >= end) return end;

        int startLine = tokens[start].Span.Line;
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;

        if (tokens[start].Kind == EraTokenKind.LBrace) braceDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LParen) parenDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LBracket) bracketDepth = 1;
        else if (tokens[start].Kind is EraTokenKind.RBrace or EraTokenKind.Semicolon) return start + 1;

        for (int i = start + 1; i < end; i++)
        {
            var tok = tokens[i];
            int totalDepth = braceDepth + parenDepth + bracketDepth;

            if (totalDepth == 0)
            {
                if (tok.Kind == EraTokenKind.Semicolon) return i + 1;
                if (tok.Kind == EraTokenKind.RBrace) return i + 1;
                if (IsStatementStarter(tok.Kind) && tok.Span.Line > startLine) return i;
                if (tok.Span.Line > startLine) return i;
            }

            switch (tok.Kind)
            {
                case EraTokenKind.LBrace:
                    braceDepth++;
                    break;
                case EraTokenKind.RBrace:
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0) return i + 1;
                    }
                    break;
                case EraTokenKind.LParen:
                    parenDepth++;
                    break;
                case EraTokenKind.RParen:
                    if (parenDepth > 0) parenDepth--;
                    break;
                case EraTokenKind.LBracket:
                    bracketDepth++;
                    break;
                case EraTokenKind.RBracket:
                    if (bracketDepth > 0) bracketDepth--;
                    break;
            }
        }

        return end;
    }

    private static bool IsTopLevelDeclarationStarter(EraTokenKind kind) => kind is
        EraTokenKind.At or EraTokenKind.Export or EraTokenKind.Import or EraTokenKind.Include
        or EraTokenKind.Defaults or EraTokenKind.Function or EraTokenKind.Record or EraTokenKind.Class or EraTokenKind.Partial
        or EraTokenKind.Interface or EraTokenKind.Enum
        or EraTokenKind.Chara or EraTokenKind.Talent or EraTokenKind.Flag
        or EraTokenKind.Item or EraTokenKind.Location or EraTokenKind.Game
        or EraTokenKind.CustomConfigKind
        or EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local
        or EraTokenKind.If or EraTokenKind.For or EraTokenKind.While or EraTokenKind.Repeat
        or EraTokenKind.Return or EraTokenKind.Defer or EraTokenKind.Using
        or EraTokenKind.HashAssert or EraTokenKind.HashRun;

    private static bool IsStatementStarter(EraTokenKind kind) => kind is
        EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local or EraTokenKind.Static
        or EraTokenKind.If or EraTokenKind.For or EraTokenKind.While or EraTokenKind.Repeat
        or EraTokenKind.Return or EraTokenKind.Break or EraTokenKind.Continue
        or EraTokenKind.Defer or EraTokenKind.Using or EraTokenKind.Switch
        or EraTokenKind.HashAssert or EraTokenKind.HashRun or EraTokenKind.Function;

    private static SourceSpan ResolveErrorSpan(
        ParseError<EraToken> err,
        EraToken[] tokens,
        int sliceStart,
        int sliceEnd,
        string filePath,
        int startLine)
    {
        if (err.Unexpected.HasValue)
        {
            return err.Unexpected.Value.Span;
        }

        if (sliceEnd > sliceStart && sliceEnd <= tokens.Length)
        {
            return tokens[sliceEnd - 1].Span;
        }

        return tokens.Length > 0
            ? tokens[^1].Span
            : new SourceSpan(filePath, startLine, 1, 0);
    }

    private static void AddUniqueSyntaxError(
        List<EraDiagnostic> diagnostics,
        HashSet<(int Line, int Col)> seenLocations,
        SourceSpan span,
        string message)
    {
        if (seenLocations.Add((span.Line, span.Column)))
        {
            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, message, span));
        }
    }

    internal static (EraExpr? Expr, IReadOnlyList<EraDiagnostic> Diagnostics) ParseExpressionSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = ExprParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"表达式语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    internal static (EraStmt? Stmt, IReadOnlyList<EraDiagnostic> Diagnostics) ParseStatementSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = StmtParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"语句语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    internal static (IReadOnlyList<EraAttribute>? Attributes, IReadOnlyList<EraDiagnostic> Diagnostics) ParseAttributesSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = AttributesParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"特性语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    private static Parser<EraToken, EraTypeRef> BuildTypeRefParser()
    {
        Parser<EraToken, EraTypeRef>? typeRef = null;
        var lazyType = Rec(() => typeRef!);

        // 函数类型参数：支持 (x: T, y: int) => R 或 (T, int) => R 或 () => void
        var fnParamType = OneOf(
            Try(Tok(EraTokenKind.Identifier).Before(Tok(EraTokenKind.Colon)).Then(lazyType)),
            lazyType);

        var fnType = Try(Map(
            (open, ps, _, _, ret) => (EraTypeRef)new FunctionTypeRef(ps.ToArray(), ret, open.Span.Merge(ret.Span)),
            Tok(EraTokenKind.LParen),
            fnParamType.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Arrow),
            lazyType));

        // 泛型或基础类型：Box<int> / Map<string, Pair<int, string>> / Chara
        var genericArgs = Try(
            lazyType.SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
                .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater)));

        var namedType = Map(
            (id, targs) => targs.HasValue
                ? (EraTypeRef)new GenericTypeRef(id.Text, targs.Value.ToArray(), id.Span)
                : new SimpleTypeRef(id.Text, id.Span),
            Tok(EraTokenKind.Identifier),
            genericArgs.Optional());

        var baseType = OneOf(fnType, namedType);

        var suffix = OneOf(
            Tok(EraTokenKind.Question).Select(q => (Func<EraTypeRef, EraTypeRef>)(inner => new NullableTypeRef(inner, inner.Span.Merge(q.Span)))),
            Try(Tok(EraTokenKind.LBracket).Then(Tok(EraTokenKind.RBracket)))
                .Select(rb => (Func<EraTypeRef, EraTypeRef>)(inner => new ArrayTypeRef(inner, inner.Span.Merge(rb.Span)))));

        typeRef = baseType.Then(suffix.Many(), (head, ops) =>
        {
            var cur = head;
            foreach (var op in ops) cur = op(cur);
            return cur;
        });

        return typeRef;
    }

    private static Parser<EraToken, EraParam> BuildParamParser(Parser<EraToken, EraExpr> lazyExpr, bool allowAccessModifier)
    {
        var access = allowAccessModifier
            ? OneOf(Tok(EraTokenKind.Public), Tok(EraTokenKind.Private)).Optional()
            : Return(Maybe.Nothing<EraToken>());

        var ro = allowAccessModifier
            ? Tok(EraTokenKind.ReadOnly).Optional()
            : Return(Maybe.Nothing<EraToken>());

        var spreadOpt = allowAccessModifier
            ? Return(Maybe.Nothing<EraToken>())
            : Tok(EraTokenKind.Spread).Optional();

        // 统一参数与字段语法（对齐 function / record / class / interface）：
        // [public|private] [readonly] [...]name[: Type] [= default]
        return Map(
            (acc, r, spread, name, typeOpt, defOpt) => new EraParam(
                name.Text,
                typeOpt.GetValueOrDefault(),
                defOpt.GetValueOrDefault(),
                acc.HasValue ? acc.Value.Text : null,
                r.HasValue,
                spread.HasValue ? spread.Value.Span.Merge(name.Span) : name.Span,
                IsParams: spread.HasValue),
            access,
            ro,
            spreadOpt,
            ExprIdent,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Assign).Then(lazyExpr).Optional());
    }

    private static long ParseInt(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(text[2..], 16)
            : long.Parse(text, CultureInfo.InvariantCulture);

    private static EraExpr ParseTemplateString(EraToken token)
    {
        var parts = new List<TemplatePart>();
        string raw = token.Text;
        int pos = 0;

        while (pos < raw.Length)
        {
            int idx = raw.IndexOf("${", pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                if (pos < raw.Length) parts.Add(new TemplatePart(false, raw[pos..], null));
                break;
            }

            if (idx > pos)
            {
                parts.Add(new TemplatePart(false, raw[pos..idx], null));
            }

            int depth = 1;
            int cursor = idx + 2;
            while (cursor < raw.Length && depth > 0)
            {
                if (raw[cursor] == '{') depth++;
                else if (raw[cursor] == '}') depth--;
                cursor++;
            }

            string exprSrc = raw[(idx + 2)..(cursor - 1)];
            var (exprTokens, _) = EraLexer.Tokenize(exprSrc, token.Span.FilePath);
            var parsed = ExprParser.Before(End).Parse(exprTokens);
            parts.Add(new TemplatePart(true, exprSrc, parsed.Success ? parsed.Value : new StringLiteralExpr($"${{{exprSrc}}}", token.Span)));
            pos = cursor;
        }

        return new TemplateStringExpr(parts, token.Span);
    }
}
