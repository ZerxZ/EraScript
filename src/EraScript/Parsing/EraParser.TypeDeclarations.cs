using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, (bool isPartial, EraToken name, IReadOnlyList<EraTypeParam>? tps)> BuildTypeHeader(
        EraTokenKind kind) =>
        Map((partialOpt, _, name, tps) =>
                (partialOpt.HasValue, name, (IReadOnlyList<EraTypeParam>?)tps.GetValueOrDefault()),
            Tok(EraTokenKind.Partial).Optional(),
            Tok(kind),
            Tok(EraTokenKind.Identifier),
            TypeParameterList.Optional());

    private static Parser<EraToken, DeclarationFactory> BuildRecordDeclaration()
    {
        var recordHeader = Map(
            (_, name, tps) => (name, tps: tps.GetValueOrDefault()),
            Tok(EraTokenKind.Record),
            Tok(EraTokenKind.Identifier),
            TypeParameterList.Optional());

        return Map(
            (hdr, fields, _) => (DeclarationFactory)((attrs, isExport) =>
                new RecordDecl(attrs, isExport, hdr.name.Text, fields, hdr.name.Span, hdr.tps)),
            recordHeader,
            ParameterList,
            OptionalSemi);
    }

    private static Parser<EraToken, DeclarationFactory> BuildClassDeclaration()
    {
        var primaryCtor = Parenthesized(BuildParameterItems(allowAccessModifier: true));
        var implementsClause = Tok(EraTokenKind.Colon)
            .Then(TypeRefParser.Separated(Tok(EraTokenKind.Comma)));

        return Try(Map(
            (hdr, ctor, ifaces, _, members, close) => (DeclarationFactory)((attrs, isExport) =>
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
                    ctor.GetValueOrDefault([]),
                    ifaceNames,
                    members.ToArray(),
                    hdr.name.Span.Merge(close.Span),
                    hdr.tps,
                    ifaceRefs,
                    IsPartial: hdr.isPartial);
            }),
            BuildTypeHeader(EraTokenKind.Class),
            primaryCtor.Optional(),
            implementsClause.Optional(),
            Tok(EraTokenKind.LBrace),
            BuildClassMember().Many(),
            Tok(EraTokenKind.RBrace)));
    }

    private static Parser<EraToken, ClassMember> BuildClassMember()
    {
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
            Tok(EraTokenKind.Arrow).Then(ExprParser).Optional(),
            BlockParser.Optional(),
            OptionalSemi));

        var classMethodHeader = Map(
            (acc, isStatic, name, tps) => (acc, isStatic, name, tps: tps.GetValueOrDefault()),
            accessMod,
            Tok(EraTokenKind.Static).Optional(),
            OneOf(Tok(EraTokenKind.Constructor), IdentOrKeywordAsName),
            TypeParameterList.Optional());

        var classMethodMember = Try(Map(
            (hdr, ps, ret, body) => (ClassMember)new ClassMethodMember(
                hdr.acc.HasValue ? hdr.acc.Value.Text : "public",
                hdr.isStatic.HasValue,
                hdr.name.Text,
                ps,
                ret.GetValueOrDefault(),
                body,
                hdr.name.Span.Merge(body.Span),
                hdr.tps),
            classMethodHeader,
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            BlockParser));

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
            Tok(EraTokenKind.Assign).Then(ExprParser).Optional(),
            OptionalSemi);

        return OneOf(classPropMember, classMethodMember, classFieldMember);
    }

    private static Parser<EraToken, DeclarationFactory> BuildInterfaceDeclaration()
    {
        var ifaceMethodHeader = Map(
            (name, tps) => (name, tps: tps.GetValueOrDefault()),
            IdentOrKeywordAsName,
            TypeParameterList.Optional());

        var ifaceMethodSig = Map(
            (hdr, ps, ret, _) => new InterfaceMethodSig(hdr.name.Text, ps, ret.GetValueOrDefault(), hdr.name.Span, hdr.tps),
            ifaceMethodHeader,
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            OptionalSemi);

        return Try(Map(
            (hdr, _, sigs, close) => (DeclarationFactory)((_, isExport) =>
                new InterfaceDecl(isExport, hdr.name.Text, sigs.ToArray(), hdr.name.Span.Merge(close.Span), hdr.tps, IsPartial: hdr.isPartial)),
            BuildTypeHeader(EraTokenKind.Interface),
            Tok(EraTokenKind.LBrace),
            ifaceMethodSig.Many(),
            Tok(EraTokenKind.RBrace)));
    }

    private static Parser<EraToken, DeclarationFactory> BuildEnumDeclaration()
    {
        var enumMember = Map(
            (name, valOpt) => new EnumMemberDecl(name.Text, valOpt.GetValueOrDefault(), name.Span),
            IdentOrKeywordAsName,
            Tok(EraTokenKind.Assign).Then(ExprParser).Optional());

        return Try(Map(
            (partialOpt, _, name, _, members, close) => (DeclarationFactory)((_, isExport) =>
                new EnumDecl(isExport, name.Text, members.ToArray(), name.Span.Merge(close.Span), IsPartial: partialOpt.HasValue)),
            Tok(EraTokenKind.Partial).Optional(),
            Tok(EraTokenKind.Enum),
            Tok(EraTokenKind.Identifier),
            Tok(EraTokenKind.LBrace),
            enumMember.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace)));
    }
}
