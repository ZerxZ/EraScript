using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.LuaInterop;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Workspace;

/// <summary>
/// 借鉴 Jai 编译器消息流（<c>compiler_wait_for_message</c>）的工作台阶段与事件类型。
/// </summary>
public enum EraWorkspaceMessageKind
{
    PhaseChanged,
    FileAdded,
    FileParsed,
    SourceGenerated,
    TypeChecked,
    CodeEmitted,
    ParaTranzExtracted,
    Diagnostic,
    Complete,
}

/// <summary>
/// 工作台编译期间发出的结构化消息，供外部构建器或元编程脚本拦截、审查甚至动态注入新源码。
/// </summary>
public sealed record EraWorkspaceMessage(
    EraWorkspaceMessageKind Kind,
    string WorkspaceName,
    string? FilePath = null,
    string? Phase = null,
    EraScriptFile? Ast = null,
    string? LuaCode = null,
    EraSourceMap? SourceMap = null,
    EraDiagnostic? Diagnostic = null,
    IReadOnlyList<ParaTranzEntry>? ParaTranzEntries = null,
    EraFileKind? FileKind = null);

/// <summary>
/// 工作台构建选项（对齐 Jai 的 <c>Build_Options</c>）。
/// </summary>
public sealed class EraWorkspaceOptions
{
    public string? BaseDirectory { get; set; }
    public string? OutputDirectory { get; set; }
    public LuaTarget TargetLua { get; set; } = LuaTarget.Lua52;
    public bool EmitLuaFiles { get; set; }
    /// <summary>构建时将源代码生成器产出的 <c>.g.ers</c>/<c>.g.erc</c> 源码同步落盘到 <c>OutputDirectory/generated/</c> 便于审查与调试。</summary>
    public bool EmitGeneratedSources { get; set; } = true;
    /// <summary>在生成的 <c>.lua</c> 文件中直接内联 EmmyLua / LuaLS 类型注解（<c>---@class</c>/<c>---@param</c>/<c>---@return</c>）。</summary>
    public bool EmitLuaAnnotations { get; set; }
    /// <summary>构建完成后自动输出 <c>meta/&lt;workspace&gt;.meta.lua</c>（标准 <c>---@meta</c> Lua 声明，替代 <c>.d.ers</c>）。</summary>
    public bool EmitMetaLuaFile { get; set; }
    /// <summary>构建完成后自动在输出目录生成标准 LuaLS / EmmyLua <c>.luarc.json</c>。</summary>
    public bool EmitLuaRcJson { get; set; }
    /// <summary>生成 <c>.luarc.json</c> 时是否默认禁用 Lua 内置库（贴合零标准库沙箱）。</summary>
    public bool DisableLuaBuiltinsInLuaRc { get; set; } = true;
    public HashSet<LocalizationFormat> ExportLocalizationFormats { get; } = [];
    public string SourceLocale { get; set; } = "zh_CN";
    public string TargetLocale { get; set; } = "en";
    public bool TreatWarningsAsErrors { get; set; }
    /// <summary>诊断与非阻塞提示过滤配置（支持关闭 <c>ERA401</c>/<c>ERA214</c>/<c>ERA301</c> 等提示）。</summary>
    public EraDiagnosticOptions Diagnostics { get; set; } = new();
    /// <summary>
    /// 启用后，<c>.ers</c> 文件也严格禁止混写配置块与口上钩子（报 <c>ERA219</c>）；
    /// <c>.erc</c>（<c>ERA217</c>）与 <c>.erk</c>（<c>ERA218</c>）的边界约束始终生效。
    /// </summary>
    public bool StrictFileSeparation { get; set; }
    public HostTypeCatalog? Catalog { get; set; }
    /// <summary>
    /// 沙箱虚拟文件系统（可选）。若未显式指定且配置了 <see cref="BaseDirectory"/>，
    /// 工作台会自动为 <see cref="BaseDirectory"/> 构建只读牢笼 <see cref="EraVirtualFileSystem"/>，防止恶意路径逃逸。
    /// </summary>
    public IEraFileSystem? FileSystem { get; set; }
    /// <summary>
    /// 是否强制将所有 <c>import</c>/<c>include</c> 限制在工作区及显式挂载的外部模块（<c>@alias/...</c>）范围内（默认 <c>true</c>）。
    /// </summary>
    public bool EnforceWorkspaceImportBoundary { get; set; } = true;
    /// <summary>
    /// 是否自动继承同目录及祖先目录中的约定默认配置文件（<c>_defaults.erc</c> / <c>defaults.erc</c>，
    /// 按祖先 → 子目录由外向内自动合并），无需在每个 <c>.erc</c> 顶部重复写 <c>includes(...)</c>（默认 <c>true</c>）。
    /// 单个文件可通过顶层 <c>no_auto_defaults()</c> 显式阻断自动继承。
    /// </summary>
    public bool AutoIncludeConfigDefaults { get; set; } = true;
    public Dictionary<string, object?> ComptimeDefines { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 工作台单个编译单元（<c>.erc</c> / <c>.erk</c> / <c>.ers</c>）的产出。
/// </summary>
public sealed record EraWorkspaceUnit(
    string VirtualPath,
    EraCompileResult CompileResult,
    string? EmittedLuaPath = null)
{
    public EraFileKind FileKind => CompileResult.FileKind;
}

/// <summary>
/// 工作台完整构建报告。
/// </summary>
public sealed record EraWorkspaceBuildResult(
    string WorkspaceName,
    bool Success,
    IReadOnlyList<EraWorkspaceUnit> Units,
    IReadOnlyList<EraDiagnostic> Diagnostics,
    IReadOnlyList<ParaTranzEntry> ParaTranzEntries,
    IReadOnlyList<EraWorkspaceMessage> Messages,
    IReadOnlyDictionary<LocalizationFormat, string> ExportedLocalizationPaths,
    string? EmittedMetaLuaPath = null,
    string? EmittedLuaRcPath = null,
    IReadOnlyList<EraGeneratedSource>? GeneratedSources = null);

/// <summary>
/// 工作台全量静态校验与覆盖率诊断报告（由 <see cref="EraWorkspace.CheckAsync"/> 生成，不落盘任何构建产物）。
/// </summary>
public sealed record EraWorkspaceCheckReport(
    string WorkspaceName,
    bool Success,
    long ElapsedMs,
    int TotalFiles,
    int PassedFiles,
    int FailedFiles,
    int ConfigFileCount,
    int ScriptFileCount,
    int KojoFileCount,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    int ExportedSymbolCount,
    IReadOnlyDictionary<string, int> DiagnosticsByCode,
    IReadOnlyDictionary<string, int> RegisteredConfigCounts,
    IReadOnlyList<string> FailedFilePaths,
    IReadOnlyList<EraDiagnostic> Diagnostics)
{
    internal static EraWorkspaceCheckReport FromBuild(EraWorkspaceBuildResult build, long elapsedMs)
    {
        int passed = 0, failed = 0, cfgCount = 0, ersCount = 0, erkCount = 0, exportCount = 0;
        var failedPaths = new List<string>();
        var configCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var unit in build.Units)
        {
            if (unit.CompileResult.Success) passed++;
            else
            {
                failed++;
                failedPaths.Add(unit.VirtualPath);
            }

            switch (unit.FileKind)
            {
                case EraFileKind.Config: cfgCount++; break;
                case EraFileKind.Kojo: erkCount++; break;
                default: ersCount++; break;
            }

            if (unit.CompileResult.TypeInfo is { } ti)
            {
                exportCount += ti.Exports.Values.Count + ti.Exports.NamedTypes.Count;
            }

            if (unit.CompileResult.Ast is { } ast)
            {
                foreach (var d in ast.Declarations)
                {
                    if (d is ConfigDecl cfg)
                    {
                        configCounts[cfg.Kind] = configCounts.GetValueOrDefault(cfg.Kind) + 1;
                    }
                }
            }
        }

        int errors = 0, warnings = 0, infos = 0;
        var byCode = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var diag in build.Diagnostics)
        {
            switch (diag.Severity)
            {
                case DiagnosticSeverity.Error: errors++; break;
                case DiagnosticSeverity.Warning: warnings++; break;
                default: infos++; break;
            }

            byCode[diag.Code] = byCode.GetValueOrDefault(diag.Code) + 1;
        }

        return new EraWorkspaceCheckReport(
            build.WorkspaceName,
            build.Success,
            elapsedMs,
            build.Units.Count,
            passed,
            failed,
            cfgCount,
            ersCount,
            erkCount,
            errors,
            warnings,
            infos,
            exportCount,
            byCode,
            configCounts,
            failedPaths,
            build.Diagnostics);
    }

    public double PassRate => TotalFiles == 0 ? 1.0 : (double)PassedFiles / TotalFiles;

    public string FormatSummary()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[EraWorkspace.Check] {WorkspaceName}: {(Success ? "PASS" : "FAIL")} ({PassedFiles}/{TotalFiles} passed, {PassRate:P1}, {ElapsedMs} ms)");
        sb.AppendLine($"  Files: .erc={ConfigFileCount}, .ers={ScriptFileCount}, .erk={KojoFileCount} | Exports={ExportedSymbolCount}");
        sb.AppendLine($"  Diagnostics: Errors={ErrorCount}, Warnings={WarningCount}, Info={InfoCount}");
        if (DiagnosticsByCode.Count > 0)
        {
            var top = DiagnosticsByCode
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}");
            sb.AppendLine($"  ByCode: {string.Join(", ", top)}");
        }

        if (FailedFilePaths.Count > 0)
        {
            sb.AppendLine($"  FailedFiles: {string.Join(", ", FailedFilePaths.Take(10))}{(FailedFilePaths.Count > 10 ? $" (+{FailedFilePaths.Count - 10} more)" : "")}");
        }

        return sb.ToString().TrimEnd();
    }
}
