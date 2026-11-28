using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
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
    IReadOnlyList<ParaTranzEntry>? ParaTranzEntries = null);

/// <summary>
/// 工作台构建选项（对齐 Jai 的 <c>Build_Options</c>）。
/// </summary>
public sealed class EraWorkspaceOptions
{
    public string? BaseDirectory { get; set; }
    public string? OutputDirectory { get; set; }
    public LuaTarget TargetLua { get; set; } = LuaTarget.Lua52;
    public bool EmitLuaFiles { get; set; }
    public HashSet<LocalizationFormat> ExportLocalizationFormats { get; } = [];
    public string SourceLocale { get; set; } = "zh_CN";
    public string TargetLocale { get; set; } = "en";
    public bool TreatWarningsAsErrors { get; set; }
    public HostTypeCatalog? Catalog { get; set; }
    public Dictionary<string, object?> ComptimeDefines { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 工作台单个 `.ers` 编译单元的产出。
/// </summary>
public sealed record EraWorkspaceUnit(
    string VirtualPath,
    EraCompileResult CompileResult,
    string? EmittedLuaPath = null);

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
    IReadOnlyDictionary<LocalizationFormat, string> ExportedLocalizationPaths);

/// <summary>
/// 借鉴 Jai 语言 <c>compiler_create_workspace</c> 的编译工作台：
/// 支持多工作台隔离、<c>AddBuildFile</c>/<c>AddBuildDirectory</c>/<c>AddBuildString</c>、
/// 编译期常量注入（<c>ComptimeDefines</c>）、消息拦截与编译中动态代码注入，以及统一产出 Lua 与 ParaTranz JSON。
/// </summary>
public sealed class EraWorkspace
{
    private sealed record BuildInput(string VirtualPath, string Source);

    private readonly Queue<BuildInput> _pendingInputs = new();
    private readonly HashSet<string> _queuedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<EraWorkspaceMessage>> _syncListeners = [];
    private readonly List<Func<EraWorkspaceMessage, CancellationToken, ValueTask>> _asyncListeners = [];

    public string Name { get; }
    public EraWorkspaceOptions Options { get; }
    public EraCompiler Compiler { get; }

    private EraWorkspace(string name, EraWorkspaceOptions? options)
    {
        Name = name;
        Options = options ?? new EraWorkspaceOptions();
        Compiler = new EraCompiler(Options.Catalog ?? HostTypeCatalog.CreateDefault());
    }

    public static EraWorkspace Create(string name, EraWorkspaceOptions? options = null) =>
        new(name, options);

    /// <summary>
    /// 定义编译期常量（供工作台内所有 `.ers` 的 <c>#assert</c> 与 <c>#run</c> 直接访问）。
    /// </summary>
    public EraWorkspace Define(string name, object? value)
    {
        Options.ComptimeDefines[name] = value;
        return this;
    }

    /// <summary>
    /// 订阅工作台编译消息流（对齐 Jai <c>compiler_begin_intercept</c>）。
    /// 回调内可调用 <see cref="AddBuildString"/> 动态向当前工作台追加新的 `.ers` 代码！
    /// </summary>
    public EraWorkspace OnMessage(Action<EraWorkspaceMessage> listener)
    {
        _syncListeners.Add(listener);
        return this;
    }

    /// <summary>
    /// 异步订阅工作台编译消息流（供 `build.ers` 等脚本元编程拦截器使用）。
    /// </summary>
    public EraWorkspace OnMessageAsync(Func<EraWorkspaceMessage, CancellationToken, ValueTask> listener)
    {
        _asyncListeners.Add(listener);
        return this;
    }

    /// <summary>
    /// 添加磁盘上的 `.ers` 源文件（对齐 Jai <c>add_build_file</c>）。
    /// </summary>
    public EraWorkspace AddBuildFile(string filePath, string? virtualPath = null)
    {
        string resolved = ResolvePath(filePath);
        string source = File.ReadAllText(resolved);
        string vpath = virtualPath ?? ComputeVirtualPath(resolved);
        return AddBuildString(vpath, source);
    }

    /// <summary>
    /// 批量扫描目录下所有 `.ers` 文件并加入工作台。
    /// </summary>
    public EraWorkspace AddBuildDirectory(string directoryPath, string searchPattern = "*.ers", bool recursive = true)
    {
        string resolvedDir = ResolvePath(directoryPath);
        if (!Directory.Exists(resolvedDir))
        {
            throw new DirectoryNotFoundException($"工作台 '{Name}' 找不到源码目录: {resolvedDir}");
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.GetFiles(resolvedDir, searchPattern, option)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(resolvedDir, file).Replace('\\', '/');
            AddBuildFile(file, rel);
        }

        return this;
    }

    /// <summary>
    /// 直接向工作台注入内存源码（对齐 Jai <c>add_build_string</c>）。
    /// 支持在编译拦截回调中被动态调用，同一轮 <see cref="BuildAsync"/> 会自动消费新注入的代码！
    /// </summary>
    public EraWorkspace AddBuildString(string virtualPath, string source)
    {
        string normalized = virtualPath.Replace('\\', '/');
        if (_queuedPaths.Add(normalized))
        {
            _pendingInputs.Enqueue(new BuildInput(normalized, source));
        }

        return this;
    }

