using EraScript.CodeGen;
using EraScript.Compilation;
using EraScript.Diagnostics;
using EraScript.Semantics;
using EraScript.Workspace.HotReload;

namespace EraScript.Workspace;

/// <summary>
/// 单次增量构建或热重载执行报告。
/// </summary>
public sealed record EraHotReloadResult(
    bool Success,
    IReadOnlyList<string> RecompiledFiles,
    IReadOnlyList<string> CacheHitFiles,
    IReadOnlyList<string> UnchangedFiles,
    IReadOnlyDictionary<string, EraCompileResult> UpdatedUnits,
    IReadOnlyList<EraDiagnostic> Diagnostics)
{
    /// <summary>本轮撤销的已发布路径。重命名时此处记录旧路径，新路径出现在 UpdatedUnits。</summary>
    public IReadOnlyList<string> RemovedFiles { get; init; } = [];
}

/// <summary>跟踪内存源码、执行增量编译，并通过 <see cref="OnUnitReloadedAsync"/> 交付成功的编译单元。</summary>
public sealed class EraHotReloadManager
{
    private readonly EraEmitOptions _options;
    private readonly LuaOutputCache? _cache;
    private readonly ReloadSources _sources;
    private readonly ReloadPlanner _planner;

    public EraHotReloadManager(
        EraCompiler? compiler = null,
        LuaTarget target = LuaTarget.Lua54,
        bool emitAnnotations = false,
        string? diskCacheDirectory = null)
    {
        Compiler = compiler ?? new EraCompiler();
        _planner = new ReloadPlanner(Compiler);
        _sources = new ReloadSources(_planner.MarkChanged);
        _options = EraEmitOptions.ForTarget(target, emitAnnotations);
        if (!string.IsNullOrWhiteSpace(diskCacheDirectory)) _cache = new LuaOutputCache(diskCacheDirectory);
    }

    public EraCompiler Compiler { get; }

    /// <summary>每个受影响文件重新编译成功后触发的热更新回调（用于通知 <c>EraRuntime</c> / <c>EraEngine</c> 替换模块与钩子）。</summary>
    public Func<string, EraCompileResult, CancellationToken, ValueTask>? OnUnitReloadedAsync { get; set; }

    /// <summary>在安装本轮新单元前通知宿主撤销旧路径的模块、挂钩及其他状态。</summary>
    public Func<string, CancellationToken, ValueTask>? OnUnitRemovedAsync { get; set; }

    public IReadOnlyCollection<string> TrackedPaths => _sources.Paths;
    public EraCompileResult? GetUnit(string virtualPath) => _sources.GetUnit(virtualPath);

    /// <summary>注册或更新内存源码，不立即重编；可批量添加后调用 <see cref="BuildInitialAsync"/>。</summary>
    public EraHotReloadManager SetFile(string virtualPath, string source)
    {
        _sources.Set(virtualPath, source);
        return this;
    }

    /// <summary>移除内存中的源码。重复删除无副作用，调用 ApplyChangesAsync 时通知宿主。</summary>
    public EraHotReloadManager RemoveFile(string virtualPath)
    {
        _sources.Remove(virtualPath);
        return this;
    }

    /// <summary>暂存路径变更，保留源码。目标路径已被其他文件占用时不修改任何文件。</summary>
    public EraHotReloadManager RenameFile(string oldPath, string newPath)
    {
        _sources.Rename(oldPath, newPath);
        return this;
    }

    /// <summary>按依赖顺序分析全部源码。只有通过检查后才尝试复用发射产物。</summary>
    public ValueTask<EraHotReloadResult> BuildInitialAsync(CancellationToken ct = default) =>
        BuildAsync(initial: true, ct);

    /// <summary>提交变更并重编旧、新依赖图上受影响的单元。失败单元会在下次提交时重试。</summary>
    public ValueTask<EraHotReloadResult> ApplyChangeAsync(string virtualPath, string newSource, CancellationToken ct = default)
    {
        SetFile(virtualPath, newSource);
        return ApplyChangesAsync(ct);
    }

