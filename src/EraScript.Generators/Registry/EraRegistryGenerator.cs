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
    private sealed record Registry(string Namespace, string Name, bool Lua, bool Lsp);
    private sealed record Selection(Registry Root, string? Group, bool BuiltInOnly, Location Site);
    private sealed record Member(string Type, string Kind, bool Install, bool LuaInstance, bool BackendInstance, bool IsPublic);
    private sealed record Candidate(Member Target, bool BuiltIn, EquatableList<string> Groups, EquatableList<string> Exports);
    private sealed record Conflict(string Export, string Previous, string Current);
    private sealed record RegistryPlan(Registry Root, EquatableList<Member> Members,
        EquatableList<Conflict> Conflicts, Location? DiagnosticSite);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var roots = context.SyntaxProvider.ForAttributeWithMetadataName(Prefix + "RegistryAttribute",
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) =>
            {
                var type = (INamedTypeSymbol)ctx.TargetSymbol;
                if (!type.IsStatic || type.ContainingType is not null || type.IsGenericType || !IsPartial(type)) return null;
                var compilation = ctx.SemanticModel.Compilation;
                var registry = new Registry(type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(),
                    type.Name,
                    compilation.GetTypeByMetadataName("Lua.LuaState") is not null,
                    compilation.GetTypeByMetadataName("EraScript.Lsp.Services.EraLspWorkspace") is not null);
                return new Selection(registry, FirstString(ctx.Attributes[0]), NamedBool(ctx.Attributes[0], "BuiltInOnly", false),
                    ((ClassDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation());
            }).Where(static root => root is not null);

        var members = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is TypeDeclarationSyntax { AttributeLists.Count: > 0 },
            static (ctx, token) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, token) is INamedTypeSymbol type
                ? Describe(type) : null).Where(static m => m is not null).Select(static (m, _) => m!);
        var plans = roots.Combine(members.Collect())
            .Select(static (pair, _) => SelectMembers(pair.Left!, pair.Right));
        context.RegisterSourceOutput(plans, static (spc, plan) => Emit(spc, plan));
    }

    private static Candidate? Describe(INamedTypeSymbol type)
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
            exports.Add("config:" + ConfigKind(type, attr));
            foreach (var alias in Aliases(attr)) exports.Add("config:" + alias);
        }
        else if (kind == "EraKojoHookAttribute")
        {
            var (canonical, directive) = HookNames(type, attr);
            exports.Add("hook:" + canonical);
            exports.Add("@" + directive.ToUpperInvariant());
            foreach (var alias in Aliases(attr)) exports.Add("@" + alias.ToUpperInvariant());
        }
        else if (kind == "EraModuleAttribute")
            exports.Add("global:" + (explicitName ?? DeriveDefaultExportName(type.Name, true)));
        else if (kind == "EraHostTypeAttribute")
            exports.Add("type:" + (explicitName ?? type.Name));
        bool kojo = kind == "EraKojoLibraryAttribute";
        bool install = kind is "EraGlobalAttribute" or "EraModuleAttribute" || kojo && !NamedBool(attr, "SchemaOnly", false);
        bool luaInstance = false, backendInstance = false, any = false;
        if (install || kojo)
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (!IsExportCandidate(method) || !kojo && !AreMethodSignatureTypesSupported(method)) continue;
                any = true;
                var command = kojo ? FindAttribute(method, "KojoCommand") : null;
                var export = CommandExport(method, command);
                if (kind == "EraGlobalAttribute" || kojo && export.RegisterGlobal)
                    exports.Add("global:" + export.Function);
                if (kojo && export.Directive is not null)
                {
                    exports.Add("@" + export.Directive.ToUpperInvariant());
                    foreach (var alias in Aliases(command)) exports.Add("@" + alias.ToUpperInvariant());
                }
                if (method.IsStatic) continue;
                luaInstance = true;
                if (AnalyzeMethod(method, method.Name).IsBackendAgnostic) backendInstance = true;
            }
        }
        var target = new Member(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), kind,
            install && (!kojo || any), luaInstance, backendInstance, type.DeclaredAccessibility == Accessibility.Public);
        return new Candidate(target, NamedBool(attr, "BuiltIn", false), groups, exports);
    }

    private static RegistryPlan SelectMembers(Selection selection, IEnumerable<Candidate> candidates)
    {
        var selected = candidates.Where(m => (!selection.BuiltInOnly || m.BuiltIn) &&
            (selection.Group is null || m.Groups.Contains(selection.Group))).Distinct();
        // 内置目录保留声明次序，宿主实例参数按完整类型名稳定排序。
        if (!selection.BuiltInOnly) selected = selected.OrderBy(m => m.Target.Type, StringComparer.Ordinal);

        var members = new EquatableList<Member>();
        var conflicts = new EquatableList<Conflict>();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in selected)
        {
            var member = candidate.Target;
            members.Add(member);
            foreach (var name in candidate.Exports)
            {
                if (owners.TryGetValue(name, out string? previous) && previous != member.Type)
                    conflicts.Add(new Conflict(name, previous, member.Type));
                owners[name] = member.Type;
            }
        }

        // 仅发生冲突时需要语法树位置。普通编辑即使与注册表同文件，也能复用相同的输出。
        return new RegistryPlan(selection.Root, members, conflicts, conflicts.Count == 0 ? null : selection.Site);
    }

    private static void Emit(SourceProductionContext context, RegistryPlan plan)
    {
        var (root, members, conflicts, site) = plan;
        foreach (var (name, previous, current) in conflicts)
        {
            var rule = name.StartsWith("@", StringComparison.Ordinal) || name.StartsWith("hook:", StringComparison.Ordinal)
                ? EraDiagnosticsGenerator.Directive : EraDiagnosticsGenerator.Duplicate;
            context.ReportDiagnostic(Diagnostic.Create(rule, site, $"{name} ({previous}, {current})"));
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
