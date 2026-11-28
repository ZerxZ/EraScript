using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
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
    /// <summary>
    /// 启用后，<c>.ers</c> 文件也严格禁止混写配置块与口上钩子（报 <c>ERA219</c>）；
    /// <c>.erc</c>（<c>ERA217</c>）与 <c>.erk</c>（<c>ERA218</c>）的边界约束始终生效。
    /// </summary>
    public bool StrictFileSeparation { get; set; }
    public HostTypeCatalog? Catalog { get; set; }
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
    string? EmittedLuaRcPath = null);

/// <summary>
/// 借鉴 Jai 语言 <c>compiler_create_workspace</c> 的编译工作台：
/// 支持 <c>.erc</c>（角色/配置）→ <c>.ers</c>（通用脚本）→ <c>.erk</c>（角色口上）三层顺序编译，
/// 自动将 <c>.erc</c> 声明的 <c>trait</c>/<c>chara</c> 注入编译器类型目录，支持消息拦截、动态 <c>AddBuildString</c> 与多格式本地化导出。
/// </summary>
public sealed class EraWorkspace
{
    private sealed record BuildInput(string VirtualPath, string Source, EraFileKind FileKind);

    private readonly Queue<BuildInput> _pendingConfigs = new();
    private readonly Queue<BuildInput> _pendingScripts = new();
    private readonly Queue<BuildInput> _pendingKojos = new();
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
    /// 读取 <c>.luarc.json</c>：自动同步 <c>runtime.version</c> 到 <see cref="EraWorkspaceOptions.TargetLua"/>，
    /// 加载 <c>runtime.builtin</c> 启用的 Lua 内置库、扫描 <c>workspace.library</c> 中所有 <c>.lua</c> 注解与普通脚本并自动推导类型。
    /// </summary>
    public EraWorkspace UseLuaRc(string luaRcPath = ".luarc.json", bool loadStdLib = true)
    {
        string resolved = ResolvePath(luaRcPath);
        var rc = LuaRcConfig.LoadFromFile(resolved);
        if (rc.RuntimeVersion is { } target)
        {
            Options.TargetLua = target;
        }

        rc.ApplyTo(Compiler.Catalog, loadStdLib);
        return this;
    }

    /// <summary>加载 Lua 内置标准库类型签名（用于面向外部标准 Lua 运行时的独立 <c>.ers</c> 项目）。</summary>
    public EraWorkspace UseLuaStdLib(LuaTarget? target = null, IReadOnlyDictionary<string, string>? builtinOverrides = null)
    {
        Compiler.Catalog.UseLuaStdLib(target ?? Options.TargetLua, builtinOverrides);
        return this;
    }

