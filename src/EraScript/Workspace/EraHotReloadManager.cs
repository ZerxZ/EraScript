using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Parsing;
using EraScript.Semantics;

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
    IReadOnlyList<EraDiagnostic> Diagnostics);

/// <summary>
/// 增量编译与热重载管理器（单一职责）：
/// 1. 维护文件依赖 DAG（<c>import</c> / <c>include</c> / 祖先 <c>_defaults.erc</c>），修改单个文件仅重编受影响的脏子图；
/// 2. 支持 SHA-256 持久化磁盘缓存（<c>.lua</c> + <c>.sourcemap.json</c>），冷启动毫秒级命中；
/// 3. 提供 <see cref="OnUnitReloadedAsync"/> 回调与运行时联动，热替换导出模块与 <c>@Attribute</c> 钩子同时保留运行期状态。
/// </summary>
public sealed class EraHotReloadManager
{
    private sealed class TrackedUnit
    {
        public required string VirtualPath { get; init; }
        public required string Source { get; set; }
        public required string ContentHash { get; set; }
        public EraScriptFile? Ast { get; set; }
        public EraCompileResult? Compiled { get; set; }
        public EraModuleExports? Exports { get; set; }
        public List<string> DirectDependencies { get; set; } = [];
    }

    private sealed record CachedSourceMapDto(
        string SourceFile,
        Dictionary<int, int> LineMap,
        Dictionary<string, string>? IdentMap);

    private readonly EraCompiler _compiler;
    private readonly LuaTarget _target;
    private readonly bool _emitAnnotations;
    private readonly string? _diskCacheDirectory;
    private readonly Dictionary<string, TrackedUnit> _units = new(StringComparer.OrdinalIgnoreCase);

    public EraHotReloadManager(
        EraCompiler? compiler = null,
        LuaTarget target = LuaTarget.Lua54,
        bool emitAnnotations = false,
        string? diskCacheDirectory = null)
    {
        _compiler = compiler ?? new EraCompiler();
        _target = target;
        _emitAnnotations = emitAnnotations;
        _diskCacheDirectory = string.IsNullOrWhiteSpace(diskCacheDirectory) ? null : diskCacheDirectory;
        if (_diskCacheDirectory is not null)
        {
            Directory.CreateDirectory(_diskCacheDirectory);
        }
    }

    public EraCompiler Compiler => _compiler;

    /// <summary>每个受影响文件重新编译成功后触发的热更新回调（用于通知 <c>EraRuntime</c> / <c>EraEngine</c> 替换模块与钩子）。</summary>
    public Func<string, EraCompileResult, CancellationToken, ValueTask>? OnUnitReloadedAsync { get; set; }

    public IReadOnlyCollection<string> TrackedPaths => _units.Keys;

    public EraCompileResult? GetUnit(string virtualPath) =>
        _units.TryGetValue(NormalizePath(virtualPath), out var unit) ? unit.Compiled : null;

    /// <summary>注册或更新内存源码，不立即重编；可批量添加后调用 <see cref="BuildInitialAsync"/>。</summary>
    public EraHotReloadManager SetFile(string virtualPath, string source)
    {
        string norm = NormalizePath(virtualPath);
        string hash = ComputeCacheKey(norm, source);
        if (_units.TryGetValue(norm, out var existing))
        {
            existing.Source = source;
            existing.ContentHash = hash;
        }
        else
        {
            _units[norm] = new TrackedUnit
            {
                VirtualPath = norm,
                Source = source,
                ContentHash = hash,
            };
        }

        return this;
    }

    /// <summary>
    /// 首次全量构建：按依赖 DAG 拓扑排序编译所有已跟踪文件，命中 SHA-256 磁盘缓存的单元直接复用已编译 Lua 与 SourceMap。
    /// </summary>
    public async ValueTask<EraHotReloadResult> BuildInitialAsync(CancellationToken ct = default)
    {
        var allPaths = new HashSet<string>(_units.Keys, StringComparer.OrdinalIgnoreCase);
        RebuildDependencies(allPaths);
        var order = TopologicalSort(allPaths);
        return await CompileSubsetAsync(order, allowDiskCache: true, ct);
    }

