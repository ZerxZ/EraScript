using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// <c>.erc</c> Xmake 风格声明式配置块增量源生成器（单点真源）：
/// 扫描 <c>[EraConfig]</c> 标注的 <c>partial class</c> / <c>partial record</c>，零反射生成：
/// <list type="bullet">
///   <item><description><c>ConfigDescriptor</c>（去糖规则表：字段、符号化归一化、数组/字典集合动词、复合动词、单项映射动词与 LSP 元数据）；</description></item>
///   <item><description><c>RegisterToCatalog(HostTypeCatalog)</c>；</description></item>
///   <item><description><c>FromConfigDecl(ConfigDecl, IEnumerable&lt;ConfigEntry&gt;?)</c> 与 <c>ApplyConfigEntries(...)</c>。</description></item>
/// </list>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraConfigGenerator : IIncrementalGenerator
{
    private const string EraConfigAttr = "EraScript.Attributes.EraConfigAttribute";
    private const string EraConfigKeyAttr = "EraScript.Attributes.EraConfigKeyAttribute";
    private const string EraConfigFieldAttr = "EraScript.Attributes.EraConfigFieldAttribute";
    private const string EraConfigMapVerbAttr = "EraScript.Attributes.EraConfigMapVerbAttribute";
    private const string EraConfigCompositeVerbAttr = "EraScript.Attributes.EraConfigCompositeVerbAttribute";
    private const string EraNameAttr = "EraScript.Attributes.EraNameAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var targets = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraConfigAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(targets, static (spc, model) => EmitConfigTarget(spc, model!));
    }

    private enum FieldHydrationKind
    {
        None,
        String,
        Int,
        NullableInt,
        Long,
        NullableLong,
        Ulong,
        NullableUlong,
        Double,
        NullableDouble,
        Bool,
        NullableBool,
        ScalarObject,
        Enum,
        StringCollection,
        StringArray,
        StringConstructibleCollection,
        StringMap,
        IntMap,
        DoubleMap,
        ObjectMap,
    }

    private sealed class MapVerbModel : IEquatable<MapVerbModel>
    {
        public string VerbName = "";
        public string KeyParam = "key";
        public string ValueParam = "value";
        public string ValueEraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public bool OptionalBoolDefault;
        public bool SymbolicValue;
        public string Description = "";
        public string Snippet = "";

        public bool Equals(MapVerbModel? other)
        {
            if (other is null) return false;
            return VerbName == other.VerbName &&
                   KeyParam == other.KeyParam &&
                   ValueParam == other.ValueParam &&
                   ValueEraTypeExpr == other.ValueEraTypeExpr &&
                   OptionalBoolDefault == other.OptionalBoolDefault &&
                   SymbolicValue == other.SymbolicValue &&
                   Description == other.Description &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as MapVerbModel);
        public override int GetHashCode() => VerbName.GetHashCode();
    }

    private sealed class CompositeVerbModel : IEquatable<CompositeVerbModel>
    {
        public string VerbName = "";
        public string[] TargetFields = Array.Empty<string>();
        public bool SymbolicArgs;
        public string Description = "";
        public string Snippet = "";

        public bool Equals(CompositeVerbModel? other)
        {
            if (other is null) return false;
            return VerbName == other.VerbName &&
                   SymbolicArgs == other.SymbolicArgs &&
                   Description == other.Description &&
                   Snippet == other.Snippet &&
                   TargetFields.SequenceEqual(other.TargetFields);
        }

        public override bool Equals(object? obj) => Equals(obj as CompositeVerbModel);
        public override int GetHashCode() => VerbName.GetHashCode();
    }

    private sealed class FieldModel : IEquatable<FieldModel>
    {
        public string CsName = "";
        public string FieldKey = "";
        public string CsType = "";
        public string ElemCsType = "";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public FieldHydrationKind Hydration = FieldHydrationKind.None;
        public bool HasSetter;
        public bool IsArray;
        public bool IsMap;
        public bool IsSymbolic;
        public bool RecurseSymbolicObject;
        public bool AllowRemoveVerb;
        public string Description = "";
        public string SetSnippet = "";
        public string[] Aliases = Array.Empty<string>();
        public List<MapVerbModel> MapVerbs = new List<MapVerbModel>();

        public bool Equals(FieldModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   FieldKey == other.FieldKey &&
                   CsType == other.CsType &&
                   ElemCsType == other.ElemCsType &&
                   EraTypeExpr == other.EraTypeExpr &&
                   Hydration == other.Hydration &&
                   HasSetter == other.HasSetter &&
                   IsArray == other.IsArray &&
                   IsMap == other.IsMap &&
                   IsSymbolic == other.IsSymbolic &&
                   RecurseSymbolicObject == other.RecurseSymbolicObject &&
                   AllowRemoveVerb == other.AllowRemoveVerb &&
                   Description == other.Description &&
                   SetSnippet == other.SetSnippet &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   MapVerbs.SequenceEqual(other.MapVerbs);
        }

        public override bool Equals(object? obj) => Equals(obj as FieldModel);
        public override int GetHashCode() => FieldKey.GetHashCode();
    }

    private sealed class ConfigTargetModel : IEquatable<ConfigTargetModel>
    {
        public string Namespace = "";
        public string TypeName = "";
        public string FullTypeName = "";
        public string SafeHintName = "";
        public string Accessibility = "public";
        public string TypeKeyword = "class";
        public bool HasParameterlessCtor;
        public string Kind = "";
        public string? RegistryName;
        public bool IsBuiltIn;
        public bool KeyOptional;
        public bool AllowExtends = true;
        public string Description = "";
        public string[] Aliases = Array.Empty<string>();
        public string? KeyPropertyCsName;
        public string? ExtendsPropertyCsName;
        public List<FieldModel> Fields = new List<FieldModel>();
        public List<CompositeVerbModel> CompositeVerbs = new List<CompositeVerbModel>();

        public bool Equals(ConfigTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   TypeName == other.TypeName &&
                   FullTypeName == other.FullTypeName &&
                   Accessibility == other.Accessibility &&
                   TypeKeyword == other.TypeKeyword &&
                   HasParameterlessCtor == other.HasParameterlessCtor &&
                   Kind == other.Kind &&
                   RegistryName == other.RegistryName &&
                   IsBuiltIn == other.IsBuiltIn &&
                   KeyOptional == other.KeyOptional &&
                   AllowExtends == other.AllowExtends &&
                   Description == other.Description &&
                   KeyPropertyCsName == other.KeyPropertyCsName &&
                   ExtendsPropertyCsName == other.ExtendsPropertyCsName &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   Fields.SequenceEqual(other.Fields) &&
                   CompositeVerbs.SequenceEqual(other.CompositeVerbs);
        }

        public override bool Equals(object? obj) => Equals(obj as ConfigTargetModel);
        public override int GetHashCode() => FullTypeName.GetHashCode();
    }

    private static ConfigTargetModel? ExtractTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol) return null;
        if (typeSymbol.IsAbstract || typeSymbol.IsStatic || typeSymbol.IsGenericType) return null;
        if (typeSymbol.ContainingType is not null) return null;

        var cfgAttr = ctx.Attributes.FirstOrDefault();
        if (cfgAttr is null) return null;

        string? explicitKind = cfgAttr.ConstructorArguments.Length > 0 && cfgAttr.ConstructorArguments[0].Value is string ks && !string.IsNullOrWhiteSpace(ks)
            ? ks
            : null;

        string kind = explicitKind ?? DeriveConfigKind(typeSymbol.Name);
        string? registryName = GetNamedString(cfgAttr, "RegistryName");
        bool isBuiltIn = GetNamedBool(cfgAttr, "BuiltIn", false);
        bool keyOptional = GetNamedBool(cfgAttr, "KeyOptional", false);
        bool allowExtends = GetNamedBool(cfgAttr, "AllowExtends", true);
        string description = GetNamedString(cfgAttr, "Description") ?? ExtractXmlSummary(typeSymbol) ?? $"声明 {kind} 配置块。";
        string[] aliases = GetNamedStringArray(cfgAttr, "Aliases");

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

        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != EraConfigCompositeVerbAttr) continue;
            if (attr.ConstructorArguments.Length < 2) continue;
            if (attr.ConstructorArguments[0].Value is not string verbName || string.IsNullOrWhiteSpace(verbName)) continue;

            var targetArg = attr.ConstructorArguments[1];
            string[] targetFields = targetArg.Kind == TypedConstantKind.Array
                ? targetArg.Values.Select(v => v.Value as string).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray()
                : Array.Empty<string>();
            if (targetFields.Length == 0) continue;

            string compDesc = GetNamedString(attr, "Description") ?? $"复合设置 ({string.Join(", ", targetFields)})。";
            string? customSnippet = GetNamedString(attr, "Snippet");
            string compSnippet = customSnippet ?? BuildCompositeSnippet(verbName, targetFields);

            model.CompositeVerbs.Add(new CompositeVerbModel
            {
                VerbName = verbName,
                TargetFields = targetFields,
                SymbolicArgs = GetNamedBool(attr, "SymbolicArgs", false),
                Description = compDesc,
                Snippet = compSnippet,
            });
        }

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

            string fieldKey = GetAttrCtorString(prop, EraNameAttr) ?? ToSnakeCase(prop.Name);
            if (fieldKey == "extends" && hasSetter && prop.Type.SpecialType == SpecialType.System_String)
            {
                model.ExtendsPropertyCsName = prop.Name;
                continue;
            }

            var fieldAttr = GetAttribute(prop, EraConfigFieldAttr);
            var (hydration, eraTypeExpr, isCollectionArray, isMap, mapValEraTypeExpr, elemCsType) = ClassifyFieldType(prop.Type);

            bool isArray = isCollectionArray || (fieldAttr is not null && GetNamedBool(fieldAttr, "IsArray", false));
            bool isSymbolic = fieldAttr is not null && GetNamedBool(fieldAttr, "Symbolic", false);
            bool recurseObj = fieldAttr is not null && GetNamedBool(fieldAttr, "RecurseSymbolicObject", false);
            bool allowRemove = fieldAttr is not null && GetNamedBool(fieldAttr, "AllowRemoveVerb", false);
            string fieldDesc = (fieldAttr is not null ? GetNamedString(fieldAttr, "Description") : null)
                               ?? ExtractXmlSummary(prop)
                               ?? $"设置 {fieldKey}。";
            string[] fieldAliases = fieldAttr is not null ? GetNamedStringArray(fieldAttr, "Aliases") : Array.Empty<string>();
            string setSnippet = (fieldAttr is not null ? GetNamedString(fieldAttr, "Snippet") : null)
                                ?? BuildDefaultSetSnippet(fieldKey, hydration, isArray, isMap, isSymbolic);

            var fieldModel = new FieldModel
            {
                CsName = prop.Name,
                FieldKey = fieldKey,
                CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ElemCsType = elemCsType,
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

            foreach (var mvAttr in prop.GetAttributes())
            {
                if (mvAttr.AttributeClass?.ToDisplayString() != EraConfigMapVerbAttr) continue;
                if (mvAttr.ConstructorArguments.Length == 0 ||
                    mvAttr.ConstructorArguments[0].Value is not string mvName ||
                    string.IsNullOrWhiteSpace(mvName))
                {
                    continue;
                }

                string keyParam = GetNamedString(mvAttr, "KeyParam") ?? "key";
                string valParam = GetNamedString(mvAttr, "ValueParam") ?? "value";
                bool optBool = GetNamedBool(mvAttr, "OptionalBoolDefault", false);
                bool symVal = GetNamedBool(mvAttr, "SymbolicValue", false);
                string mvDesc = GetNamedString(mvAttr, "Description") ?? $"设置单个 {fieldKey} 映射项。";
                string mvSnippet = GetNamedString(mvAttr, "Snippet")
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

            model.Fields.Add(fieldModel);
        }

        return model;
    }

    private static (FieldHydrationKind Hydration, string EraTypeExpr, bool IsArray, bool IsMap, string MapValEraTypeExpr, string ElemCsType) ClassifyFieldType(ITypeSymbol type)
    {
        const string EraInt = "global::EraScript.Semantics.EraType.Int";
        const string EraFloat = "global::EraScript.Semantics.EraType.Float";
        const string EraBool = "global::EraScript.Semantics.EraType.Bool";
        const string EraString = "global::EraScript.Semantics.EraType.String";
        const string EraAny = "global::EraScript.Semantics.EraType.Any";

        if (type is INamedTypeSymbol nullable &&
            nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nullable.TypeArguments.Length == 1)
        {
            var inner = nullable.TypeArguments[0];
            return inner.SpecialType switch
            {
                SpecialType.System_Int32 => (FieldHydrationKind.NullableInt, EraInt, false, false, EraAny, ""),
                SpecialType.System_Int64 => (FieldHydrationKind.NullableLong, EraInt, false, false, EraAny, ""),
                SpecialType.System_UInt64 => (FieldHydrationKind.NullableUlong, EraInt, false, false, EraAny, ""),
                SpecialType.System_Double or SpecialType.System_Single => (FieldHydrationKind.NullableDouble, EraFloat, false, false, EraAny, ""),
                SpecialType.System_Boolean => (FieldHydrationKind.NullableBool, EraBool, false, false, EraAny, ""),
                _ when inner.TypeKind == TypeKind.Enum => (FieldHydrationKind.None, EraString, false, false, EraAny, ""),
                _ => (FieldHydrationKind.None, EraAny, false, false, EraAny, ""),
            };
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return (FieldHydrationKind.String, EraString, false, false, EraAny, "");
            case SpecialType.System_Int32:
                return (FieldHydrationKind.Int, EraInt, false, false, EraAny, "");
            case SpecialType.System_Int64:
                return (FieldHydrationKind.Long, EraInt, false, false, EraAny, "");
            case SpecialType.System_UInt64:
                return (FieldHydrationKind.Ulong, EraInt, false, false, EraAny, "");
            case SpecialType.System_Double:
            case SpecialType.System_Single:
                return (FieldHydrationKind.Double, EraFloat, false, false, EraAny, "");
            case SpecialType.System_Boolean:
                return (FieldHydrationKind.Bool, EraBool, false, false, EraAny, "");
            case SpecialType.System_Object:
                return (FieldHydrationKind.ScalarObject, EraAny, false, false, EraAny, "");
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return (FieldHydrationKind.Enum, EraString, false, false, EraAny, "");
        }

        if (type is IArrayTypeSymbol arrSym && arrSym.ElementType.SpecialType == SpecialType.System_String)
        {
            return (FieldHydrationKind.StringArray, EraString, true, false, EraAny, "");
        }

        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            string defName = named.ConstructedFrom.ToDisplayString();
            bool isListLike = defName == "System.Collections.Generic.List<T>" ||
                              defName == "System.Collections.Generic.HashSet<T>" ||
                              defName == "System.Collections.Generic.ICollection<T>" ||
                              defName == "System.Collections.Generic.IList<T>";

            if (named.TypeArguments.Length == 1 && isListLike)
            {
                var elemArg = named.TypeArguments[0];
                if (elemArg.SpecialType == SpecialType.System_String)
                {
                    return (FieldHydrationKind.StringCollection, EraString, true, false, EraAny, "");
                }

                if (elemArg is INamedTypeSymbol elemNamed &&
                    elemNamed.InstanceConstructors.Any(c =>
                        c.DeclaredAccessibility == Accessibility.Public &&
                        c.Parameters.Length >= 1 &&
                        c.Parameters[0].Type.SpecialType == SpecialType.System_String &&
                        c.Parameters.Skip(1).All(p => p.IsOptional)))
                {
                    string elemFull = elemNamed.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    return (FieldHydrationKind.StringConstructibleCollection, EraString, true, false, EraAny, elemFull);
                }
            }

            if (named.TypeArguments.Length == 2 &&
                named.TypeArguments[0].SpecialType == SpecialType.System_String &&
                (defName == "System.Collections.Generic.Dictionary<TKey, TValue>" ||
                 defName == "System.Collections.Generic.IDictionary<TKey, TValue>"))
            {
                var valArg = named.TypeArguments[1];
                return valArg.SpecialType switch
                {
                    SpecialType.System_String => (FieldHydrationKind.StringMap, EraAny, false, true, EraString, ""),
                    SpecialType.System_Int32 => (FieldHydrationKind.IntMap, EraAny, false, true, EraInt, ""),
                    SpecialType.System_Double => (FieldHydrationKind.DoubleMap, EraAny, false, true, EraFloat, ""),
                    SpecialType.System_Object => (FieldHydrationKind.ObjectMap, EraAny, false, true, EraAny, ""),
                    _ => (FieldHydrationKind.None, EraAny, false, true, EraAny, ""),
                };
            }
        }

        return (FieldHydrationKind.None, EraAny, false, false, EraAny, "");
    }

    private static void EmitConfigTarget(SourceProductionContext spc, ConfigTargetModel model)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" partial ").Append(model.TypeKeyword).Append(' ').AppendLine(model.TypeName);
        sb.AppendLine("{");
        sb.AppendLine("    public static global::EraScript.Config.EraConfigKindDescriptor ConfigDescriptor { get; } = CreateConfigDescriptor();");
        sb.AppendLine();
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");
        sb.AppendLine("        catalog.RegisterConfigDescriptor(ConfigDescriptor);");
        sb.AppendLine("    }");
        sb.AppendLine();

        if (model.HasParameterlessCtor)
        {
            sb.Append("    public static ").Append(model.FullTypeName).AppendLine(" FromConfigDecl(");
            sb.AppendLine("        global::EraScript.Ast.ConfigDecl cfg,");
            sb.AppendLine("        global::System.Collections.Generic.IEnumerable<global::EraScript.Ast.ConfigEntry>? inheritedDefaults = null)");
            sb.AppendLine("    {");
            sb.Append("        var instance = new ").Append(model.FullTypeName).AppendLine("();");
            if (!string.IsNullOrEmpty(model.KeyPropertyCsName))
            {
                sb.AppendLine("        if (!string.IsNullOrEmpty(cfg.Key))");
                sb.AppendLine("        {");
                sb.Append("            instance.").Append(model.KeyPropertyCsName).AppendLine(" = cfg.Key!;");
                sb.AppendLine("        }");
            }

            sb.AppendLine("        if (inheritedDefaults is not null)");
            sb.AppendLine("        {");
            sb.AppendLine("            instance.ApplyConfigEntries(inheritedDefaults, cfg.Kind);");
            sb.AppendLine("        }");
            sb.AppendLine("        instance.ApplyConfigEntries(cfg.Entries);");
            sb.AppendLine("        return instance;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        EmitApplyConfigEntries(sb, model);
        sb.AppendLine();
        EmitCreateConfigDescriptor(sb, model);

        sb.AppendLine("}");
        spc.AddSource($"{model.SafeHintName}.EraConfig.g.cs", sb.ToString());
    }

    private static void EmitApplyConfigEntries(StringBuilder sb, ConfigTargetModel model)
    {
        sb.AppendLine("    public void ApplyConfigEntries(");
        sb.AppendLine("        global::System.Collections.Generic.IEnumerable<global::EraScript.Ast.ConfigEntry> entries,");
        sb.AppendLine("        string? filterTargetKind = null)");
        sb.AppendLine("    {");
        sb.AppendLine("        foreach (var entry in entries)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (filterTargetKind is not null &&");
        sb.AppendLine("                entry.TargetKind is not null &&");
        sb.AppendLine("                !string.Equals(entry.TargetKind, filterTargetKind, global::System.StringComparison.OrdinalIgnoreCase))");
        sb.AppendLine("            {");
        sb.AppendLine("                continue;");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine("            switch (entry.Key)");
        sb.AppendLine("            {");

        if (!string.IsNullOrEmpty(model.ExtendsPropertyCsName))
        {
            sb.AppendLine("                case \"extends\":");
            sb.AppendLine("                    if (global::EraScript.Config.EraConfigAstReader.TryReadString(entry.Value, out string __extVal))");
            sb.Append("                        this.").Append(model.ExtendsPropertyCsName).AppendLine(" = __extVal;");
            sb.AppendLine("                    break;");
        }

        foreach (var f in model.Fields)
        {
            if (f.Hydration == FieldHydrationKind.None) continue;

            var allKeys = new List<string> { f.FieldKey };
            foreach (string alias in f.Aliases)
            {
                if (!allKeys.Contains(alias)) allKeys.Add(alias);
            }

            if (f.Hydration is FieldHydrationKind.StringCollection or FieldHydrationKind.StringArray or
                FieldHydrationKind.StringConstructibleCollection or
                FieldHydrationKind.StringMap or FieldHydrationKind.IntMap or FieldHydrationKind.DoubleMap or FieldHydrationKind.ObjectMap)
            {
                if (f.Hydration == FieldHydrationKind.StringArray && !f.HasSetter) continue;

                EmitCollectionCases(sb, f, allKeys, "Set", prefix: "");
                EmitCollectionCases(sb, f, allKeys, "Add", prefix: "add_");
                EmitCollectionCases(sb, f, allKeys, "Remove", prefix: "remove_");
                continue;
            }

            if (!f.HasSetter) continue;

            foreach (string keyName in allKeys)
            {
                sb.Append("                case ").Append(Quote(keyName)).AppendLine(":");
            }

            string varName = "__v_" + f.FieldKey;
            switch (f.Hydration)
            {
                case FieldHydrationKind.String:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadString(entry.Value, out string ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Int:
                case FieldHydrationKind.NullableInt:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadInt(entry.Value, out int ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Long:
                case FieldHydrationKind.NullableLong:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadLong(entry.Value, out long ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Ulong:
                case FieldHydrationKind.NullableUlong:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadUlong(entry.Value, out ulong ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Double:
                case FieldHydrationKind.NullableDouble:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadDouble(entry.Value, out double ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Bool:
                case FieldHydrationKind.NullableBool:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadBool(entry.Value, out bool ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.ScalarObject:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadScalarObject(entry.Value, out object? ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
                case FieldHydrationKind.Enum:
                    sb.Append("                    if (global::EraScript.Config.EraConfigAstReader.TryReadEnum<").Append(f.CsType).Append(">(entry.Value, out var ").Append(varName).AppendLine("))");
                    sb.Append("                        this.").Append(f.CsName).Append(" = ").Append(varName).AppendLine(";");
                    break;
            }

            sb.AppendLine("                    break;");
        }

        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
    }

    private static void EmitCollectionCases(StringBuilder sb, FieldModel f, List<string> allKeys, string opName, string prefix)
    {
        foreach (string keyName in allKeys)
        {
            sb.Append("                case ").Append(Quote(prefix + keyName)).AppendLine(":");
        }

        string opExpr = $"global::EraScript.Config.CollectionOp.{opName}";
        switch (f.Hydration)
        {
            case FieldHydrationKind.StringCollection:
                sb.Append("                    global::EraScript.Config.EraConfigAstReader.ApplyStringCollection(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
            case FieldHydrationKind.StringArray:
                sb.Append("                    this.").Append(f.CsName).Append(" = global::EraScript.Config.EraConfigAstReader.ApplyStringArray(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
            case FieldHydrationKind.StringConstructibleCollection:
                if (opName == "Set")
                {
                    sb.Append("                    this.").Append(f.CsName).AppendLine(".Clear();");
                }

                if (opName != "Remove")
                {
                    sb.AppendLine("                    foreach (string __item in global::EraScript.Config.EraConfigAstReader.ReadStringList(entry.Value))");
                    sb.Append("                        this.").Append(f.CsName).Append(".Add(new ").Append(f.ElemCsType).AppendLine("(__item));");
                }
                break;
            case FieldHydrationKind.StringMap:
                sb.Append("                    global::EraScript.Config.EraConfigAstReader.ApplyStringMap(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
            case FieldHydrationKind.IntMap:
                sb.Append("                    global::EraScript.Config.EraConfigAstReader.ApplyIntMap(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
            case FieldHydrationKind.DoubleMap:
                sb.Append("                    global::EraScript.Config.EraConfigAstReader.ApplyDoubleMap(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
            case FieldHydrationKind.ObjectMap:
                sb.Append("                    global::EraScript.Config.EraConfigAstReader.ApplyObjectMap(this.").Append(f.CsName).Append(", ").Append(opExpr).AppendLine(", entry.Value);");
                break;
        }

        sb.AppendLine("                    break;");
    }

    private static void EmitCreateConfigDescriptor(StringBuilder sb, ConfigTargetModel model)
    {
        sb.AppendLine("    private static global::EraScript.Config.EraConfigKindDescriptor CreateConfigDescriptor()");
        sb.AppendLine("    {");
        sb.AppendLine("        var fields = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigFieldDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var compositeVerbs = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigCompositeVerbDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var mapVerbs = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigMapVerbDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var verbs = new global::System.Collections.Generic.List<global::EraScript.Config.EraConfigVerbDescriptor>();");
        sb.AppendLine();

        var fieldTypeLookup = new Dictionary<string, string>(StringComparer.Ordinal);

        if (model.AllowExtends)
        {
            sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
            sb.AppendLine("            \"extends\",");
            sb.AppendLine("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (\"base_key\", global::EraScript.Semantics.EraType.String, false) }, global::EraScript.Semantics.EraType.Void),");
            sb.AppendLine("            \"继承同类型基类实体配置\",");
            sb.AppendLine("            \"【.erc】继承同类型基类实体的全部字段与集合（如 `extends(\\\"base_key\\\")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。\",");
            sb.AppendLine("            \"extends(\\\"${1:base_key}\\\")\"));");
        }

        foreach (var f in model.Fields)
        {
            fieldTypeLookup[f.FieldKey] = f.EraTypeExpr;
            string docTag = $"【.erc {model.Kind}】{f.Description}";

            sb.Append("        fields[").Append(Quote(f.FieldKey)).Append("] = new global::EraScript.Config.EraConfigFieldDescriptor(")
                .Append(Quote(f.FieldKey)).Append(", ")
                .Append(f.EraTypeExpr).Append(", ")
                .Append(BoolLit(f.IsArray)).Append(", ")
                .Append(BoolLit(f.IsMap)).Append(", ")
                .Append(BoolLit(f.IsSymbolic)).Append(", ")
                .Append(BoolLit(f.RecurseSymbolicObject)).Append(", ")
                .Append(BoolLit(f.AllowRemoveVerb)).Append(", ")
                .Append(Quote(f.Description)).AppendLine(");");

            // set_<field>
            string setName = "set_" + f.FieldKey;
            sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
            sb.Append("            ").Append(Quote(setName)).AppendLine(",");
            sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (").Append(Quote(f.FieldKey)).Append(", ").Append(f.EraTypeExpr).AppendLine(", false) }, global::EraScript.Semantics.EraType.Void),");
            sb.Append("            ").Append(Quote(f.Description)).AppendLine(",");
            sb.Append("            ").Append(Quote(docTag)).AppendLine(",");
            sb.Append("            ").Append(Quote(f.SetSnippet)).AppendLine("));");

            if (f.IsArray)
            {
                string addName = "add_" + f.FieldKey;
                string addDetail = $"追加 {f.FieldKey} 列表项";
                string addSnippet = f.IsSymbolic ? $"{addName}(${{1:item}})" : $"{addName}(\"${{1:item}}\")";
                sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                sb.Append("            ").Append(Quote(addName)).AppendLine(",");
                sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (").Append(Quote(f.FieldKey)).AppendLine(", global::EraScript.Semantics.EraType.String, false) }, global::EraScript.Semantics.EraType.Void),");
                sb.Append("            ").Append(Quote(addDetail)).AppendLine(",");
                sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{addDetail}。")).AppendLine(",");
                sb.Append("            ").Append(Quote(addSnippet)).AppendLine("));");

                if (f.AllowRemoveVerb)
                {
                    string remName = "remove_" + f.FieldKey;
                    string remDetail = $"移除继承的 {f.FieldKey} 列表项";
                    string remSnippet = f.IsSymbolic ? $"{remName}(${{1:item}})" : $"{remName}(\"${{1:item}}\")";
                    sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                    sb.Append("            ").Append(Quote(remName)).AppendLine(",");
                    sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (").Append(Quote(f.FieldKey)).AppendLine(", global::EraScript.Semantics.EraType.String, false) }, global::EraScript.Semantics.EraType.Void),");
                    sb.Append("            ").Append(Quote(remDetail)).AppendLine(",");
                    sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{remDetail}。")).AppendLine(",");
                    sb.Append("            ").Append(Quote(remSnippet)).AppendLine("));");
                }
            }

            foreach (var mv in f.MapVerbs)
            {
                string targetCollection = "add_" + f.FieldKey;
                sb.Append("        mapVerbs[").Append(Quote(mv.VerbName)).Append("] = new global::EraScript.Config.EraConfigMapVerbDescriptor(")
                    .Append(Quote(mv.VerbName)).Append(", ")
                    .Append(Quote(targetCollection)).Append(", ")
                    .Append(Quote(mv.KeyParam)).Append(", ")
                    .Append(Quote(mv.ValueParam)).Append(", ")
                    .Append(mv.ValueEraTypeExpr).Append(", ")
                    .Append(BoolLit(mv.OptionalBoolDefault)).Append(", ")
                    .Append(BoolLit(mv.SymbolicValue)).Append(", ")
                    .Append(Quote(mv.Description)).AppendLine(");");

                sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                sb.Append("            ").Append(Quote(mv.VerbName)).AppendLine(",");
                sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (")
                    .Append(Quote(mv.KeyParam)).Append(", global::EraScript.Semantics.EraType.String, false), (")
                    .Append(Quote(mv.ValueParam)).Append(", ").Append(mv.ValueEraTypeExpr).Append(", ").Append(BoolLit(mv.OptionalBoolDefault))
                    .AppendLine(") }, global::EraScript.Semantics.EraType.Void),");
                sb.Append("            ").Append(Quote(mv.Description)).AppendLine(",");
                sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{mv.Description}")).AppendLine(",");
                sb.Append("            ").Append(Quote(mv.Snippet)).AppendLine("));");
            }
        }

        foreach (var cv in model.CompositeVerbs)
        {
            string targetsArrayExpr = "new string[] { " + string.Join(", ", cv.TargetFields.Select(Quote)) + " }";
            sb.Append("        compositeVerbs[").Append(Quote(cv.VerbName)).Append("] = new global::EraScript.Config.EraConfigCompositeVerbDescriptor(")
                .Append(Quote(cv.VerbName)).Append(", ")
                .Append(targetsArrayExpr).Append(", ")
                .Append(BoolLit(cv.SymbolicArgs)).Append(", ")
                .Append(Quote(cv.Description)).AppendLine(");");

            string paramTuples = string.Join(", ", cv.TargetFields.Select(tf =>
            {
                string tExpr = fieldTypeLookup.TryGetValue(tf, out var ft) ? ft : "global::EraScript.Semantics.EraType.Any";
                return $"({Quote(tf)}, {tExpr}, false)";
            }));

            sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
            sb.Append("            ").Append(Quote(cv.VerbName)).AppendLine(",");
            sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { ").Append(paramTuples).AppendLine(" }, global::EraScript.Semantics.EraType.Void),");
            sb.Append("            ").Append(Quote(cv.Description)).AppendLine(",");
            sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{cv.Description}")).AppendLine(",");
            sb.Append("            ").Append(Quote(cv.Snippet)).AppendLine("));");
        }

        string endVerb = model.Kind + "_end";
        sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
        sb.Append("            ").Append(Quote(endVerb)).AppendLine(",");
        sb.AppendLine("            new global::EraScript.Semantics.FunctionType(global::System.Array.Empty<(string, global::EraScript.Semantics.EraType, bool)>(), global::EraScript.Semantics.EraType.Void),");
        sb.Append("            ").Append(Quote($"显式结束当前 {model.Kind} 作用域")).AppendLine(",");
        sb.Append("            ").Append(Quote($"【.erc】显式闭合当前 `{model.Kind}(...)` 作用域块。")).AppendLine(",");
        sb.Append("            ").Append(Quote(endVerb + "()")).AppendLine("));");

        string aliasesExpr = model.Aliases.Length == 0
            ? "global::System.Array.Empty<string>()"
            : "new string[] { " + string.Join(", ", model.Aliases.Select(Quote)) + " }";
        string regExpr = model.RegistryName is null ? "null" : Quote(model.RegistryName);
        string topSnippet = BuildTopLevelBlockSnippet(model);

        sb.AppendLine("        return new global::EraScript.Config.EraConfigKindDescriptor(");
        sb.Append("            ").Append(Quote(model.Kind)).AppendLine(",");
        sb.Append("            ").Append(aliasesExpr).AppendLine(",");
        sb.Append("            ").Append(regExpr).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.IsBuiltIn)).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.KeyOptional)).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.AllowExtends)).AppendLine(",");
        sb.Append("            ").Append(Quote(model.Description)).AppendLine(",");
        sb.Append("            ").Append(Quote(topSnippet)).AppendLine(",");
        sb.AppendLine("            fields,");
        sb.AppendLine("            compositeVerbs,");
        sb.AppendLine("            mapVerbs,");
        sb.AppendLine("            verbs);");
        sb.AppendLine("    }");
    }

    private static string BuildTopLevelBlockSnippet(ConfigTargetModel model)
    {
        bool hasName = model.Fields.Any(f => f.FieldKey == "name");
        if (hasName)
        {
            return $"{model.Kind}(\"${{1:{model.Kind}_key}}\")\n    set_name(\"${{2:名称}}\")\n    $0";
        }

        return $"{model.Kind}(\"${{1:{model.Kind}_key}}\")\n    $0";
    }

    private static string BuildDefaultSetSnippet(string fieldKey, FieldHydrationKind hydration, bool isArray, bool isMap, bool isSymbolic)
    {
        string verb = "set_" + fieldKey;
        if (isMap && !isArray)
        {
            return $"{verb}({{ ${{1:key}}: ${{2:value}} }})";
        }

        if (isArray)
        {
            return isSymbolic ? $"{verb}(${{1:item}})" : $"{verb}(\"${{1:item}}\")";
        }

        return hydration switch
        {
            FieldHydrationKind.Bool or FieldHydrationKind.NullableBool => $"{verb}(${{1:false}})",
            FieldHydrationKind.Int or FieldHydrationKind.NullableInt or
            FieldHydrationKind.Long or FieldHydrationKind.NullableLong or
            FieldHydrationKind.Ulong or FieldHydrationKind.NullableUlong => $"{verb}(${{1:0}})",
            FieldHydrationKind.Double or FieldHydrationKind.NullableDouble => $"{verb}(${{1:0.0}})",
            FieldHydrationKind.String or FieldHydrationKind.Enum =>
                isSymbolic ? $"{verb}(${{1:{fieldKey}}})" : $"{verb}(\"${{1:{fieldKey}}}\")",
            _ => $"{verb}(${{1:value}})",
        };
    }

    private static string BuildCompositeSnippet(string verbName, string[] targetFields)
    {
        var parts = new string[targetFields.Length];
        for (int i = 0; i < targetFields.Length; i++)
        {
            parts[i] = $"${{{i + 1}:{targetFields[i]}}}";
        }

        return $"{verbName}({string.Join(", ", parts)})";
    }

    private static string DeriveConfigKind(string typeName)
    {
        string name = typeName;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
        {
            name = name.Substring(3);
        }

        string[] suffixes = { "ConfigSchema", "Config", "Schema", "Manifest" };
        foreach (string suffix in suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
            {
                name = name.Substring(0, name.Length - suffix.Length);
                break;
            }
        }

        return ToSnakeCase(name);
    }

    private static string ToSnakeCase(string pascal)
    {
        if (string.IsNullOrEmpty(pascal)) return pascal;
        var sb = new StringBuilder(pascal.Length + 4);
        for (int i = 0; i < pascal.Length; i++)
        {
            char c = pascal[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(pascal[i - 1]) || char.IsDigit(pascal[i - 1]) ||
                              (i + 1 < pascal.Length && char.IsLower(pascal[i + 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool HasAttribute(ISymbol symbol, string fullAttrName) =>
        GetAttribute(symbol, fullAttrName) is not null;

    private static AttributeData? GetAttribute(ISymbol symbol, string fullAttrName)
    {
        foreach (var a in symbol.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullAttrName) return a;
        }

        return null;
    }

    private static string? GetAttrCtorString(ISymbol symbol, string fullAttrName)
    {
        var attr = GetAttribute(symbol, fullAttrName);
        if (attr is not null && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }

        return null;
    }

    private static string? GetNamedString(AttributeData attr, string name)
    {
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s;
            }
        }

        return null;
    }

    private static bool GetNamedBool(AttributeData attr, string name, bool fallback)
    {
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is bool b)
            {
                return b;
            }
        }

        return fallback;
    }

    private static string[] GetNamedStringArray(AttributeData attr, string name)
    {
        foreach (var kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Kind == TypedConstantKind.Array)
            {
                return kv.Value.Values
                    .Select(v => v.Value as string)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .ToArray();
            }
        }

        return Array.Empty<string>();
    }

    private static string? ExtractXmlSummary(ISymbol symbol)
    {
        string? xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml!);
            var summary = doc.Descendants("summary").FirstOrDefault();
            if (summary is null) return null;
            string text = string.Join(" ", summary.Value
                .Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                .Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static string BoolLit(bool v) => v ? "true" : "false";

    private static string Quote(string s) =>
        "\"" + s
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t") + "\"";
}
