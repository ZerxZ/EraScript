using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.LuaInterop;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Workspace;

/// <summary>
/// 借鉴 Jai 语言 <c>compiler_create_workspace</c> 的编译工作台：
/// 支持 <c>.erc</c>（角色/配置）→ <c>.ers</c>（通用脚本）→ <c>.erk</c>（角色口上）三层顺序编译，
/// 自动将 <c>.erc</c> 声明的 <c>trait</c>/<c>chara</c> 注入编译器类型目录，支持消息拦截、动态 <c>AddBuildString</c> 与多格式本地化导出。
/// </summary>
public sealed partial class EraWorkspace
{
    private sealed record BuildInput(string VirtualPath, string Source, EraFileKind FileKind, string? BaseRelativePath = null);

    private sealed class DelegateSourceGenerator(string name, Func<EraGeneratorContext, CancellationToken, ValueTask> run)
        : IAsyncEraSourceGenerator
    {
        public string Name => name;
        public ValueTask ExecuteAsync(EraGeneratorContext context, CancellationToken ct = default) => run(context, ct);
    }

    private sealed class SyncSourceGeneratorAdapter(IEraSourceGenerator inner) : IAsyncEraSourceGenerator
    {
        public string Name => inner.Name;
        public ValueTask ExecuteAsync(EraGeneratorContext context, CancellationToken ct = default)
        {
            inner.Execute(context);
            return ValueTask.CompletedTask;
        }
    }

    private readonly Queue<BuildInput> _pendingConfigs = new();
    private readonly Queue<BuildInput> _pendingScripts = new();
    private readonly Queue<BuildInput> _pendingKojos = new();
    private readonly HashSet<string> _queuedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<EraWorkspaceMessage>> _syncListeners = [];
    private readonly List<Func<EraWorkspaceMessage, CancellationToken, ValueTask>> _asyncListeners = [];
    private readonly List<IAsyncEraSourceGenerator> _generators = [];
    private EraVirtualFileSystem? _autoVirtualFs;

    public string Name { get; }
    public EraWorkspaceOptions Options { get; }
    public EraCompiler Compiler { get; }

    private EraWorkspace(string name, EraWorkspaceOptions? options)
    {
        Name = name;
        Options = options ?? new EraWorkspaceOptions();
        Compiler = new EraCompiler(Options.Catalog ?? HostTypeCatalog.CreateDefault())
        {
            DiagnosticOptions = Options.Diagnostics,
        };
    }

    public static EraWorkspace Create(string name, EraWorkspaceOptions? options = null) =>
        new(name, options);

    /// <summary>为当前工作台绑定自定义沙箱虚拟文件系统（例如纯内存 VFS 或带外部模块挂载的 <see cref="EraVirtualFileSystem"/>）。</summary>
    public EraWorkspace UseFileSystem(IEraFileSystem fileSystem)
    {
        Options.FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _autoVirtualFs = fileSystem as EraVirtualFileSystem;
        return this;
    }

    /// <summary>显式挂载一个外部只读模块目录到 <c>@alias/...</c> 命名空间（未挂载的外部路径默认受 <c>ERA226</c> 拦截）。</summary>
    public EraWorkspace MountExternalModule(string alias, string physicalDirectory)
    {
        var vfs = EnsureCompositeVirtualFileSystem();
        vfs.MountExternalDirectory(alias, physicalDirectory);
        return this;
    }

    /// <summary>显式挂载一个外部只读虚拟文件系统到 <c>@alias/...</c> 命名空间。</summary>
    public EraWorkspace MountExternalModule(string alias, IEraFileSystem externalFileSystem)
    {
        var vfs = EnsureCompositeVirtualFileSystem();
        vfs.MountExternal(alias, externalFileSystem);
        return this;
    }

    /// <summary>获取当前生效的虚拟文件系统（若配置了 <see cref="EraWorkspaceOptions.BaseDirectory"/> 自动构建沙箱牢笼）。</summary>
    public IEraFileSystem? GetEffectiveFileSystem()
    {
        if (Options.FileSystem is not null) return Options.FileSystem;
        if (_autoVirtualFs is null && !string.IsNullOrWhiteSpace(Options.BaseDirectory) && Directory.Exists(Options.BaseDirectory))
        {
            _autoVirtualFs = EraVirtualFileSystem.CreateSandboxedDirectory(Options.BaseDirectory, readOnly: true);
        }

        return _autoVirtualFs;
    }

