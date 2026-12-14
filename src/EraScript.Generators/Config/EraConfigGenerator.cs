using static EraScript.Generators.GeneratorSymbols;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
        Scalar,
        ScalarObject,
        Enum,
        Collection,
        Array,
        StringConstructibleCollection,
        Map,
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
        public string Reader = "";
        public string Constraints = "";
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
                   Reader == other.Reader &&
                   Constraints == other.Constraints &&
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
        if (typeSymbol.ContainingType is not null || !GeneratorSymbols.IsPartial(typeSymbol)) return null;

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
            var (hydration, eraTypeExpr, isCollectionArray, isMap, mapValEraTypeExpr, elemCsType, reader) = ClassifyFieldType(prop.Type);

            bool isArray = isCollectionArray || (fieldAttr is not null && GetNamedBool(fieldAttr, "IsArray", false));
            bool isSymbolic = fieldAttr is not null && GetNamedBool(fieldAttr, "Symbolic", false);
            bool recurseObj = fieldAttr is not null && GetNamedBool(fieldAttr, "RecurseSymbolicObject", false);
            bool allowRemove = fieldAttr is not null && GetNamedBool(fieldAttr, "AllowRemoveVerb", false);
            string fieldDesc = (fieldAttr is not null ? GetNamedString(fieldAttr, "Description") : null)
                               ?? ExtractXmlSummary(prop)
                               ?? $"设置 {fieldKey}。";
            var constraints = new List<string>();
            if (FindAttribute(prop, "Required") is not null)
            {
                constraints.Add("Required = true");
                fieldDesc += " 必填。";
            }
            foreach (var (rule, label) in new[] { ("Range", "范围"), ("Length", "长度"), ("ElementRange", "元素范围") })
            {
                if (FindAttribute(prop, rule) is not { ConstructorArguments.Length: 2 } bounds) continue;
                string min = bounds.ConstructorArguments[0].ToCSharpString();
                string max = bounds.ConstructorArguments[1].ToCSharpString();
                constraints.Add($"{rule} = ({min}, {max})");
                fieldDesc += $" {label} [{min}, {max}]。";
            }
            string[] fieldAliases = fieldAttr is not null ? GetNamedStringArray(fieldAttr, "Aliases") : Array.Empty<string>();
            string setSnippet = (fieldAttr is not null ? GetNamedString(fieldAttr, "Snippet") : null)
                                ?? BuildDefaultSetSnippet(fieldKey, eraTypeExpr, isArray, isMap, isSymbolic);

            var fieldModel = new FieldModel
            {
                CsName = prop.Name,
                FieldKey = fieldKey,
                CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ElemCsType = elemCsType,
                Reader = reader,
                Constraints = string.Join(", ", constraints),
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

    private const string EraInt = "global::EraScript.Semantics.EraType.Int";
    private const string EraFloat = "global::EraScript.Semantics.EraType.Float";
    private const string EraBool = "global::EraScript.Semantics.EraType.Bool";
    private const string EraString = "global::EraScript.Semantics.EraType.String";
    private const string EraAny = "global::EraScript.Semantics.EraType.Any";
    private const string AstReader = "global::EraScript.Config.EraConfigAstReader.";

    // 标量、数组元素、映射值共用这一份类型映射，校验和水合也调用同一个读取器。
    private static (string EraType, string Reader) ClassifyScalar(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_String => (EraString, "TryReadString"),
        SpecialType.System_Int32 => (EraInt, "TryReadInt"),
        SpecialType.System_UInt16 => (EraInt, "TryReadUShort"),
        SpecialType.System_UInt32 => (EraInt, "TryReadUInt"),
        SpecialType.System_Int64 => (EraInt, "TryReadLong"),
        SpecialType.System_UInt64 => (EraInt, "TryReadUlong"),
        SpecialType.System_Single => (EraFloat, "TryReadSingle"),
        SpecialType.System_Double => (EraFloat, "TryReadDouble"),
        SpecialType.System_Boolean => (EraBool, "TryReadBool"),
        _ => (EraAny, ""),
    };

    private static (FieldHydrationKind Hydration, string EraTypeExpr, bool IsArray, bool IsMap,
        string MapValEraTypeExpr, string ElemCsType, string Reader) ClassifyFieldType(ITypeSymbol type)
    {
        var named = type as INamedTypeSymbol;
        bool nullable = named?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        var scalar = nullable ? named!.TypeArguments[0] : type;
        var (eraType, reader) = ClassifyScalar(scalar);
        if (reader.Length > 0)
            return (FieldHydrationKind.Scalar, eraType, false, false, EraAny, "", reader);
        if (scalar.SpecialType == SpecialType.System_Object)
            return (FieldHydrationKind.ScalarObject, EraAny, false, false, EraAny, "", "");
        if (scalar.TypeKind == TypeKind.Enum)
            return (nullable ? FieldHydrationKind.None : FieldHydrationKind.Enum, EraString, false, false, EraAny, "", "");

        string? defName = named?.ConstructedFrom.ToDisplayString();
        bool isCollection = defName is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>"
            or "System.Collections.Generic.ICollection<T>" or "System.Collections.Generic.IList<T>";
        bool isMap = defName is ("System.Collections.Generic.Dictionary<TKey, TValue>" or "System.Collections.Generic.IDictionary<TKey, TValue>")
            && named!.TypeArguments[0].SpecialType == SpecialType.System_String;

        ITypeSymbol? element = type is IArrayTypeSymbol { Rank: 1 } array ? array.ElementType
            : isCollection ? named!.TypeArguments[0]
            : isMap ? named!.TypeArguments[1] : null;
        if (element is not null)
        {
            string elemName = element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var (elementType, elementReader) = ClassifyScalar(element);
            if (isMap)
            {
                var kind = element.SpecialType == SpecialType.System_Object ? FieldHydrationKind.ObjectMap
                    : elementReader.Length == 0 ? FieldHydrationKind.None : FieldHydrationKind.Map;
                return (kind, EraAny, false, true, elementType, elemName, elementReader);
            }

            if (elementReader.Length > 0)
            {
                var kind = isCollection ? FieldHydrationKind.Collection : FieldHydrationKind.Array;
                return (kind, elementType, true, false, EraAny, elemName, elementReader);
            }

            if (isCollection && element is INamedTypeSymbol elemNamed &&
                elemNamed.InstanceConstructors.Any(c =>
                    c.DeclaredAccessibility == Accessibility.Public &&
                    c.Parameters.Length >= 1 &&
                    c.Parameters[0].Type.SpecialType == SpecialType.System_String &&
                    c.Parameters.Skip(1).All(p => p.IsOptional)))
            {
                return (FieldHydrationKind.StringConstructibleCollection, EraString, true, false, EraAny, elemName, "");
            }
        }

        return (FieldHydrationKind.None, EraAny, false, false, EraAny, "", "");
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

            if (f.Hydration is FieldHydrationKind.Collection or FieldHydrationKind.Array or
                FieldHydrationKind.StringConstructibleCollection or FieldHydrationKind.Map or FieldHydrationKind.ObjectMap)
            {
                if (f.Hydration == FieldHydrationKind.Array && !f.HasSetter) continue;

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
                case FieldHydrationKind.Scalar:
                    sb.Append("                    if (").Append(AstReader).Append(f.Reader)
                        .Append("(entry.Value, out var ").Append(varName).AppendLine("))");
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

        sb.AppendLine("                default: break;");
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
            case FieldHydrationKind.Collection:
            case FieldHydrationKind.Array:
            case FieldHydrationKind.Map:
                sb.Append("                    ");
                if (f.Hydration == FieldHydrationKind.Array)
                    sb.Append("this.").Append(f.CsName).Append(" = ");
                sb.Append(AstReader).Append("Apply").Append(f.Hydration).Append("<").Append(f.ElemCsType)
                    .Append(">(this.").Append(f.CsName).Append(", ").Append(opExpr)
                    .Append(", entry.Value, ").Append(AstReader).Append(f.Reader).AppendLine(");");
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
                .Append(Quote(f.Description)).Append(")");
            var initializers = new List<string>();
            if (f.Constraints.Length > 0) initializers.Add(f.Constraints);
            // 字符串标量允许数字版本号等已有写法。
            if (f.Reader.Length > 0 && (f.Hydration != FieldHydrationKind.Scalar || f.EraTypeExpr != EraString))
                initializers.Add($"AcceptsLiteral = static value => {AstReader}{f.Reader}(value, out _)");
            if (initializers.Count > 0) sb.Append(" { ").Append(string.Join(", ", initializers)).Append(" }");
            sb.AppendLine(";");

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
                string addSnippet = BuildListSnippet(addName, f.EraTypeExpr, f.IsSymbolic);
                sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                sb.Append("            ").Append(Quote(addName)).AppendLine(",");
                sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (").Append(Quote(f.FieldKey)).Append(", ").Append(f.IsMap ? EraString : f.EraTypeExpr).AppendLine(", false) }, global::EraScript.Semantics.EraType.Void),");
                sb.Append("            ").Append(Quote(addDetail)).AppendLine(",");
                sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{addDetail}。")).AppendLine(",");
                sb.Append("            ").Append(Quote(addSnippet)).AppendLine("));");

                if (f.AllowRemoveVerb)
                {
                    string remName = "remove_" + f.FieldKey;
                    string remDetail = $"移除继承的 {f.FieldKey} 列表项";
                    string remSnippet = BuildListSnippet(remName, f.EraTypeExpr, f.IsSymbolic);
                    sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                    sb.Append("            ").Append(Quote(remName)).AppendLine(",");
                    sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (").Append(Quote(f.FieldKey)).Append(", ").Append(f.IsMap ? EraString : f.EraTypeExpr).AppendLine(", false) }, global::EraScript.Semantics.EraType.Void),");
                    sb.Append("            ").Append(Quote(remDetail)).AppendLine(",");
                    sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{remDetail}。")).AppendLine(",");
                    sb.Append("            ").Append(Quote(remSnippet)).AppendLine("));");
                }
            }

            foreach (string alias in f.Aliases)
            {
                sb.AppendLine($"        fields[{Quote(alias)}] = fields[{Quote(f.FieldKey)}];");
                EmitAliasVerb(sb, "set_", f.FieldKey, alias);
                if (f.IsArray) EmitAliasVerb(sb, "add_", f.FieldKey, alias);
                if (f.IsArray && f.AllowRemoveVerb) EmitAliasVerb(sb, "remove_", f.FieldKey, alias);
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

    private static void EmitAliasVerb(StringBuilder sb, string prefix, string field, string alias)
    {
        string name = Quote(prefix + field);
        string aliasName = Quote(prefix + alias);
        // 仅替换动词拼写，复用主字段的参数签名、约束说明与自定义片段。
        sb.AppendLine("        {");
        sb.AppendLine($"            var original = verbs.Find(v => v.Name == {name})!;");
        sb.AppendLine($"            verbs.Add(original with {{ Name = {aliasName}, Snippet = original.Snippet.Replace({name}, {aliasName}) }});");
        sb.AppendLine("        }");
    }

    private static string BuildListSnippet(string verb, string type, bool symbolic) => type switch
    {
        EraInt => $"{verb}(${{1:0}})",
        EraFloat => $"{verb}(${{1:0.0}})",
        EraBool => $"{verb}(${{1:false}})",
        _ => symbolic ? $"{verb}(${{1:item}})" : $"{verb}(\"${{1:item}}\")",
    };

    private static string BuildDefaultSetSnippet(string fieldKey, string eraType, bool isArray, bool isMap, bool isSymbolic)
    {
        string verb = "set_" + fieldKey;
        if (isMap && !isArray)
            return $"{verb}({{ ${{1:key}}: ${{2:value}} }})";
        if (isArray || eraType is EraInt or EraFloat or EraBool)
            return BuildListSnippet(verb, eraType, isSymbolic);
        if (eraType == EraString)
            return isSymbolic ? $"{verb}(${{1:{fieldKey}}})" : $"{verb}(\"${{1:{fieldKey}}}\")";
        return $"{verb}(${{1:value}})";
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

    private static string BoolLit(bool v) => v ? "true" : "false";

    private static string Quote(string s) => SymbolDisplay.FormatLiteral(s, true);
}
