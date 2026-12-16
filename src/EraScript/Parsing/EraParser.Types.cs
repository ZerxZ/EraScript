using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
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
        var genericArgs = Try(BuildTypeArguments(lazyType));

        var namedType = Map(
            (id, targs) => targs.HasValue
                ? (EraTypeRef)new GenericTypeRef(id.Text, targs.Value, id.Span)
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

    private static Parser<EraToken, EraParam> BuildParamParser(bool allowAccessModifier)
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
            Tok(EraTokenKind.Assign).Then(ExprParser).Optional());
    }

    private static Parser<EraToken, IReadOnlyList<EraParam>> BuildParameterItems(bool allowAccessModifier) =>
        BuildParamParser(allowAccessModifier)
            .SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma))
            .Select(items => (IReadOnlyList<EraParam>)items.ToArray());

    private static Parser<EraToken, IReadOnlyList<EraTypeRef>> BuildTypeArguments(Parser<EraToken, EraTypeRef> type) =>
        type.SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater))
            .Select(items => (IReadOnlyList<EraTypeRef>)items.ToArray());

    private static Parser<EraToken, IReadOnlyList<EraTypeParam>> BuildTypeParameters()
    {
        // 泛型形参列表：<T, U: IComparable>
        var typeParam = Map(
            (name, constraint) => new EraTypeParam(name.Text, constraint.GetValueOrDefault(), name.Span),
            Tok(EraTokenKind.Identifier),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional());

        return typeParam
            .SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
            .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater))
            .Select(xs => (IReadOnlyList<EraTypeParam>)xs.ToArray());
    }
}