    /// <summary>
    /// 应用单文件变更并仅增量重编受影响的脏子图（变更节点 + 传递依赖它的下游节点），未受影响文件零重编。
    /// </summary>
    public async ValueTask<EraHotReloadResult> ApplyChangeAsync(
        string virtualPath,
        string newSource,
        CancellationToken ct = default)
    {
        string norm = NormalizePath(virtualPath);
        string newHash = ComputeCacheKey(norm, newSource);

        if (_units.TryGetValue(norm, out var existing) &&
            existing.Compiled is not null &&
            string.Equals(existing.ContentHash, newHash, StringComparison.Ordinal))
        {
            return new EraHotReloadResult(
                Success: true,
                RecompiledFiles: [],
                CacheHitFiles: [],
                UnchangedFiles: _units.Keys.ToArray(),
                UpdatedUnits: new Dictionary<string, EraCompileResult>(StringComparer.OrdinalIgnoreCase),
                Diagnostics: []);
        }

        SetFile(norm, newSource);

        // 重建变更文件的依赖边并收集传递受影响集合
        RebuildDependencies([norm]);
        var dirtySet = CollectDirtyClosure(norm);
        var orderedDirty = TopologicalSort(dirtySet);

        return await CompileSubsetAsync(orderedDirty, allowDiskCache: false, ct);
    }