    private EraVirtualFileSystem EnsureCompositeVirtualFileSystem()
    {
        if (Options.FileSystem is EraVirtualFileSystem existing) return existing;
        if (_autoVirtualFs is not null)
        {
            Options.FileSystem = _autoVirtualFs;
            return _autoVirtualFs;
        }

        var vfs = Options.FileSystem is not null
            ? new EraVirtualFileSystem(Options.FileSystem)
            : !string.IsNullOrWhiteSpace(Options.BaseDirectory) && Directory.Exists(Options.BaseDirectory)
                ? EraVirtualFileSystem.CreateSandboxedDirectory(Options.BaseDirectory, readOnly: true)
                : EraVirtualFileSystem.CreateInMemory(readOnly: false);

        _autoVirtualFs = vfs;
        Options.FileSystem = vfs;
        return vfs;
    }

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
        rc.ApplyDiagnosticsTo(Options.Diagnostics);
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
    /// 注册 EraScript 源代码生成器（纯 C# 零反射），可在编译流水线中扫描 AST 并产出 <c>partial class</c> / 常量等源码。
    /// </summary>
    public EraWorkspace AddGenerator(IEraSourceGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generators.Add(new SyncSourceGeneratorAdapter(generator));
        return this;
    }

    public EraWorkspace AddGenerator(IAsyncEraSourceGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generators.Add(generator);
        return this;
    }

    public EraWorkspace AddGenerator(string name, Action<EraGeneratorContext> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _generators.Add(new DelegateSourceGenerator(name, (ctx, _) =>
        {
            execute(ctx);
            return ValueTask.CompletedTask;
        }));
        return this;
    }

    public EraWorkspace AddAsyncGenerator(string name, Func<EraGeneratorContext, CancellationToken, ValueTask> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _generators.Add(new DelegateSourceGenerator(name, execute));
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
        if (Options.FileSystem is not null && !Path.IsPathRooted(filePath))
        {
            string normalized = Options.FileSystem.NormalizePath(filePath);
            string vfsSource = Options.FileSystem.ReadAllText(normalized);
            return AddBuildString(virtualPath ?? normalized, vfsSource);
        }

        string resolved = ResolvePath(filePath);
        string source = File.ReadAllText(resolved);
        string baseRel = ComputeVirtualPath(resolved);
        string vpath = virtualPath ?? baseRel;
        return AddBuildStringCore(vpath, source, baseRel);
    }

