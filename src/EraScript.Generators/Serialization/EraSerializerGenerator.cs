using static EraScript.Generators.GeneratorSymbols;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// 单一职责 Roslyn 增量源生成器：
/// 为标记 <c>[EraSerializable]</c> 的 <c>partial class</c> / <c>partial record</c> / <c>partial struct</c>
/// 生成零反射 <c>IEraFormatter&lt;T&gt;</c> 双向序列化器，并通过 <c>[ModuleInitializer]</c> 自动注册至
/// <c>EraFormatterRegistry.Global</c>（100% NativeAOT / IL Trimming 友好）。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraSerializerGenerator : IIncrementalGenerator
{
    private const string EraSerializableAttr = "EraScript.Attributes.EraSerializableAttribute";
    private const string EraNameAttr = "EraScript.Attributes.EraNameAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var targets = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraSerializableAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(targets, static (spc, model) => EmitFormatter(spc, model!));
    }

    private enum PropShapeKind
    {
        Direct,
        NullableValue,
        Enum,
        Array,
        List,
        Dictionary,
    }

    private sealed record PropModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public string CsType = "";
        public string ElemType = "";
        public PropShapeKind Shape = PropShapeKind.Direct;
        public bool IsValueType;
        public bool IsNullableRef;
        public bool HasSetter;
        public bool Initialize;
        public bool UseWithInit;
        public int CtorParamIndex = -1;
    }

    private sealed record TargetModel
    {
        public string Namespace = "";
        public string TypeName = "";
        public string FullTypeName = "";
        public string SafeHintName = "";
        public string Keyword = "class";
        public bool IsValueType;
        public EquatableList<string> ConstructorDefaults = new();
        public EquatableList<string> NestedFormatters = new();
        public EquatableList<PropModel> Properties = new();
    }

    private static TargetModel? ExtractTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol) return null;
        if (typeSymbol.IsAbstract || typeSymbol.IsStatic || typeSymbol.IsGenericType) return null;

        // 暂不处理嵌套在非顶级类型内的声明（保持代码生成简洁无歧义）
        if (typeSymbol.ContainingType is not null) return null;

        string ns = typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? ""
            : typeSymbol.ContainingNamespace.ToDisplayString();

        string keyword = typeSymbol.IsRecord
            ? (typeSymbol.IsValueType ? "record struct" : "record")
            : (typeSymbol.IsValueType ? "struct" : "class");

        var model = new TargetModel
        {
            Namespace = ns,
            TypeName = typeSymbol.Name,
            FullTypeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            SafeHintName = (string.IsNullOrEmpty(ns) ? typeSymbol.Name : ns + "_" + typeSymbol.Name).Replace('.', '_'),
            Keyword = keyword,
            IsValueType = typeSymbol.IsValueType,
        };

        var ctor = SerializationConstructor(typeSymbol);
        if (ctor is null) return null;
        var ctorParamMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in ctor.Parameters)
        {
            ctorParamMap[parameter.Name] = parameter.Ordinal;
            model.ConstructorDefaults.Add(MethodAnalyzer.FormatDefaultValue(parameter));
        }

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol prop) continue;
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public) continue;
            if (prop.GetMethod?.DeclaredAccessibility != Accessibility.Public || HasAttribute(prop, EraIgnoreAttr)) continue;
            if (prop.Type is IArrayTypeSymbol { Rank: > 1 } || prop.Type.IsRefLikeType) continue;

            // 忽略 record 自动生成的 EqualityContract
            if (prop.Name == "EqualityContract" && typeSymbol.IsRecord) continue;

            bool hasSetter = prop.SetMethod is not null && prop.SetMethod.DeclaredAccessibility == Accessibility.Public;
            int ctorIdx = ctorParamMap.TryGetValue(prop.Name, out int idx) ? idx : -1;
            if (!hasSetter && ctorIdx < 0) continue;

            string scriptName = FirstString(GetAttribute(prop, EraNameAttr)) ?? ToSnakeCase(prop.Name);
            var (shape, elemType) = ClassifyType(prop.Type);
            if (shape is PropShapeKind.Array or PropShapeKind.List or PropShapeKind.Dictionary or PropShapeKind.NullableValue)
                CollectNestedFormatters(ElementType(prop.Type), model.NestedFormatters);

            bool isInitOnly = prop.SetMethod?.IsInitOnly == true;
            // 对 record 的非 required init 属性使用条件 `with`，避免读取缺字段的旧存档时覆盖新版本的默认初始值。
            bool useWithInit = !prop.IsRequired && isInitOnly && ctorIdx < 0 && typeSymbol.IsRecord;
            model.Properties.Add(new PropModel
            {
                CsName = prop.Name,
                ScriptName = scriptName,
                CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ElemType = elemType,
                Shape = shape,
                IsValueType = prop.Type.IsValueType,
                IsNullableRef = !prop.Type.IsValueType && prop.Type.NullableAnnotation == NullableAnnotation.Annotated,
                HasSetter = hasSetter,
                Initialize = prop.IsRequired || (isInitOnly && ctorIdx < 0 && !useWithInit),
                UseWithInit = useWithInit,
                CtorParamIndex = ctorIdx,
            });
        }

        return model;
    }

    private static (PropShapeKind Shape, string ElemType) ClassifyType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nt)
        {
            if (nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && nt.TypeArguments.Length == 1)
            {
                var inner = nt.TypeArguments[0];
                return (PropShapeKind.NullableValue, inner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }

            if (nt.TypeKind == TypeKind.Enum)
            {
                return (PropShapeKind.Enum, nt.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }

            string origDef = nt.OriginalDefinition.ToDisplayString();
            if ((origDef == "System.Collections.Generic.List<T>" ||
                 origDef == "System.Collections.Generic.IList<T>" ||
                 origDef == "System.Collections.Generic.IReadOnlyList<T>") &&
                nt.TypeArguments.Length == 1)
            {
                return (PropShapeKind.List, nt.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }

            if ((origDef == "System.Collections.Generic.Dictionary<TKey, TValue>" ||
                 origDef == "System.Collections.Generic.IDictionary<TKey, TValue>" ||
                 origDef == "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>") &&
                nt.TypeArguments.Length == 2 &&
                nt.TypeArguments[0].SpecialType == SpecialType.System_String)
            {
                return (PropShapeKind.Dictionary, nt.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
        }

        if (type is IArrayTypeSymbol arr)
        {
            return (PropShapeKind.Array, arr.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }

        return (PropShapeKind.Direct, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
    }

    private static ITypeSymbol ElementType(ITypeSymbol type) => type is IArrayTypeSymbol array
        ? array.ElementType : ((INamedTypeSymbol)type).TypeArguments.Last();

    private static void CollectNestedFormatters(ITypeSymbol type, EquatableList<string> formats)
    {
        var (shape, element) = ClassifyType(type);
        if (shape == PropShapeKind.Direct) return;
        string name = shape == PropShapeKind.NullableValue ? "Nullable" : shape.ToString();
        string expression = $"Era{name}Formatter<{element}>.Instance";
        if (!formats.Contains(expression)) formats.Add(expression);
        if (shape != PropShapeKind.Enum) CollectNestedFormatters(ElementType(type), formats);
    }

    private static void EmitFormatter(SourceProductionContext spc, TargetModel m)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("using EraScript.Runtime.Abstractions;");
        sb.AppendLine("using EraScript.Serialization;");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(m.Namespace))
        {
            sb.Append("namespace ").Append(m.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        string fmtClassName = $"EraFormatter_{m.SafeHintName}";
        sb.AppendLine($"internal sealed class {fmtClassName} : IEraFormatter<{m.FullTypeName}>");
        sb.AppendLine("{");
        sb.AppendLine($"    public static readonly {fmtClassName} Instance = new();");
        sb.AppendLine();
        sb.AppendLine("    [ModuleInitializer]");
        sb.AppendLine("    internal static void AutoRegister()");
        sb.AppendLine("    {");
        sb.AppendLine("        EraFormatterRegistry.Global.Register(Instance);");
        foreach (string formatter in m.NestedFormatters)
            sb.AppendLine($"        EraFormatterRegistry.Global.TryRegister({formatter});");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Serialize
        sb.AppendLine($"    public object? Serialize({m.FullTypeName} value, IEraLuaBackend backend, IEraFormatterResolver resolver)");
        sb.AppendLine("    {");
        if (!m.IsValueType)
        {
            sb.AppendLine("        if (value is null) return null;");
        }

        sb.AppendLine("        var tbl = backend.CreateTable();");
        foreach (var p in m.Properties)
        {
            string expr = EmitSerializeExpr(p, $"value.@{p.CsName}");
            sb.AppendLine($"        backend.SetTableField(tbl, {SymbolDisplay.FormatLiteral(p.ScriptName, true)}, {expr});");
        }

        sb.AppendLine("        return tbl;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Deserialize
        sb.AppendLine($"    public {m.FullTypeName} Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) return default!;");

        for (int i = 0; i < m.Properties.Count; i++)
        {
            var p = m.Properties[i];
            sb.AppendLine($"        var raw_{i} = backend.GetTableField(value, {SymbolDisplay.FormatLiteral(p.ScriptName, true)});");
        }

        var args = m.ConstructorDefaults.ToArray();
        var initializers = new List<string>();
        var setters = new List<string>();
        for (int i = 0; i < m.Properties.Count; i++)
        {
            var p = m.Properties[i];
            string expression = EmitDeserializeExpr(p, $"raw_{i}");
            if (p.CtorParamIndex >= 0)
            {
                string fallback = args[p.CtorParamIndex];
                args[p.CtorParamIndex] = $"raw_{i} is null ? {fallback} : {expression}";
            }
            if (p.Initialize)
                initializers.Add($"@{p.CsName} = {expression}");
            else if (p.UseWithInit)
                setters.Add($"        if (raw_{i} is not null) result = result with {{ @{p.CsName} = {expression} }};");
            else if (p.HasSetter && p.CtorParamIndex < 0)
                setters.Add($"        if (raw_{i} is not null) result.@{p.CsName} = {expression};");
        }
        sb.Append($"        var result = new {m.FullTypeName}({string.Join(", ", args)})");
        if (initializers.Count > 0) sb.Append($" {{ {string.Join(", ", initializers)} }}");
        sb.AppendLine(";");
        foreach (var setter in setters) sb.AppendLine(setter);
        sb.AppendLine("        return result;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource($"{m.SafeHintName}.EraSerializer.g.cs", sb.ToString());
    }

    private static string EmitSerializeExpr(PropModel p, string access) => p.Shape switch
    {
        PropShapeKind.NullableValue => $"EraNullableFormatter<{p.ElemType}>.Instance.Serialize({access}, backend, resolver)",
        PropShapeKind.Enum => $"EraEnumFormatter<{p.ElemType}>.Instance.Serialize({access}, backend, resolver)",
        PropShapeKind.Array => $"({access} is null ? null : EraArrayFormatter<{p.ElemType}>.Instance.Serialize({access}, backend, resolver))",
        PropShapeKind.List => $"({access} is null ? null : EraListFormatter<{p.ElemType}>.Instance.Serialize({access} is List<{p.ElemType}> _l_{p.CsName} ? _l_{p.CsName} : new List<{p.ElemType}>({access}), backend, resolver))",
        PropShapeKind.Dictionary => $"({access} is null ? null : EraDictionaryFormatter<{p.ElemType}>.Instance.Serialize({access} is Dictionary<string, {p.ElemType}> _d_{p.CsName} ? _d_{p.CsName} : new Dictionary<string, {p.ElemType}>({access}), backend, resolver))",
        _ => p.IsNullableRef
            ? $"({access} is null ? null : EraSerializer.Serialize({access}, backend, resolver))"
            : $"EraSerializer.Serialize({access}, backend, resolver)",
    };

    private static string EmitDeserializeExpr(PropModel p, string rawVar) => p.Shape switch
    {
        PropShapeKind.NullableValue => $"EraNullableFormatter<{p.ElemType}>.Instance.Deserialize({rawVar}, backend, resolver)",
        PropShapeKind.Enum => $"EraEnumFormatter<{p.ElemType}>.Instance.Deserialize({rawVar}, backend, resolver)",
        PropShapeKind.Array => $"EraArrayFormatter<{p.ElemType}>.Instance.Deserialize({rawVar}, backend, resolver)",
        PropShapeKind.List => $"EraListFormatter<{p.ElemType}>.Instance.Deserialize({rawVar}, backend, resolver)",
        PropShapeKind.Dictionary => $"EraDictionaryFormatter<{p.ElemType}>.Instance.Deserialize({rawVar}, backend, resolver)",
        _ => $"EraSerializer.Deserialize<{p.CsType}>({rawVar}, backend, resolver)",
    };
}