    private async ValueTask<EraHotReloadResult> CompileSubsetAsync(
        List<string> orderedTargets,
        bool allowDiskCache,
        CancellationToken ct)
    {
        var recompiled = new List<string>();
        var cacheHits = new List<string>();
        var updated = new Dictionary<string, EraCompileResult>(StringComparer.OrdinalIgnoreCase);
        var allDiagnostics = new List<EraDiagnostic>();
        var targetSet = new HashSet<string>(orderedTargets, StringComparer.OrdinalIgnoreCase);
        bool allSuccess = true;

        foreach (string path in orderedTargets)
        {
            ct.ThrowIfCancellationRequested();
            var unit = _units[path];
            var fileKind = EraFileKindExtensions.FromFilePath(path);

            // 尝试从持久化磁盘缓存命中（仅当该文件没有依赖本次变更的脏上游时）
            if (allowDiskCache && TryLoadFromDiskCache(unit, out var cachedResult))
            {
                unit.Compiled = cachedResult;
                // 若为模块导出方，仍需一次轻量类型推导同步 Exports（或仅对 .ers 解析 AST 导出）
                EnsureExportsPopulated(unit);
                cacheHits.Add(path);
                updated[path] = cachedResult;
                if (OnUnitReloadedAsync is not null)
                {
                    await OnUnitReloadedAsync(path, cachedResult, ct);
                }

                continue;
            }

            var importMap = BuildImportMap(unit);
            var (ast, parseDiags) = EraParser.Parse(unit.Source, path, _compiler.Catalog);
            unit.Ast = ast;

            if (ast is null || parseDiags.Count > 0)
            {
                var failed = new EraCompileResult(false, ast, "", new EraSourceMap(path), parseDiags, []);
                unit.Compiled = failed;
                allSuccess = false;
                allDiagnostics.AddRange(parseDiags);
                recompiled.Add(path);
                updated[path] = failed;
                continue;
            }

            if (fileKind == EraFileKind.Config)
            {
                foreach (var d in ast.Declarations)
                {
                    if (d is ConfigDecl cfg) _compiler.Catalog.RegisterConfigSchema(cfg);
                }
            }

            var checker = new EraTypeChecker(_compiler.Catalog, importedModules: importMap, virtualFilePath: path);
            var typeResult = checker.Check(ast);
            unit.Exports = typeResult.Exports;

            if (typeResult.HasErrors)
            {
                var failed = new EraCompileResult(false, ast, "", new EraSourceMap(path), typeResult.Diagnostics, [], typeResult);
                unit.Compiled = failed;
                allSuccess = false;
                allDiagnostics.AddRange(typeResult.Diagnostics);
                recompiled.Add(path);
                updated[path] = failed;
                continue;
            }

            var (luaCode, sourceMap) = LuaEmitter.Emit(
                ast,
                typeResult,
                EraEmitOptions.ForTarget(_target, _emitAnnotations));

            var ok = new EraCompileResult(true, ast, luaCode, sourceMap, typeResult.Diagnostics, [], typeResult);
            unit.Compiled = ok;
            allDiagnostics.AddRange(typeResult.Diagnostics);
            recompiled.Add(path);
            updated[path] = ok;

            SaveToDiskCache(unit, ok);

            if (OnUnitReloadedAsync is not null)
            {
                await OnUnitReloadedAsync(path, ok, ct);
            }
        }

        var unchanged = _units.Keys
            .Where(k => !targetSet.Contains(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new EraHotReloadResult(allSuccess, recompiled, cacheHits, unchanged, updated, allDiagnostics);
    }

    private void EnsureExportsPopulated(TrackedUnit unit)
    {
        if (unit.Exports is not null) return;
        var (ast, diags) = EraParser.Parse(unit.Source, unit.VirtualPath, _compiler.Catalog);
        unit.Ast = ast;
        if (ast is null || diags.Count > 0) return;

        var checker = new EraTypeChecker(_compiler.Catalog, importedModules: BuildImportMap(unit), virtualFilePath: unit.VirtualPath);
        unit.Exports = checker.Check(ast).Exports;
    }

    private Dictionary<string, EraModuleExports> BuildImportMap(TrackedUnit unit)
    {
        var map = new Dictionary<string, EraModuleExports>(StringComparer.OrdinalIgnoreCase);
        if (unit.Ast is null)
        {
            var (parsed, _) = EraParser.Parse(unit.Source, unit.VirtualPath);
            unit.Ast = parsed;
        }

        if (unit.Ast is null) return map;

        foreach (var decl in unit.Ast.Declarations)
        {
            if (decl is not ImportDecl imp) continue;
            string? resolved = ResolveTrackedPath(unit.VirtualPath, imp.ModulePath);
            if (resolved is not null && _units.TryGetValue(resolved, out var dep) && dep.Exports is not null)
            {
                map[imp.ModulePath] = dep.Exports;
                map[resolved] = dep.Exports;
            }
        }

        return map;
    }

    private void RebuildDependencies(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (!_units.TryGetValue(path, out var unit)) continue;
            var (ast, _) = EraParser.Parse(unit.Source, path, _compiler.Catalog);
            unit.Ast = ast;

            var deps = new List<string>();
            if (ast is not null)
            {
                foreach (var decl in ast.Declarations)
                {
                    string? spec = decl switch
                    {
                        ImportDecl imp => imp.ModulePath,
                        IncludeDecl inc => inc.Path,
                        _ => null,
                    };
                    if (spec is null) continue;
                    string? resolved = ResolveTrackedPath(path, spec);
                    if (resolved is not null && !deps.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                    {
                        deps.Add(resolved);
                    }
                }
            }

            unit.DirectDependencies = deps;
        }
    }

    private HashSet<string> CollectDirtyClosure(string changedPath)
    {
        // 构造反向依赖邻接表：dep -> dependents
        var reverse = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _units)
        {
            foreach (string dep in kv.Value.DirectDependencies)
            {
                if (!reverse.TryGetValue(dep, out var list))
                {
                    list = [];
                    reverse[dep] = list;
                }

                list.Add(kv.Key);
            }
        }

        var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { changedPath };
        var queue = new Queue<string>();
        queue.Enqueue(changedPath);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!reverse.TryGetValue(cur, out var dependents)) continue;
            foreach (string d in dependents)
            {
                if (dirty.Add(d)) queue.Enqueue(d);
            }
        }

