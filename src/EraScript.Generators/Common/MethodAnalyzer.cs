using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static EraScript.Generators.GeneratorSymbols;

namespace EraScript.Generators;

internal static class MethodAnalyzer
{
    internal static readonly HashSet<string> SkippedMethodNames = new(StringComparer.Ordinal)
    {
        "ToString", "Equals", "GetHashCode", "GetType", "Dispose", "DisposeAsync",
        "Deconstruct", "PrintMembers", "<Clone>$",
        "InstallToLua", "InstallToBackend", "RegisterToCatalog", "ToLuaTable", "ToBackendTable",
    };

    internal static readonly SymbolDisplayFormat NullableFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    internal sealed record ParamModel
    {
        public string Name = "";
        public string CsType = "";
        public string UnderlyingType = "";
        public bool IsNullable;
        public bool IsCancellationToken;
        public bool IsParams;
        public string ParamsElementType = "";
        public bool HasDefault;
        public string DefaultLiteral = "default";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public bool IsBackendAgnostic = true;
    }

    internal sealed record MethodModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public bool IsStatic;
        public bool IsAsync;
        public bool ReturnsVoid;
        public bool NullableReturn;
        public string EraReturnTypeExpr = "global::EraScript.Semantics.EraType.Void";
        public bool IsBackendAgnostic = true;
        public EquatableList<ParamModel> Parameters = new();
    }

    internal static bool IsExportCandidate(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary && method.DeclaredAccessibility == Accessibility.Public &&
        !method.IsImplicitlyDeclared && !method.IsGenericMethod && !SkippedMethodNames.Contains(method.Name)
        && FindAttribute(method, "Ignore") is null;

    internal static bool AreMethodSignatureTypesSupported(IMethodSymbol method)
    {
        foreach (var p in method.Parameters)
        {
            if (p.RefKind != RefKind.None) return false;
            string full = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (full == "global::System.Threading.CancellationToken") continue;
            if (p.IsParams && p.Type is IArrayTypeSymbol arr && IsScriptSupportedValueType(arr.ElementType)) continue;
            if (!IsScriptSupportedValueType(p.Type)) return false;
        }

        if (method.ReturnType is INamedTypeSymbol task &&
            task.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" && task.Name is "Task" or "ValueTask")
            return task.TypeArguments.Length == 0 || IsScriptSupportedValueType(task.TypeArguments[0]);
        return method.ReturnsVoid || IsScriptSupportedValueType(method.ReturnType);
    }

    internal static (ITypeSymbol Underlying, bool IsNullable) UnwrapNullableType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nt &&
            nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nt.TypeArguments.Length == 1)
        {
            return (nt.TypeArguments[0], true);
        }

        if (type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            return (type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), true);
        }

        return (type, false);
    }

    internal static bool IsScriptSupportedValueType(ITypeSymbol type)
    {
        var (core, _) = UnwrapNullableType(type);
        string nonNull = core.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        return nonNull is "int" or "long" or "uint" or "ushort" or "double" or "float" or "bool" or "string"
            or "Lua.LuaTable" or "Lua.LuaFunction" or "Lua.LuaValue";
    }

    internal static bool IsBackendAgnosticValueType(ITypeSymbol type)
    {
        var (core, _) = UnwrapNullableType(type);
        string nonNull = core.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        return nonNull is "int" or "long" or "uint" or "ushort" or "double" or "float" or "bool" or "string";
    }

    internal static ParamModel AnalyzeParam(IParameterSymbol p)
    {
        string fullType = p.Type.ToDisplayString(NullableFormat);
        bool isCt = fullType == "global::System.Threading.CancellationToken";
        if (p.IsParams && p.Type is IArrayTypeSymbol arr)
        {
            var (elemCore, _) = UnwrapNullableType(arr.ElementType);
            string elemTypeFull = elemCore.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return new ParamModel
            {
                Name = ToSnakeCase(p.Name),
                CsType = fullType,
                UnderlyingType = elemTypeFull,
                IsParams = true,
                ParamsElementType = arr.ElementType.ToDisplayString(NullableFormat),
                IsNullable = UnwrapNullableType(arr.ElementType).IsNullable,
                HasDefault = true,
                EraTypeExpr = MapToEraTypeExpr(arr.ElementType),
                IsBackendAgnostic = IsBackendAgnosticValueType(arr.ElementType),
            };
        }

        var (coreType, isNullable) = UnwrapNullableType(p.Type);

        return new ParamModel
        {
            Name = ToSnakeCase(p.Name),
            CsType = fullType,
            UnderlyingType = coreType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsNullable = isNullable,
            IsCancellationToken = isCt,
            HasDefault = p.HasExplicitDefaultValue || isNullable,
            DefaultLiteral = FormatDefaultValue(p),
            EraTypeExpr = MapToEraTypeExpr(p.Type),
            IsBackendAgnostic = isCt || IsBackendAgnosticValueType(p.Type) || p.Type.SpecialType == SpecialType.System_Object,
        };
    }

    internal static MethodModel AnalyzeMethod(IMethodSymbol method, string name)
    {
        var result = method.ReturnType;
        bool async = result is INamedTypeSymbol nt && nt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks"
            && nt.Name is "Task" or "ValueTask";
        bool returnsVoid = method.ReturnsVoid;
        if (async)
        {
            var task = (INamedTypeSymbol)result;
            returnsVoid = task.TypeArguments.Length == 0;
            if (!returnsVoid) result = task.TypeArguments[0];
        }

        var model = new MethodModel
        {
            CsName = method.Name,
            ScriptName = name,
            IsStatic = method.IsStatic,
            IsAsync = async,
            ReturnsVoid = returnsVoid,
            NullableReturn = !returnsVoid && UnwrapNullableType(result).IsNullable,
            EraReturnTypeExpr = returnsVoid ? "global::EraScript.Semantics.EraType.Void" : MapToEraTypeExpr(result),
            IsBackendAgnostic = returnsVoid || IsBackendAgnosticValueType(result) || result.SpecialType == SpecialType.System_Object,
        };
        foreach (var p in method.Parameters)
        {
            var parameter = AnalyzeParam(p);
            model.Parameters.Add(parameter);
            model.IsBackendAgnostic &= parameter.IsBackendAgnostic;
        }
        return model;
    }

    internal static string MapToEraTypeExpr(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nt &&
            nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nt.TypeArguments.Length == 1)
        {
            return $"{MapToEraTypeExpr(nt.TypeArguments[0])}.MakeNullable()";
        }

        string nonNull = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        string baseExpr = nonNull switch
        {
            "int" or "long" or "uint" or "ushort" or "short" or "byte" => "global::EraScript.Semantics.EraType.Int",
            "double" or "float" or "decimal" => "global::EraScript.Semantics.EraType.Float",
            "bool" => "global::EraScript.Semantics.EraType.Bool",
            "string" => "global::EraScript.Semantics.EraType.String",
            "void" => "global::EraScript.Semantics.EraType.Void",
            "Lua.LuaTable" => "new global::EraScript.Semantics.ArrayType(global::EraScript.Semantics.EraType.Any)",
            _ => "global::EraScript.Semantics.EraType.Any",
        };

        if (type.NullableAnnotation == NullableAnnotation.Annotated && baseExpr != "global::EraScript.Semantics.EraType.Any")
        {
            return $"{baseExpr}.MakeNullable()";
        }

        return baseExpr;
    }

    internal static string FormatDefaultValue(IParameterSymbol p)
    {
        if (!p.HasExplicitDefaultValue || p.ExplicitDefaultValue is null) return $"default({p.Type.ToDisplayString(NullableFormat)})!";
        return p.ExplicitDefaultValue switch
        {
            bool b => b ? "true" : "false",
            string s => SymbolDisplay.FormatLiteral(s, true),
            uint u => u.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u",
            ushort us => us.ToString(System.Globalization.CultureInfo.InvariantCulture),
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L",
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
            _ => "default!",
        };
    }
}
