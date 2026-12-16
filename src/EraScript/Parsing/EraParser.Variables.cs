using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraToken> VariableKeyword =>
        OneOf(Tok(EraTokenKind.Let), Tok(EraTokenKind.Const), Tok(EraTokenKind.Local));

    private static Parser<EraToken, EraStmt> BuildVariableDeclaration()
    {
        var luaConstAttr = Try(Tok(EraTokenKind.Less).Then(Tok(EraTokenKind.Const)).Before(Tok(EraTokenKind.Greater)));

        var staticVarPrefix = Try(Tok(EraTokenKind.Static)
            .Before(Lookahead(OneOf(Tok(EraTokenKind.Let), Tok(EraTokenKind.Const)))));

        return Map(
            (stOpt, kw, id, constAttr, typeRef, initOpt, _) => (EraStmt)new VarDeclStmt(
                kw.Kind == EraTokenKind.Const || constAttr.HasValue,
                id.Text,
                typeRef.GetValueOrDefault(),
                initOpt.GetValueOrDefault(new NullLiteralExpr(id.Span)),
                (stOpt.HasValue ? stOpt.Value.Span : kw.Span).Merge(id.Span),
                IsLuaStyle: kw.Kind == EraTokenKind.Local,
                IsStatic: stOpt.HasValue),
            staticVarPrefix.Optional(),
            VariableKeyword,
            ExprIdent,
            luaConstAttr.Optional(),
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Assign).Then(ExprParser).Optional(),
            OptionalSemi);
    }

    private static Parser<EraToken, EraStmt> BuildDestructuring()
    {
        var destructureObjStmt = Try(Map(
            (kw, _, names, _, _, init, _) => (EraStmt)new DestructureObjectStmt(
                kw.Kind == EraTokenKind.Const,
                names.Select(t => t.Text).ToArray(),
                init,
                kw.Span.Merge(init.Span)),
            VariableKeyword,
            Tok(EraTokenKind.LBrace),
            IdentOrKeywordAsName.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBrace),
            Tok(EraTokenKind.Assign),
            ExprParser,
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
            VariableKeyword,
            Tok(EraTokenKind.LBracket),
            destructureArrItem.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBracket),
            Tok(EraTokenKind.Assign),
            ExprParser,
            OptionalSemi));

        return OneOf(destructureObjStmt, destructureArrStmt);
    }
}
