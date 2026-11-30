using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Workspace;

/// <summary>
/// 由 EraScript 源代码生成器产出的单个虚拟源码文件（默认置于 <c>generated/</c> 目录下）。
/// </summary>
public sealed record EraGeneratedSource(
    string GeneratorName,
    string VirtualPath,
    string Source,
    EraFileKind FileKind);

/// <summary>
/// EraScript 源代码生成器接口（纯 C# 零反射）：
/// 在 <see cref="EraWorkspace"/> 编译流水线解析完 <c>.erc</c> 与 <c>.ers</c> AST 后执行，
/// 可读取所有配置与类型声明并通过 <see cref="EraGeneratorContext.AddSource"/> 产出新的 <c>partial class</c> / 常量 / 胶水代码。
/// </summary>
public interface IEraSourceGenerator
{
    string Name { get; }
    void Execute(EraGeneratorContext context);
}

/// <summary>
/// 异步 EraScript 源代码生成器接口（供 <c>build.ers</c> 脚本内 <c>generator("...") / on_generate(ctx => ...)</c> 回调使用）。
/// </summary>
public interface IAsyncEraSourceGenerator
{
    string Name { get; }
    ValueTask ExecuteAsync(EraGeneratorContext context, CancellationToken ct = default);
}

/// <summary>
/// 源代码生成器执行上下文：提供只读 AST 查询（<c>.erc</c> 配置、<c>class</c>/<c>record</c>/<c>interface</c>/<c>enum</c>/<c>function</c>）
/// 以及源码产出与诊断上报 API。
/// </summary>
public sealed class EraGeneratorContext
{
    private readonly List<EraGeneratedSource> _generatedSources = [];
    private readonly List<EraDiagnostic> _diagnostics = [];
    private string _currentGeneratorName = "generator";

    public string WorkspaceName { get; }
    public IReadOnlyDictionary<string, object?> ComptimeDefines { get; }
    public IReadOnlyList<EraScriptFile> SyntaxTrees { get; }

    public IReadOnlyList<EraGeneratedSource> GeneratedSources => _generatedSources;
    public IReadOnlyList<EraDiagnostic> Diagnostics => _diagnostics;

    public EraGeneratorContext(
        string workspaceName,
        IReadOnlyDictionary<string, object?> comptimeDefines,
        IReadOnlyList<EraScriptFile> syntaxTrees)
    {
        WorkspaceName = workspaceName;
        ComptimeDefines = comptimeDefines;
        SyntaxTrees = syntaxTrees;
    }

    internal void SetCurrentGenerator(string name) => _currentGeneratorName = name;