    /// <summary>加载单个 <c>.lua</c> 文件或整个 Lua 目录（自动解析 EmmyLua/LuaLS 注解并推导无注解模块类型）。</summary>
    public EraWorkspace AddLuaLibrary(string pathOrDirectory, bool recursive = true)
    {
        string resolved = ResolvePath(pathOrDirectory);
        if (File.Exists(resolved))
        {
            Compiler.Catalog.LoadLuaFile(resolved);
        }
        else if (Directory.Exists(resolved))
        {
            Compiler.Catalog.LoadLuaDirectory(resolved, recursive);
        }
        else
        {
            throw new FileNotFoundException($"工作台 '{Name}' 找不到 Lua 库路径: {resolved}");
        }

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
    /// 批量扫描目录下所有源码文件并加入工作台。
    /// 当 <paramref name="searchPattern"/> 为 <c>null</c> 或 <c>"*"</c> 时，自动发现全部 <c>.erc</c>、<c>.erk</c> 与 <c>.ers</c> 文件。
    /// </summary>
    public EraWorkspace AddBuildDirectory(string directoryPath, string? searchPattern = null, bool recursive = true)
    {
        string resolvedDir = ResolvePath(directoryPath);
        if (!Directory.Exists(resolvedDir))
        {
            throw new DirectoryNotFoundException($"工作台 '{Name}' 找不到源码目录: {resolvedDir}");
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        IEnumerable<string> files;
        if (string.IsNullOrWhiteSpace(searchPattern) || searchPattern == "*")
        {
            files = Directory.EnumerateFiles(resolvedDir, "*.*", option)
                .Where(EraFileKindExtensions.IsSupportedExtension)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            files = Directory.GetFiles(resolvedDir, searchPattern, option)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(resolvedDir, file).Replace('\\', '/');
            AddBuildFile(file, rel);
        }

        return this;
    }

    /// <summary>仅扫描角色与静态配置目录（<c>*.erc</c>）。</summary>
    public EraWorkspace AddConfigDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.erc", recursive);

    /// <summary>仅扫描通用逻辑脚本目录（<c>*.ers</c>）。</summary>
    public EraWorkspace AddScriptDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.ers", recursive);

    /// <summary>仅扫描角色口上目录（<c>*.erk</c>）。</summary>
    public EraWorkspace AddKojoDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.erk", recursive);

    /// <summary>
    /// 直接向工作台注入内存源码（对齐 Jai <c>add_build_string</c>）。
    /// 支持在编译拦截回调中被动态调用，同一轮 <see cref="BuildAsync"/> 会按 <c>.erc → .ers → .erk</c> 分层顺序自动消费！
    /// </summary>
    public EraWorkspace AddBuildString(string virtualPath, string source)
    {
        string normalized = virtualPath.Replace('\\', '/');
        if (_queuedPaths.Add(normalized))
        {
            var kind = EraFileKindExtensions.FromFilePath(normalized);
            var item = new BuildInput(normalized, source, kind);
            switch (kind)
            {
                case EraFileKind.Config: _pendingConfigs.Enqueue(item); break;
                case EraFileKind.Kojo: _pendingKojos.Enqueue(item); break;
                default: _pendingScripts.Enqueue(item); break;
            }
        }

        return this;
    }

    private List<BuildInput> DequeueNextLayerBatch()
    {
        var queue = _pendingConfigs.Count > 0 ? _pendingConfigs
            : _pendingScripts.Count > 0 ? _pendingScripts
            : _pendingKojos.Count > 0 ? _pendingKojos
            : null;

        var batch = new List<BuildInput>();
        if (queue is null) return batch;
        while (queue.Count > 0) batch.Add(queue.Dequeue());
        return batch;
    }

    /// <summary>
    /// 同步执行整个工作台编译流水线。
    /// </summary>
    public EraWorkspaceBuildResult Build() => BuildAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 异步执行整个工作台编译流水线（按 <c>.erc</c> → <c>.ers</c> → <c>.erk</c> 分层编译，
    /// 层内自动构建 <c>import</c>/<c>include</c> 依赖 DAG 并拓扑排序、检测循环依赖（<c>ERA220</c>）与未解析导出（<c>ERA221</c>）、
    /// 静态合并 <c>.erc</c> 跨文件 <c>include</c>/<c>defaults</c>，支持编译中动态 <c>AddBuildString</c> 与多格式本地化落盘）。
    /// </summary>
    public async ValueTask<EraWorkspaceBuildResult> BuildAsync(CancellationToken ct = default)
    {
        var units = new List<EraWorkspaceUnit>();
        var allDiagnostics = new List<EraDiagnostic>();
        var allParaTranz = new List<ParaTranzEntry>();
        var messageLog = new List<EraWorkspaceMessage>();
        var compiledExports = new Dictionary<string, EraModuleExports>(StringComparer.OrdinalIgnoreCase);
        var resolvedConfigDefaults = new Dictionary<string, List<ConfigEntry>>(StringComparer.OrdinalIgnoreCase);

        async ValueTask EmitAsync(EraWorkspaceMessage msg)
        {
            messageLog.Add(msg);
            foreach (var l in _syncListeners) l(msg);
            foreach (var al in _asyncListeners) await al(msg, ct);
        }

        await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "Compile"));

        EraFileKind? currentPhaseKind = null;

        // 持续按 .erc -> .ers -> .erk 分层消费队列：层内先解析并按 import/include 依赖图拓扑排序！
        while (true)
        {
            var batch = DequeueNextLayerBatch();
            if (batch.Count == 0) break;

            ct.ThrowIfCancellationRequested();

            var batchKind = batch[0].FileKind;
            if (currentPhaseKind != batchKind)
            {
                currentPhaseKind = batchKind;
                await EmitAsync(new EraWorkspaceMessage(
                    EraWorkspaceMessageKind.PhaseChanged,
                    Name,
                    Phase: batchKind.ToString(),
                    FileKind: batchKind));
            }

            // 1. 解析本层批次的所有文件
            var parsedNodes = new List<(BuildInput Input, EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> ParseDiags)>(batch.Count);
            var batchPathSet = new HashSet<string>(batch.Select(b => b.VirtualPath), StringComparer.OrdinalIgnoreCase);

            foreach (var input in batch)
            {
                ct.ThrowIfCancellationRequested();
                await EmitAsync(new EraWorkspaceMessage(
                    EraWorkspaceMessageKind.FileAdded,
                    Name,
                    FilePath: input.VirtualPath,
                    FileKind: input.FileKind));

                var (ast, parseDiags) = EraParser.Parse(input.Source, input.VirtualPath, Compiler.Catalog);
                parsedNodes.Add((input, ast, parseDiags));
            }

            // 2. 构建本层 import / include 依赖图，检测循环依赖（ERA220）并拓扑排序
            var knownPaths = new HashSet<string>(compiledExports.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var p in batchPathSet) knownPaths.Add(p);
            foreach (var p in resolvedConfigDefaults.Keys) knownPaths.Add(p);

            var (orderedIndices, cycleDiagsByPath) = OrderBatchByDependencies(parsedNodes, batchPathSet, knownPaths);

            // 3. 按依赖拓扑顺序执行符号注册、跨文件类型检查与 Lua 代码发射
            foreach (int idx in orderedIndices)
            {
                ct.ThrowIfCancellationRequested();
                var (input, ast, parseDiags) = parsedNodes[idx];

                if (ast is null || parseDiags.Count > 0)
                {
                    var failed = new EraCompileResult(false, null, "", new EraSourceMap(input.VirtualPath), parseDiags, []);
                    units.Add(new EraWorkspaceUnit(input.VirtualPath, failed));
                    foreach (var d in parseDiags)
                    {
                        allDiagnostics.Add(d);
                        await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: input.VirtualPath, Diagnostic: d, FileKind: input.FileKind));
                    }

                    continue;
                }

                // .erc 角色与配置先行：自动将声明的 trait / chara 注册到当前工作台类型目录，供后续 .ers/.erk 静态校验！
                if (ast.FileKind == EraFileKind.Config)
                {
                    RegisterConfigSymbolsToCatalog(ast, Compiler.Catalog);
                }

                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.FileParsed, Name, FilePath: input.VirtualPath, Ast: ast, FileKind: input.FileKind));

                // 为本文件构造局部 import 路径 -> 已编译模块导出的精确映射
                var fileImportedModules = BuildFileImportMap(input.VirtualPath, ast, compiledExports);

                var checker = new EraTypeChecker(
                    Compiler.Catalog,
                    Options.ComptimeDefines,
                    Options.StrictFileSeparation,
                    fileImportedModules,
                    strictRelativeImports: true);
                var typeResult = checker.Check(ast);

                var (ptEntries, ptDiags) = ParaTranzExtractor.Extract(ast, typeResult, Compiler.Catalog);
                var fileDiags = new List<EraDiagnostic>(typeResult.Diagnostics.Count + ptDiags.Count);
                if (cycleDiagsByPath.TryGetValue(input.VirtualPath, out var cycleDiags))
                {
                    fileDiags.AddRange(cycleDiags);
                }

                fileDiags.AddRange(typeResult.Diagnostics);
                fileDiags.AddRange(ptDiags);

                foreach (var d in fileDiags)
                {
                    allDiagnostics.Add(d);
                    await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: input.VirtualPath, Diagnostic: d, FileKind: input.FileKind));
                }

                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.TypeChecked, Name, FilePath: input.VirtualPath, Ast: ast, FileKind: input.FileKind));

                if (ptEntries.Count > 0)
                {
                    allParaTranz.AddRange(ptEntries);
                    await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.ParaTranzExtracted, Name, FilePath: input.VirtualPath, ParaTranzEntries: ptEntries, FileKind: input.FileKind));
                }

                // 即使后续发射因告警失败，也先登记已解析出的导出符号与默认配置，供下游文件产出准确语义诊断
                compiledExports[input.VirtualPath] = typeResult.Exports;

                // 静态合并 .erc 跨文件 include 与多级 defaults
                var inheritedDefaults = CollectInheritedDefaults(input.VirtualPath, ast, resolvedConfigDefaults);
                var combinedDefaults = new List<ConfigEntry>(inheritedDefaults);
                foreach (var decl in ast.Declarations)
                {
                    if (decl is DefaultsDecl def) combinedDefaults.AddRange(def.Entries);
                }

                if (combinedDefaults.Count > 0)
                {
                    resolvedConfigDefaults[input.VirtualPath] = combinedDefaults;
                }

                bool hasFileErrors = fileDiags.Any(d => d.Severity == DiagnosticSeverity.Error) ||
                                     (Options.TreatWarningsAsErrors && fileDiags.Any(d => d.Severity == DiagnosticSeverity.Warning));

                if (hasFileErrors)
                {
                    var failed = new EraCompileResult(false, ast, "", new EraSourceMap(input.VirtualPath), fileDiags, ptEntries, typeResult);
                    units.Add(new EraWorkspaceUnit(input.VirtualPath, failed));
                    continue;
                }

                var (luaCode, sourceMap) = LuaEmitter.Emit(
                    ast,
                    typeResult,
                    EraEmitOptions.ForTarget(Options.TargetLua, Options.EmitLuaAnnotations),
                    inheritedDefaults.Count > 0 ? inheritedDefaults : null);
                var okResult = new EraCompileResult(true, ast, luaCode, sourceMap, fileDiags, ptEntries, typeResult);

                string? emittedPath = null;
                if (Options.EmitLuaFiles && !string.IsNullOrWhiteSpace(Options.OutputDirectory))
                {
                    string outRel = ComputeOutputLuaRelativePath(input.VirtualPath, input.FileKind);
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
                    SourceMap: sourceMap,
                    FileKind: input.FileKind));
            }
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

        string? emittedMetaPath = null;
        string? emittedLuaRcPath = null;
        if (!string.IsNullOrWhiteSpace(Options.OutputDirectory))
        {
            if (Options.EmitMetaLuaFile)
            {
                string metaDir = Path.Combine(Options.OutputDirectory, "meta");
                Directory.CreateDirectory(metaDir);
                emittedMetaPath = Path.Combine(metaDir, $"{Name}.meta.lua");
                string metaContent = Compiler.Catalog.ExportMetaLua(Name);
                await File.WriteAllTextAsync(emittedMetaPath, metaContent, ct);
            }

            if (Options.EmitLuaRcJson)
            {
                Directory.CreateDirectory(Options.OutputDirectory);
                emittedLuaRcPath = Path.Combine(Options.OutputDirectory, ".luarc.json");
                string rcJson = LuaRcConfig.GenerateJson(
                    Options.TargetLua,
                    libraries: ["meta"],
                    globals: Compiler.Catalog.Globals.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                    disableLuaBuiltins: Options.DisableLuaBuiltinsInLuaRc);
                await File.WriteAllTextAsync(emittedLuaRcPath, rcJson, ct);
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
            exportedLocPaths,
            emittedMetaPath,
            emittedLuaRcPath);
    }

    private static (List<int> OrderedIndices, Dictionary<string, List<EraDiagnostic>> CycleDiagsByPath)
        OrderBatchByDependencies(
            List<(BuildInput Input, EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> ParseDiags)> nodes,
            HashSet<string> batchPathSet,
            HashSet<string> knownPaths)
    {
        int n = nodes.Count;
        var pathToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            pathToIndex[nodes[i].Input.VirtualPath] = i;
        }

        // deps[u] = u 依赖的同批节点列表（附带原始声明 Span 供循环依赖精确报错）
        var deps = new List<(int Target, SourceSpan Span)>[n];
        for (int i = 0; i < n; i++) deps[i] = [];

        for (int i = 0; i < n; i++)
        {
            var ast = nodes[i].Ast;
            if (ast is null) continue;
            string curPath = nodes[i].Input.VirtualPath;

            foreach (var decl in ast.Declarations)
            {
                string? rawRef = decl switch
                {
                    ImportDecl imp => imp.ModulePath,
                    IncludeDecl inc => inc.Path,
                    _ => null,
                };
                if (rawRef is null) continue;

                string? resolved = ResolveModuleVirtualPath(curPath, rawRef, knownPaths);
                if (resolved is not null && batchPathSet.Contains(resolved) && pathToIndex.TryGetValue(resolved, out int depIdx))
                {
                    deps[i].Add((depIdx, decl.Span));
                }
            }
        }

        // 1. DFS 三色检测循环依赖（ERA220），同时标记回边避免拓扑排序死锁
        var state = new int[n]; // 0=未访问, 1=访问中, 2=已完成
        var stack = new List<int>();
        var brokenEdges = new HashSet<(int From, int To)>();
        var cycleDiagsByPath = new Dictionary<string, List<EraDiagnostic>>(StringComparer.OrdinalIgnoreCase);

        void Dfs(int u)
        {
            state[u] = 1;
            stack.Add(u);
            foreach (var (v, span) in deps[u])
            {
                if (state[v] == 1)
                {
                    brokenEdges.Add((u, v));
                    int startIdx = stack.IndexOf(v);
                    var cycleNames = stack.Skip(startIdx).Select(i => nodes[i].Input.VirtualPath).Append(nodes[v].Input.VirtualPath);
                    string fromPath = nodes[u].Input.VirtualPath;
                    if (!cycleDiagsByPath.TryGetValue(fromPath, out var list))
                    {
                        list = [];
                        cycleDiagsByPath[fromPath] = list;
                    }

                    list.Add(new EraDiagnostic(
                        "ERA220",
                        DiagnosticSeverity.Error,
                        $"检测到循环模块依赖：{string.Join(" -> ", cycleNames)}。",
                        span));
                }
                else if (state[v] == 0)
                {
                    Dfs(v);
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[u] = 2;
        }

        for (int i = 0; i < n; i++)
        {
            if (state[i] == 0) Dfs(i);
        }

        // 2. Kahn 拓扑排序（依赖在前、使用方在后，平局时严格保持原始入队顺序）
        var inDegree = new int[n];
        var dependents = new List<int>[n];
        for (int i = 0; i < n; i++) dependents[i] = [];

        for (int u = 0; u < n; u++)
        {
            var seen = new HashSet<int>();
            foreach (var (v, _) in deps[u])
            {
                if (brokenEdges.Contains((u, v)) || !seen.Add(v)) continue;
                dependents[v].Add(u);
                inDegree[u]++;
            }
        }

        var ready = new PriorityQueue<int, int>();
        for (int i = 0; i < n; i++)
        {
            if (inDegree[i] == 0) ready.Enqueue(i, i);
        }

        var ordered = new List<int>(n);
        while (ready.Count > 0)
        {
            int cur = ready.Dequeue();
            ordered.Add(cur);
            foreach (int next in dependents[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0) ready.Enqueue(next, next);
            }
        }

        if (ordered.Count < n)
        {
            var emitted = new HashSet<int>(ordered);
            for (int i = 0; i < n; i++)
            {
                if (!emitted.Contains(i)) ordered.Add(i);
            }
        }

        return (ordered, cycleDiagsByPath);
    }

    private static Dictionary<string, EraModuleExports> BuildFileImportMap(
        string currentVirtualPath,
        EraScriptFile ast,
        Dictionary<string, EraModuleExports> compiledExports)
    {
        var map = new Dictionary<string, EraModuleExports>(StringComparer.OrdinalIgnoreCase);
        var knownKeys = new HashSet<string>(compiledExports.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (var decl in ast.Declarations)
        {
            if (decl is not ImportDecl imp) continue;
            string? resolved = ResolveModuleVirtualPath(currentVirtualPath, imp.ModulePath, knownKeys);
            if (resolved is not null && compiledExports.TryGetValue(resolved, out var mod))
            {
                map[imp.ModulePath] = mod;
                map[resolved] = mod;
            }
        }

        return map;
    }

    private static List<ConfigEntry> CollectInheritedDefaults(
        string currentVirtualPath,
        EraScriptFile ast,
        Dictionary<string, List<ConfigEntry>> resolvedConfigDefaults)
    {
        var inherited = new List<ConfigEntry>();
        var knownKeys = new HashSet<string>(resolvedConfigDefaults.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (var decl in ast.Declarations)
        {
            if (decl is not IncludeDecl inc) continue;
            string? resolved = ResolveModuleVirtualPath(currentVirtualPath, inc.Path, knownKeys);
            if (resolved is not null && resolvedConfigDefaults.TryGetValue(resolved, out var entries))
            {
                inherited.AddRange(entries);
            }
        }

        return inherited;
    }

    private static string? ResolveModuleVirtualPath(string fromVirtualPath, string rawSpecifier, HashSet<string> knownPaths)
    {
        string spec = rawSpecifier.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(spec)) return null;

        var candidates = new List<string>();
        if (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
        {
            string? dir = Path.GetDirectoryName(fromVirtualPath.Replace('\\', '/'))?.Replace('\\', '/');
            string combined = string.IsNullOrEmpty(dir) ? spec : $"{dir}/{spec}";
            candidates.Add(NormalizeVirtualPath(combined));
        }
        else
        {
            string normalized = NormalizeVirtualPath(spec);
            candidates.Add(normalized);

            // 也支持同目录下无 "./" 前缀的相对引用（如 include "base_defaults.erc"）
            string? dir = Path.GetDirectoryName(fromVirtualPath.Replace('\\', '/'))?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(dir))
            {
                candidates.Add(NormalizeVirtualPath($"{dir}/{spec}"));
            }
        }

        foreach (string cand in candidates)
        {
            if (knownPaths.Contains(cand)) return cand;
            foreach (string ext in new[] { ".ers", ".erc", ".erk" })
            {
                string withExt = cand + ext;
                if (knownPaths.Contains(withExt)) return withExt;
            }
        }

        return null;
    }

    private static string NormalizeVirtualPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg);
        }

        return string.Join('/', stack);
    }

    private static void RegisterConfigSymbolsToCatalog(EraScriptFile ast, HostTypeCatalog catalog)
    {
        catalog.NamedTypes.TryGetValue("Chara", out var charaType);
        foreach (var decl in ast.Declarations)
        {
            if (decl is not ConfigDecl cfg || string.IsNullOrWhiteSpace(cfg.Key)) continue;

            if (cfg.Kind.Equals("trait", StringComparison.OrdinalIgnoreCase))
            {
                catalog.AddTraits(cfg.Key);
            }
            else if (cfg.Kind.Equals("chara", StringComparison.OrdinalIgnoreCase) && charaType is not null)
            {
                catalog.RegisterGlobal(cfg.Key, charaType);
            }
        }
    }

    private static string ComputeOutputLuaRelativePath(string virtualPath, EraFileKind kind)
    {
        string trimmed = virtualPath.TrimStart('/');
        return kind switch
        {
            EraFileKind.Config => Path.ChangeExtension(trimmed, ".erc.lua"),
            EraFileKind.Kojo => Path.ChangeExtension(trimmed, ".erk.lua"),
            _ => Path.ChangeExtension(trimmed, ".lua"),
        };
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
