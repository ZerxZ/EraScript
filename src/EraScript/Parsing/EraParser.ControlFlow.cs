using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraStmt> BuildIfStatement()
    {
        // Lua 风格 if cond then ... elseif cond2 then ... else ... end
        var luaElseIfClause = Map(
            (kw, cond, _, stmts) => (kw.Span, cond, branch: (EraStmt)new BlockStmt(stmts.ToArray(), kw.Span)),
            Tok(EraTokenKind.ElseIf),
            ExprParser,
            Tok(EraTokenKind.Then),
            StmtParser.Many());

        var luaIfStmt = Try(Map(
            (kw, cond, _, thenStmts, elseIfs, elseStmts, endTok) =>
            {
                EraStmt? tail = elseStmts.HasValue ? new BlockStmt(elseStmts.Value.ToArray(), endTok.Span) : null;
                var elseBranch = ChainElseIf(elseIfs, tail);
                return (EraStmt)new IfStmt(cond, new BlockStmt(thenStmts.ToArray(), kw.Span), elseBranch, kw.Span.Merge(endTok.Span), IsLuaStyle: true);
            },
            Tok(EraTokenKind.If),
            ExprParser,
            Tok(EraTokenKind.Then),
            StmtParser.Many(),
            luaElseIfClause.Many(),
            Tok(EraTokenKind.Else).Then(StmtParser.Many()).Optional(),
            Tok(EraTokenKind.End)));

        var cElseIfClause = Try(Map(
            (kw, cond, branch) => (kw.Span, cond, branch),
            Tok(EraTokenKind.Else).Then(Tok(EraTokenKind.If)),
            Parenthesized(ExprParser),
            StmtParser));

        var cIfStmt = Map(
            (kw, cond, thenBranch, elseIfs, elseBranch) =>
                (EraStmt)new IfStmt(cond, thenBranch, ChainElseIf(elseIfs, elseBranch.GetValueOrDefault()), kw.Span),
            Tok(EraTokenKind.If),
            Parenthesized(ExprParser),
            StmtParser,
            cElseIfClause.Many(),
            Tok(EraTokenKind.Else).Then(StmtParser).Optional());

        return OneOf(luaIfStmt, cIfStmt);
    }

    private static EraStmt? ChainElseIf(
        IEnumerable<(SourceSpan Span, EraExpr Condition, EraStmt Branch)> clauses, EraStmt? tail)
    {
        foreach (var (span, condition, branch) in clauses.Reverse())
            tail = new IfStmt(condition, branch, tail, span);

        return tail;
    }

    private static Parser<EraToken, EraStmt> BuildWhileStatement()
    {
        var luaWhileStmt = Try(Map(
            (kw, cond, _, body) => (EraStmt)new WhileStmt(cond, body, kw.Span.Merge(body.Span), IsLuaStyle: true),
            Tok(EraTokenKind.While),
            ExprParser,
            Tok(EraTokenKind.Do),
            LuaBlockParser));

        return OneOf(
            luaWhileStmt,
            Map(
                (kw, cond, body) => (EraStmt)new WhileStmt(cond, body, kw.Span.Merge(body.Span)),
                Tok(EraTokenKind.While),
                Parenthesized(ExprParser),
                BlockParser));
    }

    private static Parser<EraToken, EraStmt> BuildLuaForStatement()
    {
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
            Tok(EraTokenKind.Assign).Then(ExprParser),
            Tok(EraTokenKind.Comma).Then(ExprParser),
            Tok(EraTokenKind.Comma).Then(ExprParser).Optional(),
            Tok(EraTokenKind.Do).Then(LuaBlockParser)));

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
            ExprParser,
            Tok(EraTokenKind.Do),
            LuaBlockParser));

        return OneOf(luaForNumericStmt, luaForInStmt);
    }

    private static Parser<EraToken, EraStmt> BuildLuaBlocks()
    {
        // Lua repeat ... until cond 与 do ... end
        var repeatUntilStmt = Map(
            (kw, stmts, _, cond, _) => (EraStmt)new RepeatUntilStmt(
                new BlockStmt(stmts.ToArray(), kw.Span),
                cond,
                kw.Span.Merge(cond.Span)),
            Tok(EraTokenKind.Repeat),
            StmtParser.Many(),
            Tok(EraTokenKind.Until),
            ExprParser,
            OptionalSemi);

        var luaDoBlockStmt = Map(
            (kw, body) => (EraStmt)new BlockStmt(body.Statements, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Do),
            LuaBlockParser);

        return OneOf(repeatUntilStmt, luaDoBlockStmt);
    }

    private static Parser<EraToken, EraStmt> BuildForStatement()
    {
        // Jai 增强型 for 循环（兼容 .. 被解析为 BinaryExpr("..")）
        var forVarPrefix = Try(ExprIdent.Before(Tok(EraTokenKind.Of)));

        var forRangeHeader = OneOf(
            Try(Map(
                (varOpt, revOpt, startExpr, rangeOp, endExpr) => (varOpt, revOpt, startExpr, endExpr, inclusive: rangeOp.Kind == EraTokenKind.RangeInclusive),
                forVarPrefix.Optional(),
                Tok(EraTokenKind.Less).Optional(),
                ExprParser,
                OneOf(Tok(EraTokenKind.Range), Tok(EraTokenKind.RangeInclusive)),
                ExprParser).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))),
            Try(Map(
                (varOpt, revOpt, rangeBin) =>
                {
                    var b = (BinaryExpr)rangeBin;
                    return (varOpt, revOpt, startExpr: b.Left, endExpr: b.Right, inclusive: false);
                },
                forVarPrefix.Optional(),
                Tok(EraTokenKind.Less).Optional(),
                ExprParser.Where(e => e is BinaryExpr { Operator: ".." })).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))));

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
            BlockParser));

        var forOfHeader = Map(
            (varOpt, revOpt, iter) => (varOpt, revOpt, iter),
            forVarPrefix.Optional(),
            Tok(EraTokenKind.Less).Optional(),
            ExprParser).Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen));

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
            BlockParser);

        return OneOf(forRangeStmt, forOfStmt);
    }
}
