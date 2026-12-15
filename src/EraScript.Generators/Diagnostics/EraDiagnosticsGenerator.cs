using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static EraScript.Generators.GeneratorSymbols;

namespace EraScript.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class EraDiagnosticsGenerator : IIncrementalGenerator
{
    private static DiagnosticDescriptor Rule(string id, string title, string message) =>
        new(id, title, message, "EraScript", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Partial = Rule("ERAGEN001", "缺少 partial", "请将 '{0}' 声明为 partial");
    private static readonly DiagnosticDescriptor Unsupported = Rule("ERAGEN002", "不支持的声明", "无法生成 '{0}' 的绑定，请检查类型或使用 [EraIgnore]");
    internal static readonly DiagnosticDescriptor Duplicate = Rule("ERAGEN003", "导出名重复", "脚本名称 '{0}' 已被其他成员导出，请用 [EraName] 区分");
    private static readonly DiagnosticDescriptor ByRef = Rule("ERAGEN004", "不支持引用参数", "脚本无法传递引用参数 '{0}'");
    private static readonly DiagnosticDescriptor Field = Rule("ERAGEN005", "配置字段冲突", "配置字段或别名 '{0}' 重复");
    private static readonly DiagnosticDescriptor Construction = Rule("ERAGEN006", "无法构造对象", "无法为 '{0}' 找到参数可映射的公共构造函数");
    internal static readonly DiagnosticDescriptor Directive = Rule("ERAGEN007", "口上指令重复", "口上指令或别名 '{0}' 重复");
    private static readonly DiagnosticDescriptor Formatter = Rule("ERAGEN008", "不支持的序列化形状", "无法为 '{0}' 生成格式化器，请使用受支持的集合或 [EraIgnore]");
    private static readonly DiagnosticDescriptor Constraint = Rule("ERAGEN009", "配置约束无效", "配置字段 '{0}' 的约束无效。{1}");

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        foreach (var kind in new[] { "Global", "Module", "HostType", "Config", "Serializable", "KojoHook", "KojoLibrary", "Registry" })
        {
            var entries = context.SyntaxProvider.ForAttributeWithMetadataName(Prefix + kind + "Attribute",
                static (node, _) => node is TypeDeclarationSyntax, (ctx, _) => Check((INamedTypeSymbol)ctx.TargetSymbol, kind));
            context.RegisterSourceOutput(entries, static (spc, diagnostics) =>
            {
                foreach (var diagnostic in diagnostics) spc.ReportDiagnostic(diagnostic);
            });
        }
    }

    private static ImmutableArray<Diagnostic> Check(INamedTypeSymbol type, string kind)
    {
        var errors = ImmutableArray.CreateBuilder<Diagnostic>();
        void Report(DiagnosticDescriptor rule, ISymbol symbol, string? name = null) =>
            errors.Add(Diagnostic.Create(rule, symbol.Locations.FirstOrDefault(l => l.IsInSource), name ?? symbol.Name));

        if (kind != "Serializable" && !IsPartial(type)) Report(Partial, type);
        if (type.ContainingType is not null || type.IsGenericType || kind == "Registry" && !type.IsStatic ||
            kind is "Config" or "Serializable" && type.IsAbstract) Report(Unsupported, type);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var directives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var properties = type.GetMembers().OfType<IPropertySymbol>().Where(p =>
            !p.IsIndexer && !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && FindAttribute(p, "Ignore") is null).ToArray();
        if (kind == "Serializable" && SerializationConstructor(type) is null)
            Report(Construction, type);

        if (kind is "Config" or "HostType" or "Serializable")
        {
            foreach (var p in properties)
            {
                if (kind == "Config" && p.SetMethod?.IsInitOnly == true) Report(Unsupported, p);
                if (kind == "Config")
                    EraConfigGenerator.CheckRules(p, (attr, reason) => errors.Add(Diagnostic.Create(Constraint,
                        attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? p.Locations.FirstOrDefault(),
                        p.Name, reason)));
                if (kind == "Config" && FindAttribute(p, "ConfigKey") is not null) continue;
                string name = FirstString(FindAttribute(p, "Name")) ?? ToSnakeCase(p.Name);
                if (!names.Add(name)) Report(kind == "Config" ? Field : Duplicate, p, name);
                if (kind == "Config")
                    foreach (var alias in Aliases(FindAttribute(p, "ConfigField")))
                        if (!names.Add(alias)) Report(Field, p, alias);
                if (kind == "Serializable" && (p.Type is IArrayTypeSymbol { Rank: > 1 } || p.Type.IsRefLikeType))
                    Report(Formatter, p);
            }
        }

        if (kind is "Global" or "Module" or "HostType" or "KojoLibrary")
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.IsImplicitlyDeclared || method.MethodKind != MethodKind.Ordinary ||
                    method.DeclaredAccessibility != Accessibility.Public || MethodAnalyzer.SkippedMethodNames.Contains(method.Name)
                    || FindAttribute(method, "Ignore") is not null) continue;
                if (method.Parameters.FirstOrDefault(p => p.RefKind != RefKind.None) is { } byRef)
                {
                    Report(ByRef, byRef);
                    continue;
                }
                if (method.IsGenericMethod || (kind != "KojoLibrary" && !MethodAnalyzer.AreMethodSignatureTypesSupported(method)))
                {
                    Report(Unsupported, method);
                    continue;
                }
                var cmd = kind == "KojoLibrary" ? FindAttribute(method, "KojoCommand") : null;
                string name = NamedString(cmd, "FunctionName") ?? FirstString(FindAttribute(method, "Name")) ?? ToEraMethodName(method.Name);
                if (!names.Add(name)) Report(Duplicate, method, name);
                if (kind != "KojoLibrary" || cmd?.NamedArguments.Any(k => k.Key == "ExposeDirective" && k.Value.Value is false) == true) continue;
                foreach (var directive in Aliases(cmd).Prepend(FirstString(cmd) ?? name.ToUpperInvariant()))
                    if (!directives.Add(directive)) Report(Directive, method, directive);
            }
        }
        return errors.ToImmutable();
    }
}
