using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using Pidgin.Expression;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraExpr> BuildOperators(Parser<EraToken, EraExpr> postfixTerm)
    {
        var isNull = OneOf(
            Try(Tok(EraTokenKind.Is).Then(Tok(EraTokenKind.Not)).Then(Tok(EraTokenKind.Null)))
                .ThenReturn<Func<EraExpr, EraExpr>>(e => new IsNullExpr(e, true, e.Span)),
            Try(Tok(EraTokenKind.Is).Then(Tok(EraTokenKind.Null)))
                .ThenReturn<Func<EraExpr, EraExpr>>(e => new IsNullExpr(e, false, e.Span)));

        var contains = Tok(EraTokenKind.In)
            .ThenReturn<Func<EraExpr, EraExpr, EraExpr>>((l, r) => new InExpr(l, r, false, l.Span.Merge(r.Span)));
        var notContains = Try(Tok(EraTokenKind.Not).Then(Tok(EraTokenKind.In)))
            .ThenReturn<Func<EraExpr, EraExpr, EraExpr>>((l, r) => new InExpr(l, r, true, l.Span.Merge(r.Span)));
        var pipe = Tok(EraTokenKind.Pipe)
            .ThenReturn<Func<EraExpr, EraExpr, EraExpr>>((l, r) => new PipeExpr(l, r, l.Span.Merge(r.Span)));

        // 从高到低排列。同一行的 And 共享优先级，InfixR 表示右结合。
        var core = ExpressionParser.Build<EraToken, EraExpr>(postfixTerm,
        [
            Operator.PrefixChainable(
                Prefix(EraTokenKind.Bang, "!"), Prefix(EraTokenKind.Not, "!"),
                Prefix(EraTokenKind.Hash, "#"), Prefix(EraTokenKind.Minus, "-")),
            Operator.InfixL(Binary(EraTokenKind.Star, "*"))
                .And(Operator.InfixL(Binary(EraTokenKind.Slash, "/")))
                .And(Operator.InfixL(Binary(EraTokenKind.Percent, "%"))),
            Operator.InfixL(Binary(EraTokenKind.Plus, "+"))
                .And(Operator.InfixL(Binary(EraTokenKind.Minus, "-"))),
            Operator.InfixR(Binary(EraTokenKind.Range, "..")),
            Operator.InfixL(Comparison(EraTokenKind.Less, "<"))
                .And(Operator.InfixL(Comparison(EraTokenKind.LessEqual, "<=")))
                .And(Operator.InfixL(Comparison(EraTokenKind.Greater, ">")))
                .And(Operator.InfixL(Comparison(EraTokenKind.GreaterEqual, ">="))),
            Operator.Postfix(isNull),
            Operator.InfixL(Binary(EraTokenKind.Equal, "=="))
                .And(Operator.InfixL(Binary(EraTokenKind.NotEqual, "!=")))
                .And(Operator.InfixL(contains))
                .And(Operator.InfixL(notContains)),
            Operator.InfixL(Binary(EraTokenKind.And, "&&")),
            Operator.InfixL(Binary(EraTokenKind.Or, "||")),
            Operator.InfixR(Binary(EraTokenKind.Coalesce, "??")),
            Operator.InfixL(pipe),
        ]);

        return BuildAssignment(BuildConditional(core));
    }

    private static Parser<EraToken, Func<EraExpr, EraExpr>> Prefix(EraTokenKind kind, string op) =>
        Tok(kind).ThenReturn<Func<EraExpr, EraExpr>>(e => new UnaryExpr(op, e, e.Span));

    private static Parser<EraToken, Func<EraExpr, EraExpr, EraExpr>> Binary(EraTokenKind kind, string op) =>
        Tok(kind).ThenReturn<Func<EraExpr, EraExpr, EraExpr>>((l, r) => new BinaryExpr(op, l, r, l.Span.Merge(r.Span)));

    private static Parser<EraToken, Func<EraExpr, EraExpr, EraExpr>> Comparison(EraTokenKind kind, string op) =>
        Tok(kind).ThenReturn<Func<EraExpr, EraExpr, EraExpr>>((left, right) =>
        {
            var span = left.Span.Merge(right.Span);
            return left switch
            {
                BinaryExpr { Operator: "<" or "<=" or ">" or ">=" } first =>
                    new ChainedComparisonExpr([first.Left, first.Right, right], [first.Operator, op], span),
                ChainedComparisonExpr chain =>
                    new ChainedComparisonExpr([.. chain.Operands, right], [.. chain.Operators, op], span),
                _ => new BinaryExpr(op, left, right, span),
            };
        });

    // 分支和赋值右侧从完整表达式重新进入，允许嵌套条件和连续赋值。
    private static Parser<EraToken, EraExpr> BuildConditional(Parser<EraToken, EraExpr> core) =>
        core.Then(
            Map((yes, _, no) => (yes, no),
                Tok(EraTokenKind.Question).Then(ExprParser),
                Tok(EraTokenKind.Colon),
                ExprParser).Optional(),
            (cond, branch) => branch.HasValue
                ? new ConditionalExpr(cond, branch.Value.yes, branch.Value.no, cond.Span.Merge(branch.Value.no.Span))
                : cond);

    private static Parser<EraToken, EraExpr> BuildAssignment(Parser<EraToken, EraExpr> conditional)
    {
        var assignOp = OneOf(
            Tok(EraTokenKind.Assign),
            Tok(EraTokenKind.PlusAssign),
            Tok(EraTokenKind.MinusAssign),
            Tok(EraTokenKind.StarAssign),
            Tok(EraTokenKind.SlashAssign),
            Tok(EraTokenKind.CoalesceAssign));

        return conditional.Then(
            assignOp.Then(ExprParser, (op, val) => (op.Text, val)).Optional(),
            (lhs, rhs) => rhs.HasValue
                ? new AssignExpr(rhs.Value.Text, lhs, rhs.Value.val, lhs.Span.Merge(rhs.Value.val.Span))
                : lhs);
    }
}