    public IEnumerable<(string FilePath, ConfigDecl Config)> GetConfigs(string? kind = null)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is ConfigDecl cfg &&
                    (string.IsNullOrEmpty(kind) || cfg.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)))
                {
                    yield return (file.FilePath, cfg);
                }
            }
        }
    }

    public IEnumerable<(string FilePath, ClassDecl Class)> GetClasses(string? attributeName = null, bool onlyPartial = false)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is not ClassDecl cls) continue;
                if (onlyPartial && !cls.IsPartial) continue;
                if (!string.IsNullOrEmpty(attributeName) &&
                    !cls.Attributes.Any(a => a.Name.Equals(attributeName, StringComparison.Ordinal)))
                {
                    continue;
                }

                yield return (file.FilePath, cls);
            }
        }
    }

    public IEnumerable<(string FilePath, RecordDecl Record)> GetRecords(string? attributeName = null)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is not RecordDecl rec) continue;
                if (!string.IsNullOrEmpty(attributeName) &&
                    !rec.Attributes.Any(a => a.Name.Equals(attributeName, StringComparison.Ordinal)))
                {
                    continue;
                }

                yield return (file.FilePath, rec);
            }
        }
    }

    public IEnumerable<(string FilePath, InterfaceDecl Interface)> GetInterfaces(bool onlyPartial = false)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is InterfaceDecl iface && (!onlyPartial || iface.IsPartial))
                {
                    yield return (file.FilePath, iface);
                }
            }
        }
    }

    public IEnumerable<(string FilePath, EnumDecl Enum)> GetEnums(bool onlyPartial = false)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is EnumDecl en && (!onlyPartial || en.IsPartial))
                {
                    yield return (file.FilePath, en);
                }
            }
        }
    }

    public IEnumerable<(string FilePath, FunctionDecl Function)> GetFunctions(string? attributeName = null)
    {
        foreach (var file in SyntaxTrees)
        {
            foreach (var decl in file.Declarations)
            {
                if (decl is not FunctionDecl fn) continue;
                if (!string.IsNullOrEmpty(attributeName) &&
                    !fn.Attributes.Any(a => a.Name.Equals(attributeName, StringComparison.Ordinal)))
                {
                    continue;
                }

                yield return (file.FilePath, fn);
            }
        }
    }

    /// <summary>
    /// 向工作台注入一份由源代码生成器产出的 EraScript 文件（默认归入 <c>generated/</c> 虚拟目录）。
    /// 若产物包含 <c>partial class</c> / <c>partial interface</c> / <c>partial enum</c>，将自动与手写分部合并！
    /// </summary>
    public void AddSource(string hintName, string source)
    {
        string normalized = hintName.Replace('\\', '/').Trim().TrimStart('/');
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("生成的源码文件名不能为空。", nameof(hintName));
        }

        if (!normalized.Contains('/'))
        {
            normalized = $"generated/{normalized}";
        }

        if (!EraFileKindExtensions.IsSupportedExtension(normalized))
        {
            normalized += ".ers";
        }

        var kind = EraFileKindExtensions.FromFilePath(normalized);
        _generatedSources.Add(new EraGeneratedSource(_currentGeneratorName, normalized, source, kind));
    }

    public void ReportDiagnostic(string code, DiagnosticSeverity severity, string message, SourceSpan? span = null)
    {
        var effectiveSpan = span ?? new SourceSpan($"<generator:{_currentGeneratorName}>", 1, 1, 0);
        _diagnostics.Add(new EraDiagnostic(code, severity, message, effectiveSpan));
    }
}

/// <summary>
/// 内置源代码生成器 <c>era.auto_summary</c>：
/// 扫描所有标记了 <c>@AutoSummary</c> 的 <c>partial class</c>，自动生成包含所有公开字段/属性的
/// <c>public describe(): string</c> 分部方法（若类未标记 <c>partial</c> 则报 <c>ERA225</c>）。
/// </summary>
public sealed class AutoSummaryGenerator : IEraSourceGenerator
{
    public string Name => "era.auto_summary";

    public void Execute(EraGeneratorContext context)
    {
        foreach (var (_, cls) in context.GetClasses(attributeName: "AutoSummary"))
        {
            if (!cls.IsPartial)
            {
                context.ReportDiagnostic(
                    "ERA225",
                    DiagnosticSeverity.Error,
                    $"@AutoSummary 源代码生成器要求类 '{cls.Name}' 声明为 'partial class {cls.Name}'。",
                    cls.Span);
                continue;
            }

            var memberNames = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cp in cls.PrimaryCtorParams)
            {
                if (cp.AccessModifier == "public" && seen.Add(cp.Name))
                {
                    memberNames.Add(cp.Name);
                }
            }

            foreach (var m in cls.Members)
            {
                switch (m)
                {
                    case ClassFieldMember f when f.Access == "public" && !f.IsStatic && seen.Add(f.Name):
                        memberNames.Add(f.Name);
                        break;
                    case ClassPropertyMember p when p.Access == "public" && !p.IsStatic && seen.Add(p.Name):
                        memberNames.Add(p.Name);
                        break;
                }
            }

            string exportPrefix = cls.IsExport ? "export " : "";
            string bodyExpr = memberNames.Count == 0
                ? $"\"{cls.Name}()\""
                : $"`{cls.Name}({string.Join(", ", memberNames.Select(n => $"{n}=${{this.{n}}}"))})`";

            var sb = new StringBuilder();
            sb.AppendLine($"// <auto-generated by {Name} />");
            sb.AppendLine($"{exportPrefix}partial class {cls.Name} {{");
            sb.AppendLine("    public describe(): string {");
            sb.AppendLine($"        return {bodyExpr}");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            context.AddSource($"{cls.Name}.summary.g.ers", sb.ToString());
        }
    }
}