    /// <summary>
    /// 同步执行整个工作台编译流水线。
    /// </summary>
    public EraWorkspaceBuildResult Build() => BuildAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 异步执行整个工作台编译流水线（逐阶段发射消息、支持编译中动态 <c>AddBuildString</c>、可选落盘 Lua 与 ParaTranz JSON）。
    /// </summary>
    public async ValueTask<EraWorkspaceBuildResult> BuildAsync(CancellationToken ct = default)
    {
        var units = new List<EraWorkspaceUnit>();
        var allDiagnostics = new List<EraDiagnostic>();
        var allParaTranz = new List<ParaTranzEntry>();
        var messageLog = new List<EraWorkspaceMessage>();

        async ValueTask EmitAsync(EraWorkspaceMessage msg)
        {
            messageLog.Add(msg);
            foreach (var l in _syncListeners) l(msg);
            foreach (var al in _asyncListeners) await al(msg, ct);
        }

        await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "Compile"));

        // 持续消费队列：若拦截器在 FileParsed / TypeChecked 中调用 AddBuildString，本轮自动继续编译！
        while (_pendingInputs.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var input = _pendingInputs.Dequeue();

            await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.FileAdded, Name, FilePath: input.VirtualPath));

            var (ast, parseDiags) = EraParser.Parse(input.Source, input.VirtualPath);
            if (ast is null || parseDiags.Count > 0)
            {
                var failed = new EraCompileResult(false, null, "", new EraSourceMap(input.VirtualPath), parseDiags, []);
                units.Add(new EraWorkspaceUnit(input.VirtualPath, failed));
                foreach (var d in parseDiags)
                {
                    allDiagnostics.Add(d);
                    await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: input.VirtualPath, Diagnostic: d));
                }

                continue;
            }

            await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.FileParsed, Name, FilePath: input.VirtualPath, Ast: ast));

            var checker = new EraTypeChecker(Compiler.Catalog, Options.ComptimeDefines);
            var typeResult = checker.Check(ast);

            var (ptEntries, ptDiags) = ParaTranzExtractor.Extract(ast);
            var fileDiags = new List<EraDiagnostic>(typeResult.Diagnostics.Count + ptDiags.Count);
            fileDiags.AddRange(typeResult.Diagnostics);
            fileDiags.AddRange(ptDiags);

            foreach (var d in fileDiags)
            {
                allDiagnostics.Add(d);
                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: input.VirtualPath, Diagnostic: d));
            }

            await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.TypeChecked, Name, FilePath: input.VirtualPath, Ast: ast));

            if (ptEntries.Count > 0)
            {
                allParaTranz.AddRange(ptEntries);
                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.ParaTranzExtracted, Name, FilePath: input.VirtualPath, ParaTranzEntries: ptEntries));
            }

            bool hasFileErrors = typeResult.HasErrors ||
                                 (Options.TreatWarningsAsErrors && fileDiags.Any(d => d.Severity == DiagnosticSeverity.Warning));

            if (hasFileErrors)
            {
                var failed = new EraCompileResult(false, ast, "", new EraSourceMap(input.VirtualPath), fileDiags, ptEntries);
                units.Add(new EraWorkspaceUnit(input.VirtualPath, failed));
                continue;
            }

            var (luaCode, sourceMap) = LuaEmitter.Emit(ast, typeResult, EraEmitOptions.ForTarget(Options.TargetLua));
            var okResult = new EraCompileResult(true, ast, luaCode, sourceMap, fileDiags, ptEntries);

            string? emittedPath = null;
            if (Options.EmitLuaFiles && !string.IsNullOrWhiteSpace(Options.OutputDirectory))
            {
                string outRel = Path.ChangeExtension(input.VirtualPath, ".lua").TrimStart('/');
                emittedPath = Path.Combine(Options.OutputDirectory, outRel);
                string? outDir = Path.GetDirectoryName(emittedPath);
                if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                await File.WriteAllTextAsync(emittedPath, luaCode, ct);
            }

            units.Add(new EraWorkspaceUnit(input.VirtualPath, okResult, emittedPath));
            await EmitAsync(new EraWorkspaceMessage(
                EraWorkspaceMessageKind.CodeEmitted,
                Name,
                FilePath: input.VirtualPath,
                Ast: ast,
                LuaCode: luaCode,
                SourceMap: sourceMap));
        }

        var exportedLocPaths = new Dictionary<LocalizationFormat, string>();
        if (Options.ExportLocalizationFormats.Count > 0 && !string.IsNullOrWhiteSpace(Options.OutputDirectory) && allParaTranz.Count > 0)
        {
            Directory.CreateDirectory(Options.OutputDirectory);
            foreach (var fmt in Options.ExportLocalizationFormats)
            {
                string filePath = Path.Combine(Options.OutputDirectory, $"{Name}{LocalizationCodec.GetFileExtension(fmt)}");
                string content = LocalizationCodec.Serialize(allParaTranz, fmt, Options.SourceLocale, Options.TargetLocale);
                await File.WriteAllTextAsync(filePath, content, ct);
                exportedLocPaths[fmt] = filePath;
            }
        }

        bool success = !allDiagnostics.Any(d =>
            d.Severity == DiagnosticSeverity.Error ||
            (Options.TreatWarningsAsErrors && d.Severity == DiagnosticSeverity.Warning));

        await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Complete, Name, Phase: success ? "Succeeded" : "Failed"));

        return new EraWorkspaceBuildResult(
            Name,
            success,
            units,
            allDiagnostics,
            allParaTranz,
            messageLog,
            exportedLocPaths);
    }

    private string ResolvePath(string path) =>
        Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(Options.BaseDirectory)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(Options.BaseDirectory, path));

    private string ComputeVirtualPath(string fullPath) =>
        !string.IsNullOrWhiteSpace(Options.BaseDirectory)
            ? Path.GetRelativePath(Options.BaseDirectory, fullPath).Replace('\\', '/')
            : Path.GetFileName(fullPath);
}
