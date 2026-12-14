using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static EraScript.Generators.GeneratorSymbols;
using static EraScript.Generators.MethodAnalyzer;

namespace EraScript.Generators;

/// <summary>只聚合当前编译中的显式声明，不扫描引用程序集或自动安装宿主能力。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraRegistryGenerator : IIncrementalGenerator
{
    private sealed record Registry(string Namespace, string Name, string? Group, bool BuiltInOnly, bool Lua, bool Lsp, Location Site);
    private sealed record Member(string Type, string Kind, bool BuiltIn, EquatableList<string> Groups,
        bool Install, bool LuaInstance, bool BackendInstance, bool IsPublic, EquatableList<string> Exports);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var roots = context.SyntaxProvider.ForAttributeWithMetadataName(Prefix + "RegistryAttribute",
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) =>
            {
                var type = (INamedTypeSymbol)ctx.TargetSymbol;
                if (!type.IsStatic || type.ContainingType is not null || type.IsGenericType || !IsPartial(type)) return null;
                var compilation = ctx.SemanticModel.Compilation;
                return new Registry(type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(),
                    type.Name, FirstString(ctx.Attributes[0]), Option(ctx.Attributes[0], "BuiltInOnly"),
                    compilation.GetTypeByMetadataName("Lua.LuaState") is not null,
                    compilation.GetTypeByMetadataName("EraScript.Lsp.Services.EraLspWorkspace") is not null,
                    ((ClassDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation());
            }).Where(static root => root is not null);

        var members = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is TypeDeclarationSyntax { AttributeLists.Count: > 0 },
            static (ctx, token) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, token) is INamedTypeSymbol type
                ? Describe(type) : null).Where(static m => m is not null).Select(static (m, _) => m!);
        context.RegisterSourceOutput(roots.Combine(members.Collect()), static (spc, pair) =>
        {
            var root = pair.Left!;
            var selected = pair.Right.Distinct().Where(m => (!root.BuiltInOnly || m.BuiltIn) &&
                (root.Group is null || m.Groups.Contains(root.Group)));
            // 内置目录按源码声明顺序保留补全次序。下游的实例参数按完整类型名稳定排序。
            Emit(spc, root, (root.BuiltInOnly ? selected : selected.OrderBy(m => m.Type, StringComparer.Ordinal)).ToArray());
        });
    }

    private static bool Option(AttributeData attr, string key) =>
        attr.NamedArguments.Any(p => p.Key == key && p.Value.Value is true);

    private static Member? Describe(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null || type.IsGenericType || type.IsValueType) return null;
        var attr = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() is
            Prefix + "ConfigAttribute" or Prefix + "KojoHookAttribute" or Prefix + "KojoLibraryAttribute"
            or Prefix + "GlobalAttribute" or Prefix + "HostTypeAttribute" or Prefix + "ModuleAttribute");
        if (attr is null || !IsPartial(type)) return null;
        var groups = new EquatableList<string>();
        foreach (var group in type.GetAttributes())
            if (group.AttributeClass?.ToDisplayString() == Prefix + "RegistryGroupAttribute" && FirstString(group) is { } name)
                groups.Add(name);
        string kind = attr.AttributeClass!.Name;
        var exports = new EquatableList<string>();
        string? explicitName = FirstString(attr);
        if (kind == "EraConfigAttribute")
        {
            exports.Add("config:" + (explicitName ?? DeriveConfigKind(type.Name)));
            foreach (var alias in Aliases(attr)) exports.Add("config:" + alias);
        }
        else if (kind == "EraKojoHookAttribute")
        {
            string canonical = NamedString(attr, "CanonicalName") ?? DeriveHookCanonicalName(type.Name);
            exports.Add("hook:" + canonical);
            exports.Add("@" + (explicitName ?? ToSnakeCase(canonical)).ToUpperInvariant());
            foreach (var alias in Aliases(attr)) exports.Add("@" + alias.ToUpperInvariant());
        }
        else if (kind == "EraModuleAttribute")
            exports.Add("global:" + (explicitName ?? DeriveDefaultExportName(type.Name, true)));
        else if (kind == "EraHostTypeAttribute")
            exports.Add("type:" + (explicitName ?? type.Name));
        bool kojo = kind == "EraKojoLibraryAttribute";
        bool install = kind is "EraGlobalAttribute" or "EraModuleAttribute" || kojo && !Option(attr, "SchemaOnly");
        bool luaInstance = false, backendInstance = false, any = false;
        if (install || kojo)
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (!IsExportCandidate(method) || !kojo && !AreMethodSignatureTypesSupported(method)) continue;
                any = true;
                var command = kojo ? FindAttribute(method, "KojoCommand") : null;
                string name = NamedString(command, "FunctionName") ?? FirstString(FindAttribute(method, "Name")) ?? ToEraMethodName(method.Name);
                if (kind == "EraGlobalAttribute" || kojo && command?.NamedArguments.Any(k => k.Key == "RegisterGlobal" && k.Value.Value is false) != true)
                    exports.Add("global:" + name);
                if (kojo && command?.NamedArguments.Any(k => k.Key == "ExposeDirective" && k.Value.Value is false) != true)
                {
                    exports.Add("@" + (FirstString(command) ?? name).ToUpperInvariant());
                    foreach (var alias in Aliases(command)) exports.Add("@" + alias.ToUpperInvariant());
                }
                if (method.IsStatic) continue;
                luaInstance = true;
                if (AnalyzeMethod(method, method.Name).IsBackendAgnostic) backendInstance = true;
            }
        }
        return new Member(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), kind, Option(attr, "BuiltIn"),
            groups, install && (!kojo || any), luaInstance, backendInstance, type.DeclaredAccessibility == Accessibility.Public, exports);
    }

    private static void Emit(SourceProductionContext context, Registry root, Member[] members)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            foreach (var name in member.Exports)
            {
                if (owners.TryGetValue(name, out string? previous) && previous != member.Type)
                {
                    var rule = name.StartsWith("@", StringComparison.Ordinal) || name.StartsWith("hook:", StringComparison.Ordinal)
                        ? EraDiagnosticsGenerator.Directive : EraDiagnosticsGenerator.Duplicate;
                    context.ReportDiagnostic(Diagnostic.Create(rule, root.Site, $"{name} ({previous}, {member.Type})"));
                }
                owners[name] = member.Type;
            }
        }

        var sb = new StringBuilder("// <auto-generated />\n#nullable enable\n");
        if (root.Namespace.Length != 0) sb.AppendLine($"namespace {root.Namespace};");
        sb.AppendLine($"static partial class {root.Name}");
        sb.AppendLine("{");
        void DescribeList(string kind, string descriptor, string property, string source)
        {
            sb.AppendLine($"    public static global::System.Collections.Generic.IReadOnlyList<global::EraScript.{descriptor}> {property} {{ get; }} = new global::EraScript.{descriptor}[]");
            sb.AppendLine("    {");
            foreach (var member in members.Where(m => m.Kind == kind))
                sb.AppendLine($"        {member.Type}.{source},");
            sb.AppendLine("    };");
        }
        DescribeList("EraConfigAttribute", "Config.EraConfigKindDescriptor", "AllDescriptors", "ConfigDescriptor");
        DescribeList("EraKojoHookAttribute", "Kojo.EraKojoHookDescriptor", "AllHooks", "HookDescriptor");
        DescribeList("EraKojoLibraryAttribute", "Kojo.EraKojoLibraryDescriptor", "AllLibraries", "KojoDescriptor");
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");
        foreach (var member in members) sb.AppendLine($"        {member.Type}.RegisterToCatalog(catalog);");
        sb.AppendLine("    }");

        if (root.Lsp)
            sb.AppendLine("    public static void ConfigureLsp(global::EraScript.Lsp.Services.EraLspWorkspace workspace) => workspace.ConfigureCatalog += RegisterToCatalog;");

        void Install(bool lua)
        {
            string target = lua ? "global::Lua.LuaState" : "global::EraScript.Runtime.Abstractions.IEraLuaBackend";
            string method = lua ? "InstallToLua" : "InstallToBackend";
            var parameters = new List<string> { target + " target" };
            var calls = new List<string>();
            bool isPublic = true;
            foreach (var member in members.Where(m => m.Install))
            {
                string receiver = member.Type;
                if (lua ? member.LuaInstance : member.BackendInstance)
                {
                    isPublic &= member.IsPublic;
                    receiver = "instance" + parameters.Count;
                    parameters.Add(member.Type + " " + receiver);
                }
                calls.Add($"        {receiver}.{method}(target);");
            }
            sb.AppendLine($"    {(isPublic ? "public" : "internal")} static void {method}({string.Join(", ", parameters)})");
            sb.AppendLine("    {");
            foreach (string call in calls) sb.AppendLine(call);
            sb.AppendLine("    }");
        }
        Install(false);
        if (root.Lua) Install(true);
        sb.AppendLine("}");
        context.AddSource($"{root.Namespace}.{root.Name}.EraRegistry.g.cs".TrimStart('.'), sb.ToString());
    }
}