    /// <summary>提交已暂存的增删和改名，也可单独响应宿主目录或诊断设置变化。</summary>
    public ValueTask<EraHotReloadResult> ApplyChangesAsync(CancellationToken ct = default) =>
        BuildAsync(initial: false, ct);

    private async ValueTask<EraHotReloadResult> BuildAsync(bool initial, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var updated = new Dictionary<string, EraCompileResult>(StringComparer.OrdinalIgnoreCase);
        if (!initial && !_planner.HasPending && _sources.Removed.Count == 0)
            return new(true, [], [], _sources.Paths.ToArray(), updated, []);

        var files = _sources.Parse(Compiler.Catalog, _planner.CatalogChanged, ct);
        var plan = _planner.Prepare(files, initial, path => _sources[path].Reads);
        var removed = await PublishRemovalsAsync(ct);
        var recompiled = new List<string>();
        var cacheHits = new List<string>();
        var diagnostics = new List<EraDiagnostic>();
        foreach (var file in plan.Targets)
        {
            ct.ThrowIfCancellationRequested();
            var result = Compile(file, plan, allowCache: initial, out bool hit);
            _sources[file.Path].Compiled = result;
            updated[file.Path] = result;
            diagnostics.AddRange(result.Diagnostics);
            if (hit) cacheHits.Add(file.Path);
            else recompiled.Add(file.Path);

            if (!result.Success) continue;
            if (OnUnitReloadedAsync is not null) await OnUnitReloadedAsync(file.Path, result, ct);
            _sources.MarkPublished(file.Path);
            _planner.MarkPublished(file.Path);
        }

        var unchanged = _sources.Paths.Where(path => !updated.ContainsKey(path)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(updated.Values.All(r => r.Success), recompiled, cacheHits, unchanged, updated, diagnostics)
        {
            RemovedFiles = removed,
        };
    }

    private async ValueTask<string[]> PublishRemovalsAsync(CancellationToken ct)
    {
        string[] paths = _sources.Removed.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (OnUnitRemovedAsync is not null) await OnUnitRemovedAsync(path, ct);
            _sources.MarkRemoved(path);
        }
        return paths;
    }

    private EraCompileResult Compile(ParsedSource file, ReloadPlan plan, bool allowCache, out bool hit)
    {
        hit = false;
        if (!file.IsValid)
            return new(false, file.Ast, "", new EraSourceMap(file.Path), file.ParseDiagnostics, []);

        var reads = new CatalogReads();
        var analyzer = new FileAnalyzer(Compiler.Catalog, Compiler.DiagnosticOptions)
        {
            Reads = reads,
            Imports = plan.Batch.References.BindImports(file.Ast, path => _sources[path].Compiled?.TypeInfo?.Exports),
            VirtualFilePath = file.Path,
            StrictRelativeImports = true,
        };
        var config = plan.Configs.GetValueOrDefault(file.Path);
        var analysis = analyzer.Analyze(file.Ast, plan.Batch.Diagnostics.For(file.Path), config);
        _sources[file.Path].Reads = reads;
        plan.ConfigDependencies.Link(file.Path, reads, plan.Batch.Changes);
        if (_cache is null || FileAnalysis.BlocksEmission(analysis.Diagnostics, false)) return analysis.Emit(_options);

        var inputs = plan.Batch.Changes.InputsFor(file.Path);
        string key = LuaOutputCache.Key(file.Path, inputs, path => _sources[path].SourceHash, _options, Compiler.Catalog.HostVersion);
        if (allowCache && _cache.TryRead(key, file.Path, out var lua, out var map))
        {
            hit = true;
            return analysis.WithOutput(lua, map);
        }

        var result = analysis.Emit(_options);
        _cache.Write(key, result);
        return result;
    }
}