        return dirty;
    }

    private List<string> TopologicalSort(HashSet<string> subset)
    {
        // 按层优先级（.erc -> .ers -> .erk）+ 依赖入度 Kahn 排序
        var nodes = subset
            .OrderBy(p => EraFileKindExtensions.FromFilePath(p) switch
            {
                EraFileKind.Config => 0,
                EraFileKind.Script => 1,
                _ => 2,
            })
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in nodes)
        {
            inDegree[p] = 0;
            dependents[p] = [];
        }

        foreach (string p in nodes)
        {
            foreach (string dep in _units[p].DirectDependencies)
            {
                if (!subset.Contains(dep)) continue;
                dependents[dep].Add(p);
                inDegree[p]++;
            }
        }

        var ready = new Queue<string>(nodes.Where(p => inDegree[p] == 0));
        var ordered = new List<string>(nodes.Count);
        while (ready.Count > 0)
        {
            string cur = ready.Dequeue();
            ordered.Add(cur);
            foreach (string next in dependents[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0) ready.Enqueue(next);
            }
        }

        // 兜底（防止环路丢失节点）
        if (ordered.Count < nodes.Count)
        {
            foreach (string p in nodes)
            {
                if (!ordered.Contains(p, StringComparer.OrdinalIgnoreCase)) ordered.Add(p);
            }
        }

        return ordered;
    }

    private string? ResolveTrackedPath(string fromPath, string rawSpecifier)
    {
        string spec = rawSpecifier.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(spec)) return null;

        string? dir = Path.GetDirectoryName(fromPath)?.Replace('\\', '/');
        string candidate = (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
            ? NormalizePath(string.IsNullOrEmpty(dir) ? spec : $"{dir}/{spec}")
            : NormalizePath(spec);

        if (_units.ContainsKey(candidate)) return candidate;
        foreach (string ext in new[] { ".ers", ".erc", ".erk" })
        {
            if (_units.ContainsKey(candidate + ext)) return candidate + ext;
        }

        if (!string.IsNullOrEmpty(dir))
        {
            string sibling = NormalizePath($"{dir}/{spec}");
            if (_units.ContainsKey(sibling)) return sibling;
        }

        return null;
    }

    private string ComputeCacheKey(string virtualPath, string source)
    {
        string payload = $"{_target}|{_emitAnnotations}|{_compiler.Catalog.Version}|{virtualPath}|{source}";
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private bool TryLoadFromDiskCache(TrackedUnit unit, out EraCompileResult result)
    {
        result = null!;
        if (_diskCacheDirectory is null) return false;

        string luaPath = Path.Combine(_diskCacheDirectory, $"{unit.ContentHash}.lua");
        string mapPath = Path.Combine(_diskCacheDirectory, $"{unit.ContentHash}.map.json");
        if (!File.Exists(luaPath) || !File.Exists(mapPath)) return false;

        try
        {
            string luaCode = File.ReadAllText(luaPath, Encoding.UTF8);
            var dto = JsonSerializer.Deserialize<CachedSourceMapDto>(File.ReadAllText(mapPath, Encoding.UTF8));
            var sourceMap = new EraSourceMap(dto?.SourceFile ?? unit.VirtualPath);
            if (dto is not null)
            {
                string srcFile = dto.SourceFile ?? unit.VirtualPath;
                foreach (var kv in dto.LineMap)
                {
                    sourceMap.AddMapping(kv.Key, new SourceSpan(srcFile, kv.Value, 1, 0));
                }

                if (dto.IdentMap is not null)
                {
                    foreach (var kv in dto.IdentMap) sourceMap.AddIdentifierMapping(kv.Key, kv.Value);
                }
            }

            result = new EraCompileResult(true, null, luaCode, sourceMap, [], []);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SaveToDiskCache(TrackedUnit unit, EraCompileResult ok)
    {
        if (_diskCacheDirectory is null || !ok.Success) return;
        try
        {
            string luaPath = Path.Combine(_diskCacheDirectory, $"{unit.ContentHash}.lua");
            string mapPath = Path.Combine(_diskCacheDirectory, $"{unit.ContentHash}.map.json");
            File.WriteAllText(luaPath, ok.LuaCode, Encoding.UTF8);
            var lineMap = new Dictionary<int, int>(ok.SourceMap.LineMappings.Count);
            foreach (var kv in ok.SourceMap.LineMappings)
            {
                lineMap[kv.Key] = kv.Value.Line;
            }

            var dto = new CachedSourceMapDto(
                ok.SourceMap.FilePath,
                lineMap,
                new Dictionary<string, string>(ok.SourceMap.IdentifierMappings, StringComparer.Ordinal));
            File.WriteAllText(mapPath, JsonSerializer.Serialize(dto), Encoding.UTF8);
        }
        catch
        {
        }
    }

    private static string NormalizePath(string path)
    {
        var segs = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segs.Length);
        foreach (string s in segs)
        {
            if (s == ".") continue;
            if (s == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(s);
        }

        return string.Join('/', stack);
    }
}
