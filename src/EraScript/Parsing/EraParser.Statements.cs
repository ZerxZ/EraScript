using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, BlockStmt> BuildBlock()
    {
        return Map(
            (open, stmts, close) => new BlockStmt(stmts.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBrace),
            StmtParser.Many(),
            Tok(EraTokenKind.RBrace));
    }

    private static Parser<EraToken, BlockStmt> BuildLuaBlock()
    {
        return Map(
            (stmts, endTok) => new BlockStmt(stmts.ToArray(), endTok.Span),
            StmtParser.Many(),
            Tok(EraTokenKind.End));
    }

    private static Parser<EraToken, EraStmt> BuildLocalFunctions()
    {
        // Lua 块级局部函数语句：local function name(ps) ... end / { ... }
        var localFuncStmt = Try(Map(
            (kw, _, name, ps, _, body) => (EraStmt)new VarDeclStmt(
                false,
                name.Text,
                null,
                new ArrowFnExpr(ps, null, body, kw.Span.Merge(body.Span)),
                kw.Span.Merge(body.Span),
                IsLuaStyle: true),
            Tok(EraTokenKind.Local),
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.Identifier),
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            FunctionBody));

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
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            FunctionBody));

        return OneOf(localFuncStmt, luaMemberFuncStmt);
    }

    private static Parser<EraToken, EraStmt> BuildStatements(
        Parser<EraToken, EraStmt> variable, Parser<EraToken, EraStmt> switchStatement)
    {
        // Jai 风格 defer 作用域退出清理
        var deferStmt = Map(
            (kw, body) => (EraStmt)new DeferStmt(body, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Defer),
            StmtParser);

        // Jai 风格 using 作用域成员导入（无缩进嵌套）
        var usingStmt = Map(
            (kw, target, _) => (EraStmt)new UsingStmt(target, kw.Span.Merge(target.Span)),
            Tok(EraTokenKind.Using),
            ExprParser,
            OptionalSemi);

        // Jai 风格 #assert(cond, "msg") 编译期断言
        var comptimeAssertStmt = Map(
            (kw, _, cond, msgOpt, _, _) => (EraStmt)new ComptimeAssertStmt(
                cond,
                msgOpt.HasValue ? msgOpt.Value.Text : null,
                kw.Span.Merge(cond.Span)),
            Tok(EraTokenKind.HashAssert),
            Tok(EraTokenKind.LParen),
            ExprParser,
            Tok(EraTokenKind.Comma).Then(Tok(EraTokenKind.StringLiteral)).Optional(),
            Tok(EraTokenKind.RParen),
            OptionalSemi);

        var returnStmt = Map(
            (kw, val, _) => (EraStmt)new ReturnStmt(val.GetValueOrDefault(), kw.Span),
            Tok(EraTokenKind.Return),
            Try(ExprParser).Optional(),
            OptionalSemi);

        var throughStmt = Tok(EraTokenKind.HashThrough).Before(OptionalSemi).Select(t => (EraStmt)new ThroughStmt(t.Span));

        var breakStmt = Tok(EraTokenKind.Break).Before(OptionalSemi).Select(t => (EraStmt)new BreakStmt(t.Span));
        var continueStmt = Tok(EraTokenKind.Continue).Before(OptionalSemi).Select(t => (EraStmt)new ContinueStmt(t.Span));
        var exprStmt = ExprParser.Before(OptionalSemi).Select(e => (EraStmt)new ExprStmt(e, e.Span));

        // local function 和解构都以变量关键字开头，必须在普通变量声明之前尝试。
        return OneOf([
            BuildLocalFunctions(),
            BuildDestructuring(),
            variable,
            BuildIfStatement(),
            BuildWhileStatement(),
            BuildLuaForStatement(),
            BuildForStatement(),
            BuildLuaBlocks(),
            deferStmt,
            usingStmt,
            comptimeAssertStmt,
            switchStatement,
            throughStmt,
            returnStmt,
            breakStmt,
            continueStmt,
            BlockParser.Select(b => (EraStmt)b),
            exprStmt,
        ]);
    }
}
