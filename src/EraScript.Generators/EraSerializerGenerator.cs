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

    private sealed class PropModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public string CsType = "";
        public string ElemType = "";
        public PropShapeKind Shape = PropShapeKind.Direct;
        public bool IsValueType;
        public bool IsNullableRef;
        public bool HasSetter;
        public int CtorParamIndex = -1;
    }

    private sealed class TargetModel
    {
        public string Namespace = "";
        public string TypeName = "";
        public string FullTypeName = "";
        public string SafeHintName = "";
        public string Keyword = "class";
        public bool IsValueType;
        public bool HasParameterlessCtor;
        public int PrimaryCtorParamCount;
        public List<PropModel> Properties = new();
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

        // 检查无参构造或位置记录主构造
        IMethodSymbol? parameterless = null;
        IMethodSymbol? bestCtor = null;
        foreach (var ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public) continue;
            if (ctor.Parameters.Length == 0)
            {
                parameterless = ctor;
                break;
            }

            if (!ctor.IsImplicitlyDeclared && (bestCtor is null || ctor.Parameters.Length > bestCtor.Parameters.Length))
            {
                bestCtor = ctor;
            }
        }

        if (typeSymbol.IsValueType && parameterless is null && bestCtor is null)
        {
            model.HasParameterlessCtor = true;
        }
        else if (parameterless is not null)
        {
            model.HasParameterlessCtor = true;
        }
        else if (bestCtor is not null)
        {
            model.PrimaryCtorParamCount = bestCtor.Parameters.Length;
        }

        var ctorParamMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!model.HasParameterlessCtor && bestCtor is not null)
        {
            for (int i = 0; i < bestCtor.Parameters.Length; i++)
            {
                ctorParamMap[bestCtor.Parameters[i].Name] = i;
            }
        }

        foreach (var member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol prop) continue;
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public) continue;
            if (prop.GetMethod is null || HasAttribute(prop, EraIgnoreAttr)) continue;

            // 忽略 record 自动生成的 EqualityContract
            if (prop.Name == "EqualityContract" && typeSymbol.IsRecord) continue;

            bool hasSetter = prop.SetMethod is not null && prop.SetMethod.DeclaredAccessibility == Accessibility.Public;
            int ctorIdx = ctorParamMap.TryGetValue(prop.Name, out int idx) ? idx : -1;
            if (!hasSetter && ctorIdx < 0) continue;

            string scriptName = GetAttributeStringArg(prop, EraNameAttr) ?? ToSnakeCase(prop.Name);
            var (shape, elemType) = ClassifyType(prop.Type);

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
            string expr = EmitSerializeExpr(p, $"value.{p.CsName}");
            sb.AppendLine($"        backend.SetTableField(tbl, \"{Escape(p.ScriptName)}\", {expr});");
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
            sb.AppendLine($"        var raw_{i} = backend.GetTableField(value, \"{Escape(p.ScriptName)}\");");
        }

        if (!m.HasParameterlessCtor && m.PrimaryCtorParamCount > 0)
        {
            var ctorArgs = new string[m.PrimaryCtorParamCount];
            for (int k = 0; k < ctorArgs.Length; k++) ctorArgs[k] = "default!";
            var remainingSetters = new List<(PropModel Prop, int Index)>();

            for (int i = 0; i < m.Properties.Count; i++)
            {
                var p = m.Properties[i];
                if (p.CtorParamIndex >= 0 && p.CtorParamIndex < ctorArgs.Length)
                {
                    ctorArgs[p.CtorParamIndex] = EmitDeserializeExpr(p, $"raw_{i}");
                }
                else if (p.HasSetter)
                {
                    remainingSetters.Add((p, i));
                }
            }

            sb.Append($"        var result = new {m.FullTypeName}(").Append(string.Join(", ", ctorArgs)).AppendLine(");");
            foreach (var (p, idx) in remainingSetters)
            {
                sb.AppendLine($"        if (raw_{idx} is not null) result.{p.CsName} = {EmitDeserializeExpr(p, $"raw_{idx}")};");
            }

            sb.AppendLine("        return result;");
        }
        else
        {
            sb.AppendLine($"        var result = new {m.FullTypeName}();");
            for (int i = 0; i < m.Properties.Count; i++)
            {
                var p = m.Properties[i];
                if (!p.HasSetter) continue;
                sb.AppendLine($"        if (raw_{i} is not null) result.{p.CsName} = {EmitDeserializeExpr(p, $"raw_{i}")};");
            }

            sb.AppendLine("        return result;");
        }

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

    private static bool HasAttribute(ISymbol sym, string fullName)
    {
        foreach (var a in sym.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullName) return true;
        }

        return false;
    }

    private static string? GetAttributeStringArg(ISymbol sym, string fullName)
    {
        foreach (var a in sym.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullName && a.ConstructorArguments.Length > 0)
            {
                return a.ConstructorArguments[0].Value as string;
            }
        }

        return null;
    }

    private static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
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

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
