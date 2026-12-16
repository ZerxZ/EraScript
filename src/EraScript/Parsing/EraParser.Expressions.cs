using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, IReadOnlyList<EraCallArg>> BuildArguments()
    {
        // 函数/特性参数：支持命名参数 name: expr、.erc 符号实参（如 set_kind(enum) / set_tags(indoor, public)）或位置参数 expr
        var callArg = OneOf(
            Try(IdentOrKeywordAsName.Before(Tok(EraTokenKind.Colon)).Then(ExprParser,
                (name, val) => new EraCallArg(name.Text, val, name.Span.Merge(val.Span)))),
            Try(OneOf(Tok(EraTokenKind.Enum), Tok(EraTokenKind.Public), Tok(EraTokenKind.Private))
                .Before(Lookahead(OneOf(Tok(EraTokenKind.RParen), Tok(EraTokenKind.Comma))))
                .Select(tok => new EraCallArg(null, new IdentExpr(tok.Text, tok.Span), tok.Span))),
            ExprParser.Select(val => new EraCallArg(null, val, val.Span)));

        return callArg.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen))
            .Select(xs => (IReadOnlyList<EraCallArg>)xs.ToArray());
    }

    private static Parser<EraToken, EraExpr> BuildArrowFunction()
    {
        // 短箭头函数：x => expr / (a, b) => { ... }
        var arrowBody = OneOf(
            BlockParser.Select(b => (Expr: (EraExpr?)null, Block: (BlockStmt?)b)),
            ExprParser.Select(e => (Expr: (EraExpr?)e, Block: (BlockStmt?)null)));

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
                ps,
                body.Expr,
                body.Block,
                open.Span),
            Tok(EraTokenKind.LParen),
            ParameterItems,
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Arrow),
            arrowBody));

        return OneOf(singleParamArrow, multiParamArrow);
    }

    private static Parser<EraToken, EraExpr> BuildPrimary(Parser<EraToken, EraExpr> literal,
        Parser<EraToken, IReadOnlyList<EraTypeRef>> typeArgList, Parser<EraToken, EraExpr> matchExpression)
    {
        // if 表达式：if (cond) { ... } else { ... }
        var ifExpr = Try(Map(
            (kw, cond, thenBlk, _, elseBlk) => (EraExpr)new IfExpr(cond, thenBlk, elseBlk, kw.Span.Merge(elseBlk.Span)),
            Tok(EraTokenKind.If),
            Parenthesized(ExprParser),
            BlockParser,
            Tok(EraTokenKind.Else),
            BlockParser));

        // new ClassName<T>(args) / new ClassName(args)
        var newExpr = Map(
            (kw, typeTok, typeArgs, args) => (EraExpr)new NewExpr(typeTok.Text, args, kw.Span, typeArgs.GetValueOrDefault()),
            Tok(EraTokenKind.New),
            Tok(EraTokenKind.Identifier),
            typeArgList.Optional(),
            ArgumentList);

        // Jai 风格编译期求值表达式：#run expr
        var comptimeRunExpr = Map(
            (kw, expr) => (EraExpr)new ComptimeRunExpr(expr, kw.Span.Merge(expr.Span)),
            Tok(EraTokenKind.HashRun),
            ExprParser);

        // Lua 匿名函数表达式：function(a, b) return a + b end
        var luaAnonFunc = Map(
            (kw, ps, _, body) => (EraExpr)new ArrowFnExpr(ps, null, body, kw.Span.Merge(body.Span)),
            Tok(EraTokenKind.Function),
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            FunctionBody);

        return OneOf(
            literal,
            Tok(EraTokenKind.TemplateString).Select(ParseTemplateString),
            Tok(EraTokenKind.This).Select(t => (EraExpr)new ThisExpr(t.Span)),
            comptimeRunExpr,
            newExpr,
            luaAnonFunc,
            ifExpr,
            matchExpression,
            BuildArrowFunction(),
            BuildArrayLiteral(),
            BuildTableLiteral(),
            Parenthesized(ExprParser),
            ExprIdent.Select(t => (EraExpr)new IdentExpr(t.Text, t.Span)));
    }
}
