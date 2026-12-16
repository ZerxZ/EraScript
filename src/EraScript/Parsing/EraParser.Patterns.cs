using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraPattern> BuildPattern(Parser<EraToken, EraExpr> literal)
    {
        // 属性模式可以嵌套，match、switch 语句和表达式共享模式规则。
        Parser<EraToken, EraPattern>? patternRef = null;
        var lazyPattern = Rec(() => patternRef!);

        var patternConst = OneOf(
            literal,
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
        return patternRef;
    }

    private static Parser<EraToken, Maybe<EraExpr>> BuildSwitchGuard()
    {
        // when active => 中的箭头属于分支，避免把 active 解析为箭头函数的形参。
        var condition = OneOf(
            Try(Tok(EraTokenKind.Identifier).Before(Lookahead(OneOf(Tok(EraTokenKind.Arrow), Tok(EraTokenKind.Colon)))))
                .Select(id => (EraExpr)new IdentExpr(id.Text, id.Span)),
            ExprParser);
        return Tok(EraTokenKind.When).Then(condition).Optional();
    }

    private static Parser<EraToken, SwitchArm> BuildSwitchArm(
        Parser<EraToken, EraPattern> pattern, Parser<EraToken, Maybe<EraExpr>> switchGuard)
    {
        return Map(
            (pat, guard, _, res) => new SwitchArm(pat, guard.GetValueOrDefault(), res, pat.Span.Merge(res.Span)),
            pattern,
            switchGuard,
            Tok(EraTokenKind.Arrow),
            ExprParser);
    }

    private static Parser<EraToken, EraExpr> BuildMatchExpression(Parser<EraToken, SwitchArm> switchArm)
    {
        // 上下文关键字 match 表达式：match (#complete)? (subject) { pat => expr, ... }
        // 仅在 `(expr) {` 紧随其后时才提交，绝不影响变量或函数名 `match(...)`
        return Map(
            (hdr, _, arms, close) => (EraExpr)new SwitchExpr(hdr.subject, arms.ToArray(), hdr.kw.Span.Merge(close.Span), hdr.complete.HasValue),
            Try(Map(
                (kw, complete, subject) => (kw, complete, subject),
                Tok(EraTokenKind.Identifier).Where(t => t.Text == "match"),
                Tok(EraTokenKind.HashComplete).Optional(),
                Parenthesized(ExprParser))
                .Before(Lookahead(Tok(EraTokenKind.LBrace)))),
            Tok(EraTokenKind.LBrace),
            switchArm.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace));
    }

    private static Parser<EraToken, EraStmt> BuildSwitchStatement(
        Parser<EraToken, EraPattern> pattern, Parser<EraToken, Maybe<EraExpr>> switchGuard)
    {
        // Jai 风格 switch 语句（统一使用 case <pat>: ，无隐式穿透 + 显式 #through + #complete）
        var switchCaseBranch = Map(
            (kw, pat, guard, _, stmts) => new SwitchCaseBranch(
                pat,
                guard.GetValueOrDefault(),
                stmts.ToArray(),
                kw.Span.Merge(pat.Span)),
            Tok(EraTokenKind.Case),
            pattern,
            switchGuard,
            Tok(EraTokenKind.Colon),
            StmtParser.Many());

        return OneOf(
            Map(
                (kw, completeOpt, subject, _, cases, close) => (EraStmt)new SwitchStmt(
                    subject,
                    completeOpt.HasValue,
                    cases.ToArray(),
                    kw.Span.Merge(close.Span)),
                Tok(EraTokenKind.Switch),
                Tok(EraTokenKind.HashComplete).Optional(),
                Parenthesized(ExprParser),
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
                    Parenthesized(ExprParser),
                    Tok(EraTokenKind.LBrace))
                    .Before(Lookahead(Tok(EraTokenKind.Case)))),
                switchCaseBranch.Many(),
                Tok(EraTokenKind.RBrace)));
    }
}
