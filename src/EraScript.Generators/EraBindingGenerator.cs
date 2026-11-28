using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// EraScript 零反射增量源生成器：
/// 扫描 <c>[EraModule]</c>、<c>[EraGlobal]</c> 与 <c>[EraHostType]</c>，
/// 默认自动导出全部 <c>public</c> 成员并将 C# PascalCase（含 <c>Async</c> 后缀）自动转为 <c>.ers</c> 的 <c>snake_case</c>，
/// 无需逐个手写成员特性；仅在需要排除或改名时使用 <c>[EraIgnore]</c> / <c>[EraName]</c>。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraBindingGenerator : IIncrementalGenerator
{
    private const string EraModuleAttr = "EraScript.Attributes.EraModuleAttribute";
    private const string EraGlobalAttr = "EraScript.Attributes.EraGlobalAttribute";
    private const string EraHostTypeAttr = "EraScript.Attributes.EraHostTypeAttribute";
    private const string EraNameAttr = "EraScript.Attributes.EraNameAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    private static readonly HashSet<string> SkippedMethodNames = new(StringComparer.Ordinal)
    {
        "ToString", "Equals", "GetHashCode", "GetType", "Dispose", "DisposeAsync",
        "InstallToLua", "RegisterToCatalog", "ToLuaTable",
    };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var modules = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraModuleAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.Module))
            .Where(static m => m is not null);

        var globals = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraGlobalAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.Global))
            .Where(static m => m is not null);

        var hostTypes = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraHostTypeAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.HostType))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(modules, static (spc, model) => EmitTarget(spc, model!));
        context.RegisterSourceOutput(globals, static (spc, model) => EmitTarget(spc, model!));
        context.RegisterSourceOutput(hostTypes, static (spc, model) => EmitTarget(spc, model!));
    }

    private enum TargetKind { Module, Global, HostType }

    private sealed class ParamModel
    {
        public string Name = "";
        public string CsType = "";
        public string UnderlyingType = "";
        public bool IsNullable;
        public bool IsCancellationToken;
        public bool HasDefault;
        public string DefaultLiteral = "default";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
    }

    private sealed class MethodModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public bool IsStatic;
        public bool IsAsync;
        public bool ReturnsVoid;
        public string UnwrappedReturnType = "void";
        public string EraReturnTypeExpr = "global::EraScript.Semantics.EraType.Void";
        public List<ParamModel> Parameters = new();
    }

    private sealed class PropertyModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
    }

    private sealed class TargetModel
    {
        public TargetKind Kind;
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public bool IsStaticClass;
        public string ExportName = "";
        public bool IsCharacter;
        public List<MethodModel> Methods = new();
        public List<PropertyModel> Properties = new();
    }

    private static TargetModel? ExtractTarget(GeneratorAttributeSyntaxContext ctx, TargetKind kind)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not ClassDeclarationSyntax classDecl) return null;

        var attr = ctx.Attributes.FirstOrDefault();
        string? explicitName = null;
        bool isCharacter = false;
        if (attr is not null)
        {
            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s && !string.IsNullOrWhiteSpace(s))
            {
                explicitName = s;
            }

            foreach (var na in attr.NamedArguments)
            {
                if (na.Key == "IsCharacter" && na.Value.Value is bool b) isCharacter = b;
            }
        }

        string exportName = explicitName ?? DeriveDefaultExportName(typeSym.Name, kind);

        string ns = typeSym.ContainingNamespace.IsGlobalNamespace
            ? ""
            : typeSym.ContainingNamespace.ToDisplayString();

        var model = new TargetModel
        {
            Kind = kind,
            Namespace = ns,
            ClassName = typeSym.Name,
            Modifiers = classDecl.Modifiers.ToString(),
            IsStaticClass = typeSym.IsStatic,
            ExportName = exportName,
            IsCharacter = isCharacter,
        };

        foreach (var member in typeSym.GetMembers())
        {
            if (member.DeclaredAccessibility != Accessibility.Public) continue;
            if (member.IsImplicitlyDeclared) continue;
            if (HasAttribute(member, EraIgnoreAttr)) continue;

            if (member is IMethodSymbol method &&
                method.MethodKind == MethodKind.Ordinary &&
                !SkippedMethodNames.Contains(method.Name) &&
                !method.IsGenericMethod)
            {
                if (!AreMethodSignatureTypesSupported(method)) continue;

                string scriptName = GetCustomName(member) ?? ToEraMethodName(method.Name);
                var (isAsync, returnsVoid, unwrappedRet, eraRetExpr) = AnalyzeReturnType(method.ReturnType);
                var mm = new MethodModel
                {
                    CsName = method.Name,
                    ScriptName = scriptName,
                    IsStatic = method.IsStatic,
                    IsAsync = isAsync,
                    ReturnsVoid = returnsVoid,
                    UnwrappedReturnType = unwrappedRet,
                    EraReturnTypeExpr = eraRetExpr,
                };

                foreach (var p in method.Parameters)
                {
                    mm.Parameters.Add(AnalyzeParam(p));
                }

                model.Methods.Add(mm);
            }
            else if (kind == TargetKind.HostType &&
                     member is IPropertySymbol prop &&
                     !prop.IsIndexer &&
                     prop.GetMethod is not null &&
                     !prop.IsStatic &&
                     IsScriptSupportedValueType(prop.Type))
            {
                string scriptName = GetCustomName(member) ?? ToSnakeCase(prop.Name);
                model.Properties.Add(new PropertyModel
                {
                    CsName = prop.Name,
                    ScriptName = scriptName,
                    EraTypeExpr = MapToEraTypeExpr(prop.Type),
                });
            }
        }

        return model;
    }

    private static bool HasAttribute(ISymbol symbol, string attrFullName) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attrFullName);

    private static string? GetCustomName(ISymbol symbol)
    {
        var attr = symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == EraNameAttr);
        if (attr is not null && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }

        return null;
    }

    private static string DeriveDefaultExportName(string className, TargetKind kind)
    {
        string name = className;
        if (kind == TargetKind.Module)
        {
            if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
            {
                name = name.Substring(3);
            }

            if (name.EndsWith("Module", StringComparison.Ordinal) && name.Length > 6)
            {
                name = name.Substring(0, name.Length - 6);
            }
        }

        return name;
    }

    private static string ToEraMethodName(string csMethodName)
    {
        string name = csMethodName;
        if (name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5)
        {
            name = name.Substring(0, name.Length - 5);
        }

        return ToSnakeCase(name);
    }

    private static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        var sb = new StringBuilder(input.Length + 4);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    char prev = input[i - 1];
                    bool nextIsLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                    {
                        sb.Append('_');
                    }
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

    private static bool AreMethodSignatureTypesSupported(IMethodSymbol method)
    {
        foreach (var p in method.Parameters)
        {
            string full = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (full == "global::System.Threading.CancellationToken") continue;
            if (!IsScriptSupportedValueType(p.Type)) return false;
        }

        if (method.ReturnType.SpecialType == SpecialType.System_Void) return true;
        string retFull = method.ReturnType.ToDisplayString();
        if (retFull == "System.Threading.Tasks.Task" || retFull == "System.Threading.Tasks.ValueTask") return true;

        if (method.ReturnType is INamedTypeSymbol nt && nt.IsGenericType && nt.TypeArguments.Length == 1)
        {
            string orig = nt.OriginalDefinition.ToDisplayString();
            if (orig == "System.Threading.Tasks.Task<TResult>" || orig == "System.Threading.Tasks.ValueTask<TResult>")
            {
                return IsScriptSupportedValueType(nt.TypeArguments[0]);
            }
        }

        return IsScriptSupportedValueType(method.ReturnType);
    }

    private static bool IsScriptSupportedValueType(ITypeSymbol type)
    {
        ITypeSymbol core = type;
        if (type is INamedTypeSymbol nt &&
            nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nt.TypeArguments.Length == 1)
        {
            core = nt.TypeArguments[0];
        }

        string nonNull = core.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        return nonNull is "int" or "long" or "double" or "float" or "bool" or "string"
            or "Lua.LuaTable" or "Lua.LuaFunction" or "Lua.LuaValue";
    }

    private static ParamModel AnalyzeParam(IParameterSymbol p)
    {
        string fullType = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool isCt = fullType == "global::System.Threading.CancellationToken";
        bool isNullable = false;
        ITypeSymbol coreType = p.Type;

        if (p.Type is INamedTypeSymbol nt &&
            nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nt.TypeArguments.Length == 1)
        {
            isNullable = true;
            coreType = nt.TypeArguments[0];
        }
        else if (p.Type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            isNullable = true;
            coreType = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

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
        };
    }

    private static (bool IsAsync, bool ReturnsVoid, string UnwrappedType, string EraTypeExpr) AnalyzeReturnType(ITypeSymbol ret)
    {
        if (ret.SpecialType == SpecialType.System_Void)
        {
            return (false, true, "void", "global::EraScript.Semantics.EraType.Void");
        }

        string full = ret.ToDisplayString();
        if (full == "System.Threading.Tasks.Task" || full == "System.Threading.Tasks.ValueTask")
        {
            return (true, true, "void", "global::EraScript.Semantics.EraType.Void");
        }

        if (ret is INamedTypeSymbol nt && nt.IsGenericType && nt.TypeArguments.Length == 1)
        {
            string orig = nt.OriginalDefinition.ToDisplayString();
            if (orig == "System.Threading.Tasks.Task<TResult>" || orig == "System.Threading.Tasks.ValueTask<TResult>")
            {
                var inner = nt.TypeArguments[0];
                return (true, false, inner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), MapToEraTypeExpr(inner));
            }
        }

        return (false, false, ret.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), MapToEraTypeExpr(ret));
    }

    private static string MapToEraTypeExpr(ITypeSymbol type)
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
            "int" or "long" or "short" or "byte" => "global::EraScript.Semantics.EraType.Int",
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

    private static string FormatDefaultValue(IParameterSymbol p)
    {
        if (!p.HasExplicitDefaultValue || p.ExplicitDefaultValue is null) return "default!";
        return p.ExplicitDefaultValue switch
        {
            bool b => b ? "true" : "false",
            string s => SymbolDisplay.FormatLiteral(s, true),
            int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L",
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
            _ => "default!",
        };
    }

    private static void EmitTarget(SourceProductionContext spc, TargetModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.AppendLine($"namespace {model.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"{model.Modifiers} class {model.ClassName}");
        sb.AppendLine("{");

        if (model.Kind == TargetKind.Module || model.Kind == TargetKind.Global)
        {
            EmitInstallToLua(sb, model);
            sb.AppendLine();
            EmitRegisterToCatalog(sb, model);
        }
        else if (model.Kind == TargetKind.HostType)
        {
            EmitHostTypeCatalog(sb, model);
            sb.AppendLine();
            EmitHostTypeToLuaTable(sb, model);
        }

        sb.AppendLine("}");

        string hint = string.IsNullOrEmpty(model.Namespace)
            ? $"{model.ClassName}.EraBinding.g.cs"
            : $"{model.Namespace}.{model.ClassName}.EraBinding.g.cs";
        spc.AddSource(hint, sb.ToString());
    }

    private static void EmitInstallToLua(StringBuilder sb, TargetModel model)
    {
        bool allStatic = model.IsStaticClass || model.Methods.All(m => m.IsStatic);
        string staticKw = allStatic ? "static " : "";

        sb.AppendLine($"    public {staticKw}void InstallToLua(global::Lua.LuaState state)");
        sb.AppendLine("    {");

        string targetExpr = model.Kind == TargetKind.Module ? "tbl" : "state.Environment";
        if (model.Kind == TargetKind.Module)
        {
            sb.AppendLine("        var tbl = new global::Lua.LuaTable();");
        }

        foreach (var m in model.Methods)
        {
            EmitLuaFunctionAssignment(sb, targetExpr, m, isHostInstance: !m.IsStatic);
        }

        if (model.Kind == TargetKind.Module)
        {
            sb.AppendLine($"        state.Environment[{SymbolDisplay.FormatLiteral(model.ExportName, true)}] = tbl;");
        }

        sb.AppendLine("    }");
    }

    private static void EmitLuaFunctionAssignment(StringBuilder sb, string targetTable, MethodModel m, bool isHostInstance)
    {
        string asyncKw = m.IsAsync ? "async " : "";
        string ctParam = m.IsAsync || m.Parameters.Any(p => p.IsCancellationToken) ? "ct" : "_";
        sb.AppendLine($"        {targetTable}[{SymbolDisplay.FormatLiteral(m.ScriptName, true)}] = new global::Lua.LuaFunction({asyncKw}(ctx, {ctParam}) =>");
        sb.AppendLine("        {");

        var callArgs = new List<string>();
        int luaArgIdx = 0;

        foreach (var p in m.Parameters)
        {
            if (p.IsCancellationToken)
            {
                callArgs.Add("ct");
                continue;
            }

            string argVar = $"_a{luaArgIdx}";
            string readExpr = BuildLuaArgReadExpr(p, luaArgIdx);
            if (p.HasDefault)
            {
                sb.AppendLine($"            {p.CsType} {argVar} = ctx.HasArgument({luaArgIdx}) ? {readExpr} : {p.DefaultLiteral};");
            }
            else
            {
                sb.AppendLine($"            {p.CsType} {argVar} = {readExpr};");
            }

            callArgs.Add(argVar);
            luaArgIdx++;
        }

        string receiver = isHostInstance ? "this." : "";
        string invoke = $"{receiver}{m.CsName}({string.Join(", ", callArgs)})";

        if (m.IsAsync)
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            await {invoke};");
                sb.AppendLine("            return ctx.Return();");
            }
            else
            {
                sb.AppendLine($"            var _res = await {invoke};");
                sb.AppendLine("            return ctx.Return(_res);");
            }
        }
        else
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            {invoke};");
                sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
            }
            else
            {
                sb.AppendLine($"            var _res = {invoke};");
                sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return(_res));");
            }
        }

        sb.AppendLine("        });");
    }

    private static string BuildLuaArgReadExpr(ParamModel p, int index)
    {
        return p.UnderlyingType switch
        {
            "global::Lua.LuaValue" => $"ctx.GetArgument({index})",
            "global::Lua.LuaTable" => $"ctx.GetArgument<global::Lua.LuaTable>({index})",
            "global::Lua.LuaFunction" => $"ctx.GetArgument<global::Lua.LuaFunction>({index})",
            "int" => $"(int)ctx.GetArgument<double>({index})",
            "long" => $"(long)ctx.GetArgument<double>({index})",
            "float" => $"(float)ctx.GetArgument<double>({index})",
            "double" => $"ctx.GetArgument<double>({index})",
            "bool" => $"ctx.GetArgument<bool>({index})",
            "string" => $"ctx.GetArgument<string>({index})",
            _ => $"ctx.GetArgument<{p.UnderlyingType}>({index})",
        };
    }

    private static void EmitRegisterToCatalog(StringBuilder sb, TargetModel model)
    {
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");

        if (model.Kind == TargetKind.Module)
        {
            sb.AppendLine("        var members = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Semantics.EraType>(global::System.StringComparer.Ordinal)");
            sb.AppendLine("        {");
            foreach (var m in model.Methods)
            {
                sb.AppendLine($"            [{SymbolDisplay.FormatLiteral(m.ScriptName, true)}] = {BuildFunctionTypeExpr(m)},");
            }

            sb.AppendLine("        };");
            sb.AppendLine($"        catalog.RegisterGlobal({SymbolDisplay.FormatLiteral(model.ExportName, true)}, new global::EraScript.Semantics.HostObjectType({SymbolDisplay.FormatLiteral(model.ExportName, true)}, members));");
        }
        else
        {
            foreach (var m in model.Methods)
            {
                sb.AppendLine($"        catalog.RegisterGlobal({SymbolDisplay.FormatLiteral(m.ScriptName, true)}, {BuildFunctionTypeExpr(m)});");
            }
        }

        sb.AppendLine("    }");
    }

    private static void EmitHostTypeCatalog(StringBuilder sb, TargetModel model)
    {
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");
        sb.AppendLine("        var members = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Semantics.EraType>(global::System.StringComparer.Ordinal)");
        sb.AppendLine("        {");
        foreach (var p in model.Properties)
        {
            sb.AppendLine($"            [{SymbolDisplay.FormatLiteral(p.ScriptName, true)}] = {p.EraTypeExpr},");
        }

        foreach (var m in model.Methods)
        {
            sb.AppendLine($"            [{SymbolDisplay.FormatLiteral(m.ScriptName, true)}] = {BuildFunctionTypeExpr(m)},");
        }

        sb.AppendLine("        };");
        string isChara = model.IsCharacter ? "true" : "false";
        string exprArg = model.IsCharacter ? "catalog.DefaultExpressions" : "null";
        sb.AppendLine($"        catalog.RegisterType({SymbolDisplay.FormatLiteral(model.ExportName, true)}, new global::EraScript.Semantics.HostObjectType({SymbolDisplay.FormatLiteral(model.ExportName, true)}, members, IsCharacter: {isChara}, AllowedExpressions: {exprArg}));");
        sb.AppendLine("    }");
    }

    private static void EmitHostTypeToLuaTable(StringBuilder sb, TargetModel model)
    {
        if (model.IsStaticClass) return;

        sb.AppendLine("    public global::Lua.LuaTable ToLuaTable()");
        sb.AppendLine("    {");
        sb.AppendLine("        var tbl = new global::Lua.LuaTable();");
        foreach (var p in model.Properties)
        {
            sb.AppendLine($"        tbl[{SymbolDisplay.FormatLiteral(p.ScriptName, true)}] = this.{p.CsName};");
        }

        foreach (var m in model.Methods)
        {
            EmitLuaFunctionAssignment(sb, "tbl", m, isHostInstance: !m.IsStatic);
        }

        sb.AppendLine("        return tbl;");
        sb.AppendLine("    }");
    }

    private static string BuildFunctionTypeExpr(MethodModel m)
    {
        var ps = m.Parameters
            .Where(p => !p.IsCancellationToken)
            .Select(p => $"({SymbolDisplay.FormatLiteral(p.Name, true)}, {p.EraTypeExpr}, {(p.HasDefault ? "true" : "false")})");
        return $"new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] {{ {string.Join(", ", ps)} }}, {m.EraReturnTypeExpr})";
    }
}
