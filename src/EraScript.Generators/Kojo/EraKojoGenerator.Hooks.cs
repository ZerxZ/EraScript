using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static EraScript.Generators.GeneratorSymbols;

namespace EraScript.Generators;

public sealed partial class EraKojoGenerator
{
    private static HookTargetModel? ExtractHookTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not TypeDeclarationSyntax typeDecl) return null;
        if (!IsSupportedTarget(typeSym, typeDecl)) return null;

        if (ctx.Attributes.FirstOrDefault() is not { } attr) return null;
        var (canonicalName, directiveName) = HookNames(typeSym, attr);
        var parameters = ReadHookParameters(typeSym);
        string resolvedDetail = NamedText(attr, "Detail") ?? ExtractXmlSummary(typeSym) ?? $"口上钩子特性 @{directiveName}";
        string resolvedSnippet = NamedText(attr, "SnippetWithoutAt") ?? BuildDefaultHookKojoSnippet(directiveName, parameters);
        string resolvedScriptSnippet = NamedText(attr, "ScriptDecoratorSnippet") ?? BuildDefaultHookScriptSnippet(canonicalName, parameters);
        string resolvedDoc = NamedText(attr, "Documentation") ?? $"【.erk】{resolvedDetail}（规范钩子名 `{canonicalName}`）。";

        bool hasParameterlessCtor = !typeSym.IsStatic &&
                                    !typeSym.IsAbstract &&
                                    (typeSym.InstanceConstructors.Length == 0 ||
                                     typeSym.InstanceConstructors.Any(c =>
                                         c.Parameters.Length == 0 &&
                                         c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal));

        return new HookTargetModel
        {
            Namespace = typeSym.ContainingNamespace.IsGlobalNamespace ? "" : typeSym.ContainingNamespace.ToDisplayString(),
            ClassName = typeSym.Name,
            Modifiers = ExtractTypeModifiers(typeSym, typeDecl),
            TypeKeyword = typeSym.IsRecord ? "record" : "class",
            IsStaticClass = typeSym.IsStatic,
            HasParameterlessCtor = hasParameterlessCtor,
            DirectiveName = directiveName,
            CanonicalName = canonicalName,
            Aliases = Aliases(attr).ToArray(),
            IsBuiltIn = NamedBool(attr, "BuiltIn", false),
            DefaultContextTypeName = NamedText(attr, "DefaultContextTypeName"),
            IncludeInKojoCompletions = NamedBool(attr, "IncludeInKojoCompletions", true),
            IncludeInScriptDecorators = NamedBool(attr, "IncludeInScriptDecorators", true),
            Detail = resolvedDetail,
            Documentation = resolvedDoc,
            SnippetWithoutAt = resolvedSnippet,
            ScriptDecoratorSnippet = resolvedScriptSnippet,
            Parameters = parameters.ToArray(),
        };
    }

    private static List<HookParamModel> ReadHookParameters(INamedTypeSymbol typeSym)
    {
        var parameters = new List<HookParamModel>();
        foreach (var prop in HookProperties(typeSym))
        {
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public) continue;
            if (HasAttribute(prop, EraIgnoreAttr)) continue;
            if (prop.Name == "EqualityContract") continue;

            var paramAttr = GetAttribute(prop, EraKojoHookParamAttr);
            string canonicalKey = NamedText(paramAttr, "CanonicalKey") ?? FieldName(prop);
            string directiveKey = FirstString(paramAttr) ?? canonicalKey.ToUpperInvariant();
            int posIndex = NamedInt(paramAttr, "PositionalIndex", -1);
            ClassifyHookPropertyType(prop.Type, out var propKind, out string eraTypeExpr);

            string finalDetail = NamedText(paramAttr, "Detail") ?? ExtractXmlSummary(prop) ?? $"口上特性参数 {directiveKey}";
            string finalDoc = NamedText(paramAttr, "Documentation") ?? $"【.erk 特性参数】{finalDetail}";
            string finalSnippet = NamedText(paramAttr, "Snippet") ?? BuildDefaultHookParamSnippet(directiveKey, propKind);

            parameters.Add(new HookParamModel
            {
                CsName = prop.Name,
                CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                DirectiveKey = directiveKey,
                CanonicalKey = canonicalKey,
                EraTypeExpr = eraTypeExpr,
                PropKind = propKind,
                PositionalIndex = posIndex,
                Optional = posIndex < 0 || prop.Type.NullableAnnotation == NullableAnnotation.Annotated,
                HasSetter = prop.SetMethod is not null && !prop.SetMethod.IsInitOnly && prop.SetMethod.DeclaredAccessibility == Accessibility.Public,
                Detail = finalDetail,
                Documentation = finalDoc,
                Snippet = finalSnippet,
            });
        }

        return parameters;
    }

    // 普通基类的其他属性不属于钩子参数，只继承显式标注的字段。派生类同名声明优先。
    private static IEnumerable<IPropertySymbol> HookProperties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? owner = type; owner != null; owner = owner.BaseType)
            foreach (var property in owner.GetMembers().OfType<IPropertySymbol>())
                if (seen.Add(property.Name) && (SymbolEqualityComparer.Default.Equals(type, owner) ||
                    HasAttribute(property, EraKojoHookParamAttr)))
                    yield return property;
    }

    private static void ClassifyHookPropertyType(ITypeSymbol type, out HookPropKind kind, out string eraTypeExpr)
    {
        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_String })
        {
            kind = HookPropKind.StringArray;
            eraTypeExpr = "new global::EraScript.Semantics.ArrayType(global::EraScript.Semantics.EraType.String)";
            return;
        }
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nt)
        {
            var inner = nt.TypeArguments[0];
            switch (inner.SpecialType)
            {
                case SpecialType.System_Int32:
                    kind = HookPropKind.NullableInt;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                    return;
                case SpecialType.System_Int64:
                    kind = HookPropKind.NullableLong;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                    return;
                case SpecialType.System_Double:
                case SpecialType.System_Single:
                    kind = HookPropKind.NullableDouble;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Float";
                    return;
                case SpecialType.System_Boolean:
                    kind = HookPropKind.NullableBool;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Bool";
                    return;
            }
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            kind = HookPropKind.Enum;
            eraTypeExpr = "global::EraScript.Semantics.EraType.String";
            return;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                kind = HookPropKind.String;
                eraTypeExpr = "global::EraScript.Semantics.EraType.String";
                return;
            case SpecialType.System_Int32:
                kind = HookPropKind.Int;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                return;
            case SpecialType.System_Int64:
                kind = HookPropKind.Long;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                return;
            case SpecialType.System_Double:
            case SpecialType.System_Single:
                kind = HookPropKind.Double;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Float";
                return;
            case SpecialType.System_Boolean:
                kind = HookPropKind.Bool;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Bool";
                return;
            case SpecialType.System_Object:
                kind = HookPropKind.ScalarObject;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Any";
                return;
            default:
                kind = HookPropKind.None;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Any";
                return;
        }
    }
}
