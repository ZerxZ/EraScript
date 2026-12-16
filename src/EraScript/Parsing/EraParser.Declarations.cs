using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private delegate EraDecl DeclarationFactory(IReadOnlyList<EraAttribute> attributes, bool isExport);

    private sealed record FunctionSignature(
        EraToken Name,
        IReadOnlyList<EraTypeParam>? TypeParameters,
        IReadOnlyList<EraParam> Parameters,
        EraTypeRef? ReturnType)
    {
        public FunctionDecl Bind(IReadOnlyList<EraAttribute> attributes, bool isExport, BlockStmt body) =>
            new(attributes, isExport, Name.Text, Parameters, ReturnType, body, Name.Span.Merge(body.Span), TypeParameters);
    }

    private sealed record RecoveryHeader(
        IReadOnlyList<EraAttribute> Attributes, bool IsExport, FunctionSignature Signature,
        EraToken OpenBrace, int BodyStartOffset);

    private static Parser<EraToken, FunctionSignature> BuildFunctionSignature() =>
        Map((_, _, name, types, parameters, result) =>
                new FunctionSignature(name, types.GetValueOrDefault(), parameters, result.GetValueOrDefault()),
            Tok(EraTokenKind.Local).Optional(),
            Tok(EraTokenKind.Function),
            Tok(EraTokenKind.Identifier),
            TypeParameterList.Optional(),
            ParameterList,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional());

    private static Parser<EraToken, RecoveryHeader> BuildRecoveryHeader(Parser<EraToken, FunctionSignature> signature) =>
        Try(Map((attrs, exp, header, open, offset) => new RecoveryHeader(attrs, exp.HasValue, header, open, offset),
            AttributesParser,
            Tok(EraTokenKind.Export).Optional(),
            signature,
            Tok(EraTokenKind.LBrace),
            CurrentOffset));

    private static Parser<EraToken, IReadOnlyList<EraAttribute>> BuildAttributes()
    {
        // 装饰器风格特性（.ers 与 .erk 统一）：@Talk(priority: 250, once: true) / @TALK(PRIORITY: 250, ONCE: true) / @EVENT("...")
        var atAttribute = Map(
            (at, name, args) => new EraAttribute(name.Text, args.GetValueOrDefault([]), at.Span.Merge(name.Span)),
            Tok(EraTokenKind.At),
            IdentOrKeywordAsName,
            ArgumentList.Optional());

        return atAttribute.Many()
            .Select(xs => (IReadOnlyList<EraAttribute>)xs.ToArray());
    }

    private static Parser<EraToken, EraDecl> BuildImport()
    {
        // import { a, b } from "./mod.ers"
        return Map(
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
    }

    private static Parser<EraToken, EraDecl> BuildTopLevel(
        Parser<EraToken, FunctionSignature> signature, Parser<EraToken, EraStmt> variable)
    {
        var function = Map(
            (header, body) => (DeclarationFactory)((attrs, exported) => header.Bind(attrs, exported, body)),
            signature,
            FunctionBody);

        var attributedDecl = Try(Map(
            (attrs, exp, factory) => (attrs, declaration: factory(attrs, exp.HasValue)),
            AttributesParser,
            Tok(EraTokenKind.Export).Optional(),
            OneOf(function, BuildRecordDeclaration(), BuildClassDeclaration(), BuildInterfaceDeclaration(), BuildEnumDeclaration()))
            .Where(item => ValidTagTarget(item.attrs, item.declaration))
            .Select(item => item.declaration));

        var exportVarDecl = Try(Map(
            (exp, v) => (EraDecl)new TopLevelStmtDecl(v, exp.Span.Merge(v.Span), IsExport: true),
            Tok(EraTokenKind.Export),
            variable));

        return OneOf(
            BuildImport(),
            attributedDecl,
            exportVarDecl,
            StmtParser.Select(s => (EraDecl)new TopLevelStmtDecl(s, s.Span)));
    }
}