    /// <summary>
    /// 批量扫描目录下所有源码文件并加入工作台。
    /// 当 <paramref name="searchPattern"/> 为 <c>null</c> 或 <c>"*"</c> 时，自动发现全部 <c>.erc</c>、<c>.erk</c> 与 <c>.ers</c> 文件。
    /// </summary>
    public EraWorkspace AddBuildDirectory(string directoryPath, string? searchPattern = null, bool recursive = true)
    {
        if (Options.FileSystem is not null && !Path.IsPathRooted(directoryPath))
        {
            string vdir = Options.FileSystem.NormalizePath(directoryPath);
            if (!Options.FileSystem.DirectoryExists(vdir))
            {
                throw new DirectoryNotFoundException($"工作台 '{Name}' 在虚拟文件系统中找不到源码目录: {vdir}");
            }

            string pattern = string.IsNullOrWhiteSpace(searchPattern) ? "*" : searchPattern;
            foreach (string vfile in Options.FileSystem.EnumerateFiles(vdir, pattern, recursive))
            {
                if ((string.IsNullOrWhiteSpace(searchPattern) || searchPattern == "*") &&
                    !EraFileKindExtensions.IsSupportedExtension(vfile))
                {
                    continue;
                }

                AddBuildString(vfile, Options.FileSystem.ReadAllText(vfile));
            }

            return this;
        }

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

    /// <summary>仅扫描角色与静态数据目录（<c>*.erc</c>）。</summary>
    public EraWorkspace AddDataDirectory(string directoryPath, bool recursive = true) =>
        AddBuildDirectory(directoryPath, "*.erc", recursive);

    /// <summary>仅扫描角色与静态数据目录（<c>*.erc</c>，<see cref="AddDataDirectory"/> 的兼容别名）。</summary>
    public EraWorkspace AddConfigDirectory(string directoryPath, bool recursive = true) =>
        AddDataDirectory(directoryPath, recursive);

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
    public EraWorkspace AddBuildString(string virtualPath, string source) =>
        AddBuildStringCore(virtualPath, source, baseRelativePath: null);

    private EraWorkspace AddBuildStringCore(string virtualPath, string source, string? baseRelativePath)
    {
        string normalized = virtualPath.Replace('\\', '/');
        if (_queuedPaths.Add(normalized))
        {
            var kind = EraFileKindExtensions.FromFilePath(normalized);
            var item = new BuildInput(normalized, source, kind, baseRelativePath?.Replace('\\', '/'));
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
        var ownConfigDefaults = new Dictionary<string, List<ConfigEntry>>(StringComparer.OrdinalIgnoreCase);
        var resetConfigDefaultsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allParsedAsts = new List<EraScriptFile>();
        var allGeneratedSources = new List<EraGeneratedSource>();
        bool generatorsExecuted = false;

        async ValueTask EmitAsync(EraWorkspaceMessage msg)
        {
            messageLog.Add(msg);
            foreach (var l in _syncListeners) l(msg);
            foreach (var al in _asyncListeners) await al(msg, ct);
        }

        async ValueTask<List<EraGeneratedSource>> RunSourceGeneratorsAsync(
            IReadOnlyList<EraScriptFile> currentAsts,
            CancellationToken token)
        {
            generatorsExecuted = true;
            await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "SourceGenerate"));

            var genCtx = new EraGeneratorContext(Name, Options.ComptimeDefines, currentAsts);
            foreach (var gen in _generators)
            {
                token.ThrowIfCancellationRequested();
                genCtx.SetCurrentGenerator(gen.Name);
                await gen.ExecuteAsync(genCtx, token);
            }

            foreach (var d in Options.Diagnostics.Filter(genCtx.Diagnostics))
            {
                allDiagnostics.Add(d);
                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: d.Span.FilePath, Diagnostic: d));
            }

            var added = new List<EraGeneratedSource>(genCtx.GeneratedSources.Count);
            foreach (var gs in genCtx.GeneratedSources)
            {
                allGeneratedSources.Add(gs);
                added.Add(gs);

                if (Options.EmitGeneratedSources && !string.IsNullOrWhiteSpace(Options.OutputDirectory))
                {
                    string outPath = Path.Combine(Options.OutputDirectory, gs.VirtualPath.Replace('/', Path.DirectorySeparatorChar));
                    string? outDir = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
                    await File.WriteAllTextAsync(outPath, gs.Source, token);
                }

                await EmitAsync(new EraWorkspaceMessage(
                    EraWorkspaceMessageKind.SourceGenerated,
                    Name,
                    FilePath: gs.VirtualPath,
                    Phase: gs.GeneratorName,
                    FileKind: gs.FileKind));
            }