/// <summary>
/// 内置源代码生成器 <c>era.erc_catalog</c>：
/// 扫描工作台内所有 <c>.erc</c> 声明（<c>game</c>/<c>chara</c>/<c>talent</c>/<c>item</c>/<c>location</c>/<c>flag</c>），
/// 自动生成强类型只读索引常量文件 <c>generated/erc_catalog.g.ers</c>。
/// </summary>
public sealed class ErcCatalogGenerator : IEraSourceGenerator
{
    public string Name => "era.erc_catalog";

    public void Execute(EraGeneratorContext context)
    {
        var charaKeys = new List<string>();
        var talentKeys = new List<string>();
        var itemKeys = new List<string>();
        var locationKeys = new List<string>();
        var flagKeys = new List<string>();
        string? gameKey = null;
        string? gameVersion = null;

        foreach (var (_, cfg) in context.GetConfigs())
        {
            if (string.IsNullOrWhiteSpace(cfg.Key)) continue;
            switch (cfg.Kind.ToLowerInvariant())
            {
                case "chara": charaKeys.Add(cfg.Key); break;
                case "talent": talentKeys.Add(cfg.Key); break;
                case "item": itemKeys.Add(cfg.Key); break;
                case "location": locationKeys.Add(cfg.Key); break;
                case "flag": flagKeys.Add(cfg.Key); break;
                case "game":
                    gameKey = cfg.Key;
                    foreach (var entry in cfg.Entries)
                    {
                        if (entry.Key == "version" && entry.Value is StringLiteralExpr sv)
                        {
                            gameVersion = sv.Value;
                        }
                    }

                    break;
            }
        }

        if (gameKey is null && charaKeys.Count == 0 && talentKeys.Count == 0 &&
            itemKeys.Count == 0 && locationKeys.Count == 0 && flagKeys.Count == 0)
        {
            return;
        }

        static string FormatStringArray(List<string> items) =>
            items.Count == 0
                ? "[]"
                : "[" + string.Join(", ", items.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).Select(Quote)) + "]";

        static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        var sb = new StringBuilder();
        sb.AppendLine($"// <auto-generated by {Name} />");
        if (gameKey is not null) sb.AppendLine($"export const GAME_KEY: string = {Quote(gameKey)}");
        if (gameVersion is not null) sb.AppendLine($"export const GAME_VERSION: string = {Quote(gameVersion)}");
        sb.AppendLine($"export const CHARA_KEYS: string[] = {FormatStringArray(charaKeys)}");
        sb.AppendLine($"export const TALENT_KEYS: string[] = {FormatStringArray(talentKeys)}");
        sb.AppendLine($"export const ITEM_KEYS: string[] = {FormatStringArray(itemKeys)}");
        sb.AppendLine($"export const LOCATION_KEYS: string[] = {FormatStringArray(locationKeys)}");
        sb.AppendLine($"export const FLAG_KEYS: string[] = {FormatStringArray(flagKeys)}");

        context.AddSource("erc_catalog.g.ers", sb.ToString());
    }
}

/// <summary>
/// 便捷工厂：按名称解析内置源代码生成器。
/// </summary>
public static class EraBuiltInGenerators
{
    public static bool TryCreate(string name, out IEraSourceGenerator? generator)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "era.auto_summary":
                generator = new AutoSummaryGenerator();
                return true;
            case "era.erc_catalog":
                generator = new ErcCatalogGenerator();
                return true;
            default:
                generator = null;
                return false;
        }
    }
}
