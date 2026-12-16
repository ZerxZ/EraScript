using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraExpr> BuildPostfix(Parser<EraToken, EraExpr> primary,
        Parser<EraToken, IReadOnlyList<EraTypeRef>> typeArgList, Parser<EraToken, SwitchArm> switchArm)
    {
        // 后缀操作链：.member / ?.member / (args) / ?.(args) / [idx] / [^idx] / [a..b] / switch { ... } / with { ... }
        var postfixMember = Map(
            (op, name) => (Func<EraExpr, EraExpr>)(target =>
                new MemberExpr(target, name.Text, op.Kind == EraTokenKind.QuestionDot, target.Span.Merge(name.Span))),
            Try(OneOf(Tok(EraTokenKind.Dot), Tok(EraTokenKind.QuestionDot)).Before(Lookahead(IdentOrKeywordAsName))),
            IdentOrKeywordAsName);

        var postfixOptCall = Map(
            (_, args) => (Func<EraExpr, EraExpr>)(target => new CallExpr(target, args, true, target.Span)),
            Try(Tok(EraTokenKind.QuestionDot).Before(Lookahead(Tok(EraTokenKind.LParen)))),
            ArgumentList);

        var postfixGenericCall = Map(
            (typeArgs, args) => (Func<EraExpr, EraExpr>)(target => new CallExpr(target, args, false, target.Span, typeArgs)),
            Try(typeArgList.Before(Lookahead(Tok(EraTokenKind.LParen)))),
            ArgumentList);

        var postfixCall = ArgumentList.Select(args =>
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
            ArgumentList);

        var postfixSlice = Try(Map(
            (open, start, _, end, close) => (Func<EraExpr, EraExpr>)(target =>
                new SliceExpr(target, start.GetValueOrDefault(), end.GetValueOrDefault(), target.Span.Merge(close.Span))),
            Tok(EraTokenKind.LBracket),
            ExprParser.Optional(),
            Tok(EraTokenKind.Range),
            ExprParser.Optional(),
            Tok(EraTokenKind.RBracket)));

        var postfixIndex = Map(
            (open, fromEnd, idx, close) => (Func<EraExpr, EraExpr>)(target =>
                !fromEnd.HasValue && idx is BinaryExpr { Operator: ".." } rangeBin
                    ? new SliceExpr(target, rangeBin.Left, rangeBin.Right, target.Span.Merge(close.Span))
                    : new IndexExpr(target, idx, fromEnd.HasValue, target.Span.Merge(close.Span))),
            Tok(EraTokenKind.LBracket),
            Tok(EraTokenKind.Caret).Optional(),
            ExprParser,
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
            BuildObjectEntry(allowLuaKeys: false).SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace));

        return primary.Then(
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
    }
}
