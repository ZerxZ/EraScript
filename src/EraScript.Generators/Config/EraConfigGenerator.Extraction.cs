using Microsoft.CodeAnalysis;
using static EraScript.Generators.GeneratorSymbols;

namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    private static ConfigTargetModel? ExtractTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol) return null;
        if (typeSymbol.IsAbstract || typeSymbol.IsStatic || typeSymbol.IsGenericType) return null;
        if (typeSymbol.ContainingType is not null || !GeneratorSymbols.IsPartial(typeSymbol)) return null;

        var cfgAttr = ctx.Attributes.FirstOrDefault();
        if (cfgAttr is null) return null;

        string kind = ConfigKind(typeSymbol, cfgAttr);
        string? registryName = NamedText(cfgAttr, "RegistryName");
        bool isBuiltIn = NamedBool(cfgAttr, "BuiltIn", false);
        bool keyOptional = NamedBool(cfgAttr, "KeyOptional", false);
        bool allowExtends = NamedBool(cfgAttr, "AllowExtends", true);
        string description = NamedText(cfgAttr, "Description") ?? ExtractXmlSummary(typeSymbol) ?? $"声明 {kind} 配置块。";
        string[] aliases = Aliases(cfgAttr).ToArray();

        string ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? ""
            : typeSymbol.ContainingNamespace.ToDisplayString();

        string accessibility = typeSymbol.DeclaredAccessibility == Accessibility.Internal ? "internal" : "public";
        string typeKeyword = typeSymbol.IsRecord ? "record" : "class";
        bool hasParameterlessCtor = typeSymbol.InstanceConstructors.Any(c =>
            c.Parameters.Length == 0 &&
            (c.DeclaredAccessibility == Accessibility.Public || c.DeclaredAccessibility == Accessibility.Internal));

        var model = new ConfigTargetModel
        {
            Namespace = ns,
            TypeName = typeSymbol.Name,
            FullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            SafeHintName = (string.IsNullOrEmpty(ns) ? typeSymbol.Name : ns + "_" + typeSymbol.Name).Replace('.', '_'),
            Accessibility = accessibility,
            TypeKeyword = typeKeyword,
            HasParameterlessCtor = hasParameterlessCtor,
            Kind = kind,
            RegistryName = registryName,
            IsBuiltIn = isBuiltIn,
            KeyOptional = keyOptional,
            AllowExtends = allowExtends,
            Description = description,
            Aliases = aliases,
        };

        ReadCompositeVerbs(typeSymbol, model);
        ReadFields(typeSymbol, model);
        return model;
    }

    private static void ReadCompositeVerbs(INamedTypeSymbol typeSymbol, ConfigTargetModel model)
    {
        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != EraConfigCompositeVerbAttr) continue;
            if (attr.ConstructorArguments.Length < 2) continue;
            if (attr.ConstructorArguments[0].Value is not string verbName || string.IsNullOrWhiteSpace(verbName)) continue;

            var targetArg = attr.ConstructorArguments[1];
            string[] targetFields = targetArg.Kind == TypedConstantKind.Array && !targetArg.IsNull
                ? targetArg.Values.Select(v => v.Value as string).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray()
                : Array.Empty<string>();
            if (targetFields.Length == 0) continue;

            string compDesc = NamedText(attr, "Description") ?? $"复合设置 ({string.Join(", ", targetFields)})。";
            string? customSnippet = NamedText(attr, "Snippet");
            string compSnippet = customSnippet ?? BuildCompositeSnippet(verbName, targetFields);

            model.CompositeVerbs.Add(new CompositeVerbModel
            {
                VerbName = verbName,
                TargetFields = targetFields,
                SymbolicArgs = NamedBool(attr, "SymbolicArgs", false),
                Description = compDesc,
                Snippet = compSnippet,
            });
        }
    }

    private static void ReadFields(INamedTypeSymbol typeSymbol, ConfigTargetModel model)
    {
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol prop) continue;
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public) continue;
            if (prop.GetMethod is null || HasAttribute(prop, EraIgnoreAttr)) continue;
            if (prop.Name == "EqualityContract" && typeSymbol.IsRecord) continue;

            bool hasSetter = prop.SetMethod is not null &&
                             (prop.SetMethod.DeclaredAccessibility == Accessibility.Public ||
                              prop.SetMethod.DeclaredAccessibility == Accessibility.Internal) &&
                             !prop.SetMethod.IsInitOnly;

            if (HasAttribute(prop, EraConfigKeyAttr))
            {
                if (hasSetter && prop.Type.SpecialType == SpecialType.System_String)
                {
                    model.KeyPropertyCsName = prop.Name;
                }

                continue;
            }

            string fieldKey = FieldName(prop);
            if (fieldKey == "extends" && hasSetter && prop.Type.SpecialType == SpecialType.System_String)
            {
                model.ExtendsPropertyCsName = prop.Name;
                continue;
            }

            model.Fields.Add(ReadField(prop, fieldKey, hasSetter));
        }
    }

    private static FieldModel ReadField(IPropertySymbol prop, string fieldKey, bool hasSetter)
    {
        var fieldAttr = GetAttribute(prop, EraConfigFieldAttr);
        var shape = ClassifyFieldType(prop.Type);
        var (hydration, eraTypeExpr, isCollectionArray, isMap, mapValEraTypeExpr, elemCsType, reader) = shape;

        bool isArray = isCollectionArray || NamedBool(fieldAttr, "IsArray", false);
        bool isSymbolic = NamedBool(fieldAttr, "Symbolic", false);
        bool recurseObj = NamedBool(fieldAttr, "RecurseSymbolicObject", false);
        bool allowRemove = NamedBool(fieldAttr, "AllowRemoveVerb", false);
        string fieldDesc = NamedText(fieldAttr, "Description")
                           ?? ExtractXmlSummary(prop)
                           ?? $"设置 {fieldKey}。";
        string[] fieldAliases = Aliases(fieldAttr).ToArray();
        var rules = ReadRules(prop, shape);
        string setSnippet = NamedText(fieldAttr, "Snippet")
                            ?? BuildDefaultSetSnippet(fieldKey, eraTypeExpr, isArray, isMap, isSymbolic, rules.Choices);

        var fieldModel = new FieldModel
        {
            CsName = prop.Name,
            FieldKey = fieldKey,
            CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ElemCsType = elemCsType,
            Reader = reader,
            Constraints = rules.Initializers,
            Localized = NamedBool(fieldAttr, "Localized"),
            EraTypeExpr = eraTypeExpr,
            Hydration = hydration,
            HasSetter = hasSetter,
            IsArray = isArray,
            IsMap = isMap,
            IsSymbolic = isSymbolic,
            RecurseSymbolicObject = recurseObj,
            AllowRemoveVerb = allowRemove,
            Description = fieldDesc,
            SetSnippet = setSnippet,
            Aliases = fieldAliases,
        };

        ReadMapVerbs(prop, fieldModel, mapValEraTypeExpr);
        return fieldModel;
    }

    private static void ReadMapVerbs(IPropertySymbol prop, FieldModel fieldModel, string mapValEraTypeExpr)
    {
        foreach (var mvAttr in prop.GetAttributes())
        {
            if (mvAttr.AttributeClass?.ToDisplayString() != EraConfigMapVerbAttr) continue;
            if (FirstString(mvAttr) is not { } mvName) continue;
            string keyParam = NamedText(mvAttr, "KeyParam") ?? "key";
            string valParam = NamedText(mvAttr, "ValueParam") ?? "value";
            bool optBool = NamedBool(mvAttr, "OptionalBoolDefault", false);
            bool symVal = NamedBool(mvAttr, "SymbolicValue", false);
            string mvDesc = NamedText(mvAttr, "Description") ?? $"设置单个 {fieldModel.FieldKey} 映射项。";
            string mvSnippet = NamedText(mvAttr, "Snippet")
                               ?? $"{mvName}(${{1:{keyParam}}}, ${{2:1}})";

            fieldModel.MapVerbs.Add(new MapVerbModel
            {
                VerbName = mvName,
                KeyParam = keyParam,
                ValueParam = valParam,
                ValueEraTypeExpr = mapValEraTypeExpr,
                OptionalBoolDefault = optBool,
                SymbolicValue = symVal,
                Description = mvDesc,
                Snippet = mvSnippet,
            });
        }
    }
}