            return added;
        }

        await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "Compile"));

        EraFileKind? currentPhaseKind = null;

        // 持续按 .erc -> .ers -> .erk 分层消费队列：层内先解析、执行源代码生成器与 partial 合并，再按 import/include 依赖图拓扑排序！
        while (true)
        {
            // 若没有待编译的 .erc / .ers，且源代码生成器尚未运行，在进入 .erk 或结束前运行一次（支持纯 .erc 项目生成 .ers！）
            if (_pendingConfigs.Count == 0 && _pendingScripts.Count == 0 && !generatorsExecuted && _generators.Count > 0)
            {
                var generated = await RunSourceGeneratorsAsync(allParsedAsts, ct);
                foreach (var gs in generated)
                {
                    AddBuildString(gs.VirtualPath, gs.Source);
                }
            }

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

            // 1.5 在 .ers 层解析完毕后立即执行所有注册的源代码生成器，使生成的 partial class / 常量无缝进入本批 partial 合并与类型检查！
            if (batchKind == EraFileKind.Script && !generatorsExecuted && _generators.Count > 0)
            {
                var snapshotAsts = new List<EraScriptFile>(allParsedAsts.Count + parsedNodes.Count);
                snapshotAsts.AddRange(allParsedAsts);
                foreach (var (_, ast, parseDiags) in parsedNodes)
                {
                    if (ast is not null && parseDiags.Count == 0) snapshotAsts.Add(ast);
                }

                var generated = await RunSourceGeneratorsAsync(snapshotAsts, ct);
                foreach (var gs in generated)
                {
                    if (gs.FileKind == EraFileKind.Script)
                    {
                        if (_queuedPaths.Add(gs.VirtualPath))
                        {
                            var genInput = new BuildInput(gs.VirtualPath, gs.Source, gs.FileKind);
                            await EmitAsync(new EraWorkspaceMessage(
                                EraWorkspaceMessageKind.FileAdded,
                                Name,
                                FilePath: genInput.VirtualPath,
                                FileKind: genInput.FileKind));
                            var (gAst, gDiags) = EraParser.Parse(genInput.Source, genInput.VirtualPath, Compiler.Catalog);
                            parsedNodes.Add((genInput, gAst, gDiags));
                            batchPathSet.Add(genInput.VirtualPath);
                        }
                    }
                    else
                    {
                        AddBuildString(gs.VirtualPath, gs.Source);
                    }
                }
            }

            // 1.6 跨文件 / 单文件 partial class / interface / enum 合并（在拓扑排序与类型检查前完成）
            var partialDiagsByPath = new Dictionary<string, List<EraDiagnostic>>(StringComparer.OrdinalIgnoreCase);
            if (batchKind == EraFileKind.Script)
            {
                var validIndices = new List<int>(parsedNodes.Count);
                var validAsts = new List<EraScriptFile>(parsedNodes.Count);
                for (int i = 0; i < parsedNodes.Count; i++)
                {
                    if (parsedNodes[i].Ast is { } validAst && parsedNodes[i].ParseDiags.Count == 0)
                    {
                        validIndices.Add(i);
                        validAsts.Add(validAst);
                    }
                }

                if (validAsts.Count > 0)
                {
                    var mergeRes = EraPartialMerger.MergeFiles(validAsts);
                    for (int k = 0; k < validIndices.Count; k++)
                    {
                        int origIdx = validIndices[k];
                        parsedNodes[origIdx] = (parsedNodes[origIdx].Input, mergeRes.Files[k], parsedNodes[origIdx].ParseDiags);
                    }

                    foreach (var d in mergeRes.Diagnostics)
                    {
                        string key = d.Span.FilePath;
                        if (!partialDiagsByPath.TryGetValue(key, out var list))
                        {
                            list = [];
                            partialDiagsByPath[key] = list;
                        }

                        list.Add(d);
                    }
                }
            }

            // 收集本层有效 AST，供后续阶段或生成器查询
            foreach (var (_, ast, parseDiags) in parsedNodes)
            {
                if (ast is not null && parseDiags.Count == 0) allParsedAsts.Add(ast);
            }

            // 2. 构建本层 import / include 依赖图，检测循环依赖（ERA220）并拓扑排序
            var knownPaths = new HashSet<string>(compiledExports.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var p in batchPathSet) knownPaths.Add(p);
            foreach (var p in resolvedConfigDefaults.Keys) knownPaths.Add(p);

            var (orderedIndices, cycleDiagsByPath) = OrderBatchByDependencies(
                parsedNodes,
                batchPathSet,
                knownPaths,
                autoIncludeConfigDefaults: batchKind == EraFileKind.Config && Options.AutoIncludeConfigDefaults);

            // 2.5 .erc 批次预登记：先收集全部文件级 defaults、const 类型与实体定义（支持 extends 继承展开），
            //     再统一注册到目录并执行跨文件重复键/重复 ID/断链引用校验（ERA228 / ERA229）
            IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? resolvedEntityBaseEntries = null;
            var configCrossRefDiagsByPath = new Dictionary<string, List<EraDiagnostic>>(StringComparer.OrdinalIgnoreCase);
            if (batchKind == EraFileKind.Config)
            {
                // 预计算每个 .erc 文件继承后的 defaults（按拓扑顺序，支持祖先 _defaults.erc 自动继承与多层 includes）
                var preResolvedDefaults = new Dictionary<string, List<ConfigEntry>>(resolvedConfigDefaults, StringComparer.OrdinalIgnoreCase);
                var preOwnDefaults = new Dictionary<string, List<ConfigEntry>>(ownConfigDefaults, StringComparer.OrdinalIgnoreCase);
                var preResetPaths = new HashSet<string>(resetConfigDefaultsPaths, StringComparer.OrdinalIgnoreCase);
                var inheritance = new EraConfigInheritance();
                var derivedEntities = new Dictionary<(string Kind, string Key), (ConfigDecl Decl, List<ConfigEntry> Defaults)>();

                foreach (int idx in orderedIndices)
                {
                    var (preInput, preAst, preDiags) = parsedNodes[idx];
                    if (preAst is null || preDiags.Count > 0) continue;

                    if (HasResetInheritedDefaults(preAst))
                    {
                        preResetPaths.Add(preInput.VirtualPath);
                    }

                    var (inh, explicitInh) = CollectInheritedDefaults(
                        preInput.VirtualPath,
                        preAst,
                        preResolvedDefaults,
                        preOwnDefaults,
                        preResetPaths,
                        Options.AutoIncludeConfigDefaults);
                    var runningDefaults = new List<ConfigEntry>(inh);
                    var ownAndExplicit = new List<ConfigEntry>(explicitInh);
                    var constTypes = CollectFileConstTypes(preAst);
                    foreach (var d in preAst.Declarations)
                    {
                        if (d is DefaultsDecl def)
                        {
                            EraConfigValues.AppendDefaults(runningDefaults, def);
                            EraConfigValues.AppendDefaults(ownAndExplicit, def);
                        }
                        else if (d is ConfigDecl cfg)
                        {
                            inheritance.Add(cfg);
                            if (!string.IsNullOrWhiteSpace(cfg.Key) && cfg.Entries.Any(e => e.Key == "extends"))
                                derivedEntities.TryAdd((cfg.Kind.ToLowerInvariant(), cfg.Key), (cfg, [.. runningDefaults]));

                            Compiler.Catalog.RegisterConfigSchema(cfg, runningDefaults, constTypes);
                        }
                    }

                    if (ownAndExplicit.Count > 0) preOwnDefaults[preInput.VirtualPath] = ownAndExplicit;
                    if (runningDefaults.Count > 0) preResolvedDefaults[preInput.VirtualPath] = runningDefaults;
                }

                // 展开实体级 extends("base_key") 继承链，并复写强类型 Schema
                resolvedEntityBaseEntries = inheritance.Resolve(
                    d => AddWorkspaceDiag(configCrossRefDiagsByPath, d.Span.FilePath, d), requireKnownBase: true);
                foreach (var (key, chain) in resolvedEntityBaseEntries)
                {
                    var (declaration, defaults) = derivedEntities[key];
                    defaults.AddRange(chain);
                    Compiler.Catalog.RegisterConfigSchema(declaration, defaults);
                }

                // 工作区级 .erc 唯一性与跨实体断链校验（重复键/重复 id 报 ERA228，悬空引用报 ERA229）
                ValidateWorkspaceConfigIntegrity(orderedIndices, parsedNodes, Compiler.Catalog, configCrossRefDiagsByPath);
            }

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

                await EmitAsync(new EraWorkspaceMessage(EraWorkspaceMessageKind.FileParsed, Name, FilePath: input.VirtualPath, Ast: ast, FileKind: input.FileKind));

                // 为本文件构造局部 import 路径 -> 已编译模块导出的精确映射（自动从 VFS 推导 .lua 与外部挂载 @alias 模块）
                var activeFs = GetEffectiveFileSystem();
                string boundaryPath = input.BaseRelativePath ?? input.VirtualPath;
                var fileImportedModules = BuildFileImportMap(input.VirtualPath, boundaryPath, ast, compiledExports, activeFs);

                var checker = new EraTypeChecker(
                    Compiler.Catalog,
                    Options.ComptimeDefines,
                    Options.StrictFileSeparation,
                    fileImportedModules,
                    strictRelativeImports: true,
                    fileSystem: activeFs,
                    enforceWorkspaceBoundary: Options.EnforceWorkspaceImportBoundary,
                    virtualFilePath: boundaryPath);
                var typeResult = checker.Check(ast);

                var (ptEntries, ptDiags) = ParaTranzExtractor.Extract(ast, typeResult, Compiler.Catalog);
                var fileDiags = new List<EraDiagnostic>(typeResult.Diagnostics.Count + ptDiags.Count);
                if (partialDiagsByPath.TryGetValue(input.VirtualPath, out var pDiags))
                {
                    fileDiags.AddRange(pDiags);
                }

                if (cycleDiagsByPath.TryGetValue(input.VirtualPath, out var cycleDiags))
                {
                    fileDiags.AddRange(cycleDiags);
                }

                if (configCrossRefDiagsByPath.TryGetValue(input.VirtualPath, out var crossDiags))
                {
                    fileDiags.AddRange(crossDiags);
                }

                // 静态合并 .erc 祖先自动默认（_defaults.erc / defaults.erc）、显式 include 与多级 defaults
                if (HasResetInheritedDefaults(ast))
                {
                    resetConfigDefaultsPaths.Add(input.VirtualPath);
                }

                var (inheritedDefaults, explicitInheritedDefaults) = CollectInheritedDefaults(
                    input.VirtualPath,
                    ast,
                    resolvedConfigDefaults,
                    ownConfigDefaults,
                    resetConfigDefaultsPaths,
                    batchKind == EraFileKind.Config && Options.AutoIncludeConfigDefaults);
                if (batchKind == EraFileKind.Config)
                    EraConfigValidation.ValidateFile(ast, Compiler.Catalog.ConfigDesugarCatalog, inheritedDefaults,
                        resolvedEntityBaseEntries, fileDiags.Add);
                fileDiags.AddRange(typeResult.Diagnostics);
                fileDiags.AddRange(ptDiags);
                fileDiags = Options.Diagnostics.Filter(fileDiags);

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

                var combinedDefaults = new List<ConfigEntry>(inheritedDefaults);
                var ownDefaults = new List<ConfigEntry>(explicitInheritedDefaults);
                foreach (var decl in ast.Declarations)
                {
                    if (decl is DefaultsDecl def)
                    {
                        EraConfigValues.AppendDefaults(combinedDefaults, def);
                        EraConfigValues.AppendDefaults(ownDefaults, def);
                    }
                }

                if (ownDefaults.Count > 0)
                {
                    ownConfigDefaults[input.VirtualPath] = ownDefaults;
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
                    inheritedDefaults.Count > 0 ? inheritedDefaults : null,
                    resolvedEntityBaseEntries);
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
            emittedLuaRcPath,
            allGeneratedSources);
    }

    /// <summary>
    /// 执行全量静态校验与符号/诊断覆盖率统计（不向磁盘写出任何 <c>.lua</c> / 本地化 / 元数据文件），
    /// 适用于 CI 门禁、大型项目体检与一键回归验证。
    /// </summary>
    public async ValueTask<EraWorkspaceCheckReport> CheckAsync(CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool prevEmitLua = Options.EmitLuaFiles;
        bool prevEmitGen = Options.EmitGeneratedSources;
        bool prevEmitMeta = Options.EmitMetaLuaFile;
        bool prevEmitRc = Options.EmitLuaRcJson;
        var prevLoc = Options.ExportLocalizationFormats.ToArray();

        Options.EmitLuaFiles = false;
        Options.EmitGeneratedSources = false;
        Options.EmitMetaLuaFile = false;
        Options.EmitLuaRcJson = false;
        Options.ExportLocalizationFormats.Clear();

        EraWorkspaceBuildResult build;
        try
        {
            build = await BuildAsync(ct);
        }
        finally
        {
            Options.EmitLuaFiles = prevEmitLua;
            Options.EmitGeneratedSources = prevEmitGen;
            Options.EmitMetaLuaFile = prevEmitMeta;
            Options.EmitLuaRcJson = prevEmitRc;
            foreach (var f in prevLoc) Options.ExportLocalizationFormats.Add(f);
        }

        sw.Stop();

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
            Name,
            build.Success,
            sw.ElapsedMilliseconds,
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
