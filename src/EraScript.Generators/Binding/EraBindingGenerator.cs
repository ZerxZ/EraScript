using static EraScript.Generators.MethodAnalyzer;
using static EraScript.Generators.BindingEmitter;
using static EraScript.Generators.GeneratorSymbols;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// EraScript 零反射增量源生成器：
/// 扫描 <c>[EraModule]</c>、<c>[EraGlobal]</c> 与 <c>[EraHostType]</c>（同时支持 <c>class</c> 与 <c>record</c>），
/// 默认自动导出全部 <c>public</c> 成员并将 C# PascalCase（含 <c>Async</c> 后缀）自动转为 <c>.ers</c> 的 <c>snake_case</c>，
/// 同时生成跨后端的 <c>InstallToBackend(IEraLuaBackend)</c> / <c>ToBackendTable(IEraLuaBackend)</c>（含双向写回代理元表）
/// 与兼容 <c>LuaCSharp</c> 的 <c>InstallToLua(LuaState)</c> / <c>ToLuaTable()</c> 及 <c>RegisterToCatalog(HostTypeCatalog)</c>。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraBindingGenerator : IIncrementalGenerator
{
    private const string EraModuleAttr = "EraScript.Attributes.EraModuleAttribute";
    private const string EraGlobalAttr = "EraScript.Attributes.EraGlobalAttribute";
    private const string EraHostTypeAttr = "EraScript.Attributes.EraHostTypeAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var modules = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraModuleAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.Module))
            .Where(static m => m is not null);

        var globals = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraGlobalAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.Global))
            .Where(static m => m is not null);

        var hostTypes = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraHostTypeAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx, TargetKind.HostType))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(modules, static (spc, model) => EmitTarget(spc, model!));
        context.RegisterSourceOutput(globals, static (spc, model) => EmitTarget(spc, model!));
        context.RegisterSourceOutput(hostTypes, static (spc, model) => EmitTarget(spc, model!));
    }

    private enum TargetKind { Module, Global, HostType }

    private sealed record PropertyModel
    {
        public string CsName = "";
        public string ScriptName = "";
        public string CsType = "";
        public string UnderlyingType = "";
        public bool IsNullable;
        public bool CanWrite;
        public bool IsBackendAgnostic = true;
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
    }

    private sealed record TargetModel
    {
        public TargetKind Kind;
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public string TypeKeyword = "class";
        public bool IsStaticClass;
        public bool HasLuaCSharp;
        public string ExportName = "";
        public bool IsCharacter;
        public EquatableList<MethodModel> Methods = new();
        public EquatableList<PropertyModel> Properties = new();
    }

    private static TargetModel? ExtractTarget(GeneratorAttributeSyntaxContext ctx, TargetKind kind)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not TypeDeclarationSyntax typeDecl) return null;
        if (typeSym.IsValueType || typeSym.IsGenericType || typeSym.ContainingType is not null || !GeneratorSymbols.IsPartial(typeSym)) return null;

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

        string exportName = explicitName ?? DeriveDefaultExportName(typeSym.Name, kind == TargetKind.Module);

        string ns = typeSym.ContainingNamespace.IsGlobalNamespace
            ? ""
            : typeSym.ContainingNamespace.ToDisplayString();

        bool hasLuaCSharp = ctx.SemanticModel.Compilation.GetTypeByMetadataName("Lua.LuaState") is not null;

        var model = new TargetModel
        {
            Kind = kind,
            Namespace = ns,
            ClassName = typeSym.Name,
            Modifiers = typeDecl.Modifiers.ToString(),
            TypeKeyword = typeDecl is RecordDeclarationSyntax ? "record" : "class",
            IsStaticClass = typeSym.IsStatic,
            HasLuaCSharp = hasLuaCSharp,
            ExportName = exportName,
            IsCharacter = isCharacter,
        };

        foreach (var member in typeSym.GetMembers())
        {
            if (member.DeclaredAccessibility != Accessibility.Public) continue;
            if (member.IsImplicitlyDeclared) continue;
            if (HasAttribute(member, EraIgnoreAttr)) continue;

            if (member is IMethodSymbol method && IsExportCandidate(method))
            {
                if (!AreMethodSignatureTypesSupported(method)) continue;

                string scriptName = FirstString(FindAttribute(member, "Name")) ?? ToEraMethodName(method.Name);
                var mm = AnalyzeMethod(method, scriptName);
                model.Methods.Add(mm);
            }
            else if (kind == TargetKind.HostType &&
                     member is IPropertySymbol prop &&
                     !prop.IsIndexer &&
                     prop.GetMethod is not null &&
                     !prop.IsStatic &&
                     IsScriptSupportedValueType(prop.Type))
            {
                string scriptName = FirstString(FindAttribute(member, "Name")) ?? ToSnakeCase(prop.Name);
                var (underlying, isNullable) = UnwrapNullableType(prop.Type);
                bool canWrite = prop.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
                model.Properties.Add(new PropertyModel
                {
                    CsName = prop.Name,
                    ScriptName = scriptName,
                    CsType = prop.Type.ToDisplayString(NullableFormat),
                    UnderlyingType = underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    IsNullable = isNullable,
                    CanWrite = canWrite,
                    IsBackendAgnostic = IsBackendAgnosticValueType(prop.Type),
                    EraTypeExpr = MapToEraTypeExpr(prop.Type),
                });
            }
        }

        return model;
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

        sb.AppendLine($"{model.Modifiers} {model.TypeKeyword} {model.ClassName}");
        sb.AppendLine("{");

        if (model.Kind == TargetKind.Module || model.Kind == TargetKind.Global)
        {
            if (model.HasLuaCSharp)
            {
                EmitInstallToLua(sb, model);
                sb.AppendLine();
            }

            EmitInstallToBackend(sb, model);
            sb.AppendLine();
            EmitRegisterToCatalog(sb, model);
        }
        else if (model.Kind == TargetKind.HostType)
        {
            EmitHostTypeCatalog(sb, model);
            if (!model.IsStaticClass)
            {
                if (model.HasLuaCSharp)
                {
                    sb.AppendLine();
                    EmitHostTypeToLuaTable(sb, model);
                }

                sb.AppendLine();
                EmitHostTypeToBackendTable(sb, model);
            }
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

    private static void EmitInstallToBackend(StringBuilder sb, TargetModel model)
    {
        var agnosticMethods = model.Methods.Where(m => m.IsBackendAgnostic).ToList();
        bool allStatic = model.IsStaticClass || agnosticMethods.All(m => m.IsStatic);
        string staticKw = allStatic ? "static " : "";

        sb.AppendLine($"    public {staticKw}void InstallToBackend(global::EraScript.Runtime.Abstractions.IEraLuaBackend backend)");
        sb.AppendLine("    {");

        if (model.Kind == TargetKind.Module)
        {
            sb.AppendLine("        var tbl = backend.CreateTable();");
            foreach (var m in agnosticMethods)
            {
                EmitBackendCallbackRegistration(sb, "tbl", m, isGlobal: false, isHostInstance: !m.IsStatic);
            }

            sb.AppendLine($"        backend.SetGlobal({SymbolDisplay.FormatLiteral(model.ExportName, true)}, tbl);");
        }
        else
        {
            foreach (var m in agnosticMethods)
            {
                EmitBackendCallbackRegistration(sb, "", m, isGlobal: true, isHostInstance: !m.IsStatic);
            }
        }

        sb.AppendLine("    }");
    }

    private static string BuildLuaValueConvertExpr(PropertyModel p, string valExpr)
    {
        string inner = p.UnderlyingType switch
        {
            "global::Lua.LuaValue" => valExpr,
            "global::Lua.LuaTable" => $"{valExpr}.Read<global::Lua.LuaTable>()",
            "global::Lua.LuaFunction" => $"{valExpr}.Read<global::Lua.LuaFunction>()",
            "uint" or "ushort" => $"checked(({p.UnderlyingType}){valExpr}.Read<double>())",
            "int" => $"(int){valExpr}.Read<double>()",
            "long" => $"(long){valExpr}.Read<double>()",
            "float" => $"(float){valExpr}.Read<double>()",
            "double" => $"{valExpr}.Read<double>()",
            "bool" => $"{valExpr}.Read<bool>()",
            "string" => $"{valExpr}.Read<string>()",
            _ => $"{valExpr}.Read<{p.UnderlyingType}>()",
        };

        return p.IsNullable
            ? $"({valExpr}.Type == global::Lua.LuaValueType.Nil ? ({p.CsType})default : ({p.CsType}){inner})"
            : inner;
    }

    private static string BuildLuaReturnExpr(PropertyModel p)
    {
        if (p.IsNullable && p.UnderlyingType is "int" or "uint" or "ushort" or "long" or "float" or "double" or "bool")
        {
            return $"this.{p.CsName}.HasValue ? (global::Lua.LuaValue)this.{p.CsName}.Value : global::Lua.LuaValue.Nil";
        }

        if (p.IsNullable)
        {
            return $"this.{p.CsName} is not null ? (global::Lua.LuaValue)this.{p.CsName} : global::Lua.LuaValue.Nil";
        }

        return $"(global::Lua.LuaValue)this.{p.CsName}";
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
        sb.AppendLine("    public global::Lua.LuaTable ToLuaTable()");
        sb.AppendLine("    {");
        sb.AppendLine("        var tbl = new global::Lua.LuaTable();");

        foreach (var m in model.Methods)
        {
            EmitLuaFunctionAssignment(sb, "tbl", m, isHostInstance: !m.IsStatic);
        }

        if (model.Properties.Count > 0)
        {
            sb.AppendLine("        var mt = new global::Lua.LuaTable();");
            sb.AppendLine("        mt[\"__index\"] = new global::Lua.LuaFunction((ctx, _) =>");
            sb.AppendLine("        {");
            sb.AppendLine("            if (ctx.ArgumentCount > 1 && ctx.GetArgument(1).TryRead<string>(out var _key))");
            sb.AppendLine("            {");
            sb.AppendLine("                switch (_key)");
            sb.AppendLine("                {");
            foreach (var p in model.Properties)
            {
                sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return({BuildLuaReturnExpr(p)}));");
            }

            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return(global::Lua.LuaValue.Nil));");
            sb.AppendLine("        });");

            sb.AppendLine("        mt[\"__newindex\"] = new global::Lua.LuaFunction((ctx, _) =>");
            sb.AppendLine("        {");
            sb.AppendLine("            var _rawKey = ctx.ArgumentCount > 1 ? ctx.GetArgument(1) : global::Lua.LuaValue.Nil;");
            sb.AppendLine("            var _rawVal = ctx.ArgumentCount > 2 ? ctx.GetArgument(2) : global::Lua.LuaValue.Nil;");
            sb.AppendLine("            if (_rawKey.TryRead<string>(out var _key))");
            sb.AppendLine("            {");
            sb.AppendLine("                switch (_key)");
            sb.AppendLine("                {");
            foreach (var p in model.Properties)
            {
                if (p.CanWrite)
                {
                    sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: this.{p.CsName} = {BuildLuaValueConvertExpr(p, "_rawVal")}; return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
                }
                else
                {
                    sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
                }
            }

            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("            if (_rawKey.Type != global::Lua.LuaValueType.Nil) tbl[_rawKey] = _rawVal;");
            sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
            sb.AppendLine("        });");
            sb.AppendLine("        tbl.Metatable = mt;");
        }

        sb.AppendLine("        return tbl;");
        sb.AppendLine("    }");
    }

    private static void EmitHostTypeToBackendTable(StringBuilder sb, TargetModel model)
    {
        var agnosticMethods = model.Methods.Where(m => m.IsBackendAgnostic).ToList();
        var agnosticProps = model.Properties.Where(p => p.IsBackendAgnostic).ToList();

        sb.AppendLine("    public global::System.Object ToBackendTable(global::EraScript.Runtime.Abstractions.IEraLuaBackend backend)");
        sb.AppendLine("    {");
        sb.AppendLine("        var tbl = backend.CreateTable();");

        foreach (var m in agnosticMethods)
        {
            EmitBackendCallbackRegistration(sb, "tbl", m, isGlobal: false, isHostInstance: !m.IsStatic);
        }

        if (agnosticProps.Count > 0)
        {
            sb.AppendLine("        var _extras = new global::System.Collections.Generic.Dictionary<global::System.Object, global::System.Object?>();");
            sb.AppendLine("        var mt = backend.CreateTable();");
            sb.AppendLine("        backend.SetTableField(mt, \"__index\", (global::System.Func<global::System.Object?[], global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<global::System.Object?>>)((args, _) =>");
            sb.AppendLine("        {");
            sb.AppendLine("            if (args.Length > 1 && args[1] is string _key)");
            sb.AppendLine("            {");
            sb.AppendLine("                switch (_key)");
            sb.AppendLine("                {");
            foreach (var p in agnosticProps)
            {
                sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: return new global::System.Threading.Tasks.ValueTask<global::System.Object?>(this.{p.CsName});");
            }

            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("            if (args.Length > 1 && args[1] is not null && _extras.TryGetValue(args[1]!, out var _extra))");
            sb.AppendLine("            {");
            sb.AppendLine("                return new global::System.Threading.Tasks.ValueTask<global::System.Object?>(_extra);");
            sb.AppendLine("            }");
            sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
            sb.AppendLine("        }));");

            sb.AppendLine("        backend.SetTableField(mt, \"__newindex\", (global::System.Func<global::System.Object?[], global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<global::System.Object?>>)((args, _) =>");
            sb.AppendLine("        {");
            sb.AppendLine("            global::System.Object? _rawKey = args.Length > 1 ? args[1] : null;");
            sb.AppendLine("            global::System.Object? _rawVal = args.Length > 2 ? args[2] : null;");
            sb.AppendLine("            if (_rawKey is string _key)");
            sb.AppendLine("            {");
            sb.AppendLine("                switch (_key)");
            sb.AppendLine("                {");
            foreach (var p in agnosticProps)
            {
                if (p.CanWrite)
                {
                    string readExpr = BuildBackendValueReadExpr(p.UnderlyingType, "_rawVal");
                    string assignExpr = p.IsNullable
                        ? $"(_rawVal is null ? ({p.CsType})default : ({p.CsType}){readExpr})"
                        : readExpr;
                    sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: this.{p.CsName} = {assignExpr}; return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
                }
                else
                {
                    sb.AppendLine($"                    case {SymbolDisplay.FormatLiteral(p.ScriptName, true)}: return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
                }
            }

            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("            if (_rawKey is not null) _extras[_rawKey] = _rawVal;");
            sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
            sb.AppendLine("        }));");
            sb.AppendLine("        backend.SetMetatable(tbl, mt);");
        }

        sb.AppendLine("        return tbl;");
        sb.AppendLine("    }");
    }
}
