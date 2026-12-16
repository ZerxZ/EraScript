using System.Text.Json;
using System.Text.Json.Serialization;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime.Abstractions;
using EraScript.Semantics;
using EraScript.Workspace;

namespace EraScript.Modding;

/// <summary>Mod 依赖条目（支持最低版本要求与可选弱依赖）。</summary>
public sealed record EraModDependency(
    string ModId,
    string? MinVersion = null,
    bool Optional = false);

/// <summary>针对不受信任第三方 Mod（如 Steam 创意工坊）的默认安全沙箱配额。</summary>
public sealed class EraModSandboxProfile
{
    public long MaxStepsPerExecution { get; set; } = 250_000;
    public int TimeoutMs { get; set; } = 3_000;
    public long MaxFileSizeBytes { get; set; } = 4L * 1024 * 1024;

    public EraSandboxLimits ToSandboxLimits() => new(
        MaxSteps: MaxStepsPerExecution,
        ExecutionTimeout: TimeSpan.FromMilliseconds(Math.Max(100, TimeoutMs)));

    public EraFileSystemOptions ToFileSystemOptions() => new()
    {
        MaxFileSizeBytes = MaxFileSizeBytes,
        BlockSymlinkEscape = true,
        EnforceAllowedExtensions = true,
    };
}

/// <summary>
/// Steam 创意工坊 / 本地 Mod 清单模型（支持从 <c>mod.json</c> 或 <c>mod.erc</c> 声明式加载，由 <c>[EraConfig("mod")]</c> 零反射水合，零引擎/Steam SDK 耦合）。
/// </summary>
[EraConfig("mod", AllowExtends = false, Description = "声明社区 Mod 包清单配置块。")]
public sealed partial class EraModManifest
{
    [EraConfigKey]
    public string Id { get; set; } = "";

    [EraConfigField(Description = "设置 Mod 显示名称", Snippet = "set_name(\"${1:Mod 名称}\")")]
    public string Name { get; set; } = "";

    [EraConfigField(Description = "设置 Mod 版本号（SemVer）", Snippet = "set_version(\"${1:1.0.0}\")")]
    public string Version { get; set; } = "0.1.0";

    [EraConfigField(Description = "设置 Mod 作者署名", Snippet = "set_author(\"${1:作者}\")")]
    public string Author { get; set; } = "";

    [EraName("desc")]
    [EraConfigField(Aliases = ["description"], Description = "设置 Mod 简介说明", Snippet = "set_desc(\"${1:Mod 说明}\")")]
    public string Description { get; set; } = "";

    [EraConfigField(Description = "设置兼容的最低宿主游戏版本号", Snippet = "set_min_game_version(\"${1:0.2.0}\")")]
    public string? MinGameVersion { get; set; }

    /// <summary>可选：Steam 创意工坊物品 ID（PublishedFileId），由 <c>mod.json</c> 或工坊目录名自动填充。</summary>
    [EraConfigField(Description = "设置创意工坊条目 ID", Snippet = "set_workshop_id(${1:10001})")]
    public ulong? WorkshopId { get; set; }

    /// <summary>同拓扑层级加载优先级（数值越小越先加载，后加载的 Mod 拥有更高覆盖权）。</summary>
    [EraConfigField(Description = "设置同层拓扑加载权重（越小越先加载）", Snippet = "set_load_order(${1:100})")]
    public int LoadOrder { get; set; }

    /// <summary>是否允许该 Mod 覆盖本体（Base Game）同名文件；默认 <c>false</c>（仅追加新内容，防止恶意劫持核心脚本）。</summary>
    [EraName("allow_override_base")]
    [EraConfigField(Aliases = ["allow_override_base_files"], Description = "是否允许覆写宿主基础包同名文件", Snippet = "set_allow_override_base(${1:false})")]
    public bool AllowOverrideBaseFiles { get; set; }

    [EraConfigField(Description = "声明强依赖的前置 Mod ID 列表", Snippet = "set_dependencies(\"${1:other_mod}\")")]
    public List<EraModDependency> Dependencies { get; set; } = [];

    [EraConfigField(Description = "声明软性后置加载约束", Snippet = "set_load_after(\"${1:other_mod}\")")]
    public List<string> LoadAfter { get; set; } = [];

    [EraConfigField(Description = "声明软性前置加载约束", Snippet = "set_load_before(\"${1:other_mod}\")")]
    public List<string> LoadBefore { get; set; } = [];

    [EraConfigField(Description = "声明互斥冲突的 Mod ID 列表", Snippet = "set_incompatible_with(\"${1:conflict_mod}\")")]
    public List<string> IncompatibleWith { get; set; } = [];

    [EraConfigField(Symbolic = true, Description = "设置 Mod 分类标签", Snippet = "set_tags(${1:story})")]
    public List<string> Tags { get; set; } = [];

    /// <summary>启用此包需要的内容标签。mod.erc 复用所有配置块的 set_event_tags 结构动词。</summary>
    [EraIgnore]
    public IReadOnlyList<string> EventTags { get; set; } = [];

    [EraIgnore]
    public EraModSandboxProfile Sandbox { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static EraModManifest FromJson(string json, ulong? fallbackWorkshopId = null)
    {
        var manifest = JsonSerializer.Deserialize<EraModManifest>(json, JsonOptions)
            ?? throw new InvalidDataException("无法解析 mod.json：内容为空或格式错误。");
        if (manifest.EventTags is null || manifest.EventTags.Any(t => string.IsNullOrWhiteSpace(t) || t.Any(char.IsControl)))
            throw new InvalidDataException("mod.json 的 eventTags 需要非空字符串标签。");
        manifest.EventTags = manifest.EventTags.Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (manifest.WorkshopId is null && fallbackWorkshopId.HasValue)
        {
            manifest.WorkshopId = fallbackWorkshopId;
        }

        if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;
        return manifest;
    }

    public static EraModManifest FromErc(string ercSource, string filePath = "mod.erc", ulong? fallbackWorkshopId = null)
    {
        var modCatalog = HostTypeCatalog.CreateStandalone();
        RegisterToCatalog(modCatalog);
        var (ast, diags) = EraParser.Parse(ercSource, filePath, modCatalog);
        if (ast is null || diags.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            throw new InvalidDataException($"无法解析 {filePath}: {string.Join("; ", diags)}");
        }

        var cfg = ast.Declarations.OfType<ConfigDecl>().FirstOrDefault(c => c.Kind.Equals("mod", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"{filePath} 中未找到 mod(...) 配置块。");

        var manifest = FromConfigDecl(cfg);
        manifest.EventTags = cfg.EventTags;
        if (manifest.WorkshopId is null || manifest.WorkshopId == 0)
        {
            manifest.WorkshopId = fallbackWorkshopId;
        }

        if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;
        return manifest;
    }
}

/// <summary>单个已发现的 Mod 包（绑定独立的只读沙箱虚拟文件系统）。</summary>
public sealed record EraModPackage(
    EraModManifest Manifest,
    IEraFileSystem FileSystem,
    bool Enabled = true,
    string? PhysicalDirectory = null)
{
    /// <summary>将 Mod ID 规约为合法的 VFS 外部挂载别名（供 <c>@mod_alias/...</c> 导入使用）。</summary>
    public string MountAlias => Manifest.Id.Replace('.', '_');
}

/// <summary>Mod 依赖与加载顺序解析结果（含结构化诊断，支持在游戏 Mod 管理器 UI 直接展示冲突原因）。</summary>
public sealed record EraModResolutionResult(
    bool Success,
    IReadOnlyList<EraModPackage> OrderedMods,
    IReadOnlyList<EraDiagnostic> Diagnostics)
{
    /// <summary>因内容偏好或其必选依赖被筛除的已启用 Mod。</summary>
    public IReadOnlyList<EraModPackage> FilteredMods { get; init; } = [];
}

/// <summary>Mod 工作台加载策略选项。</summary>
public sealed class EraModLoadOptions
{
    public EraEventFilter? EventFilter { get; set; }
    public string? CurrentGameVersion { get; set; }
    /// <summary>宿主机全局开关：是否允许声明了 <c>AllowOverrideBaseFiles = true</c> 的 Mod 覆盖本体文件（默认 <c>true</c>）。</summary>
    public bool AllowModOverrides { get; set; } = true;
    /// <summary>可选：过滤本体目录中参与构建的虚拟路径（例如排除 <c>build.ers</c>、<c>generators/</c> 等开发期脚本）。</summary>
    public Func<string, bool>? BaseFileFilter { get; set; }
    public EraWorkspaceOptions? WorkspaceOptions { get; set; }
}

/// <summary>
/// Mod 加载顺序与冲突解析器：
/// 基于 Kahn 拓扑排序与三色 DFS 环检测，校验：
/// <list type="bullet">
///   <item><description><c>ERA230</c>：缺少必选依赖或依赖版本过低；</description></item>
///   <item><description><c>ERA231</c>：Mod 之间存在循环依赖；</description></item>
///   <item><description><c>ERA232</c>：启用了互相标记 <c>IncompatibleWith</c> 的冲突 Mod；</description></item>
///   <item><description><c>ERA233</c>：当前游戏本体版本低于 Mod 要求的 <c>MinGameVersion</c>；</description></item>
///   <item><description><c>ERA234</c>：重复 Mod ID；</description></item>
///   <item><description><c>ERA235</c>：Mod ID 包含非法路径字符。</description></item>
/// </list>
/// </summary>
public static class EraModLoadOrderResolver
{
    public static EraModResolutionResult Resolve(
        IEnumerable<EraModPackage> mods,
        string? currentGameVersion = null,
        EraEventFilter? eventFilter = null)
    {
        var diagnostics = new List<EraDiagnostic>();
        var enabled = mods.Where(m => m.Enabled).ToList();
        var filtered = EraModContentFilter.ExcludeDisabled(enabled, eventFilter);
        var byId = new Dictionary<string, EraModPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in enabled)
        {
            var span = new SourceSpan($"{mod.Manifest.Id}/mod.json", 1, 1, 0);
            if (!IsValidModId(mod.Manifest.Id))
            {
                diagnostics.Add(new EraDiagnostic(
                    "ERA235",
                    DiagnosticSeverity.Error,
                    $"Mod ID '{mod.Manifest.Id}' 非法（仅允许字母、数字、点号、下划线与连字符，禁止包含路径分隔符）。",
                    span));
                continue;
            }

            if (!byId.TryAdd(mod.Manifest.Id, mod))
            {
                diagnostics.Add(new EraDiagnostic(
                    "ERA234",
                    DiagnosticSeverity.Error,
                    $"检测到重复的 Mod ID '{mod.Manifest.Id}'，请停用其中一个副本。",
                    span));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(currentGameVersion) &&
                !string.IsNullOrWhiteSpace(mod.Manifest.MinGameVersion) &&
                CompareSemVer(currentGameVersion, mod.Manifest.MinGameVersion) < 0)
            {
                diagnostics.Add(new EraDiagnostic(
                    "ERA233",
                    DiagnosticSeverity.Error,
                    $"Mod '{mod.Manifest.Id}' 要求游戏本体版本 >= {mod.Manifest.MinGameVersion}（当前版本：{currentGameVersion}）。",
                    span));
            }
        }

        var activeList = byId.Values
            .OrderBy(m => m.Manifest.LoadOrder)
            .ThenBy(m => m.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int n = activeList.Count;
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++) indexById[activeList[i].Manifest.Id] = i;

        var edges = new List<int>[n]; // edges[u] 含 v 表示 u 必须在 v 之前加载
        var inDegree = new int[n];
        for (int i = 0; i < n; i++) edges[i] = [];

        void AddOrderEdge(int beforeIdx, int afterIdx)
        {
            if (beforeIdx == afterIdx) return;
            if (!edges[beforeIdx].Contains(afterIdx))
            {
                edges[beforeIdx].Add(afterIdx);
                inDegree[afterIdx]++;
            }
        }

        for (int i = 0; i < n; i++)
        {
            var m = activeList[i].Manifest;
            var span = new SourceSpan($"{m.Id}/mod.json", 1, 1, 0);

            foreach (var dep in m.Dependencies)
            {
                if (!indexById.TryGetValue(dep.ModId, out int depIdx))
                {
                    if (!dep.Optional)
                    {
                        diagnostics.Add(new EraDiagnostic(
                            "ERA230",
                            DiagnosticSeverity.Error,
                            $"Mod '{m.Id}' 缺少必选前置依赖 '{dep.ModId}'。",
                            span));
                    }

                    continue;
                }

                if (!string.IsNullOrWhiteSpace(dep.MinVersion) &&
                    CompareSemVer(activeList[depIdx].Manifest.Version, dep.MinVersion) < 0)
                {
                    diagnostics.Add(new EraDiagnostic(
                        "ERA230",
                        DiagnosticSeverity.Error,
                        $"Mod '{m.Id}' 要求依赖 '{dep.ModId}' 版本 >= {dep.MinVersion}（实际版本：{activeList[depIdx].Manifest.Version}）。",
                        span));
                }

                AddOrderEdge(depIdx, i);
            }

            foreach (string afterId in m.LoadAfter)
            {
                if (indexById.TryGetValue(afterId, out int depIdx))
                {
                    AddOrderEdge(depIdx, i);
                }
            }

            foreach (string beforeId in m.LoadBefore)
            {
                if (indexById.TryGetValue(beforeId, out int targetIdx))
                {
                    AddOrderEdge(i, targetIdx);
                }
            }

            foreach (string incompat in m.IncompatibleWith)
            {
                if (indexById.ContainsKey(incompat))
                {
                    diagnostics.Add(new EraDiagnostic(
                        "ERA232",
                        DiagnosticSeverity.Error,
                        $"Mod '{m.Id}' 与已启用的 Mod '{incompat}' 声明为不兼容冲突。",
                        span));
                }
            }
        }

        // Kahn 拓扑排序（按 LoadOrder 与 ID 确定性决胜）
        var ready = new PriorityQueue<int, (int Order, string Id)>();
        for (int i = 0; i < n; i++)
        {
            if (inDegree[i] == 0)
            {
                ready.Enqueue(i, (activeList[i].Manifest.LoadOrder, activeList[i].Manifest.Id));
            }
        }

        var ordered = new List<EraModPackage>(n);
        while (ready.Count > 0)
        {
            int u = ready.Dequeue();
            ordered.Add(activeList[u]);
            foreach (int v in edges[u])
            {
                inDegree[v]--;
                if (inDegree[v] == 0)
                {
                    ready.Enqueue(v, (activeList[v].Manifest.LoadOrder, activeList[v].Manifest.Id));
                }
            }
        }

        if (ordered.Count < n)
        {
            var cycleMods = activeList
                .Where((_, idx) => inDegree[idx] > 0)
                .Select(m => m.Manifest.Id);
            diagnostics.Add(new EraDiagnostic(
                "ERA231",
                DiagnosticSeverity.Error,
                $"检测到 Mod 循环依赖：{string.Join(" <-> ", cycleMods)}。",
                new SourceSpan("mods", 1, 1, 0)));
        }

        bool ok = !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        return new EraModResolutionResult(ok, ordered, diagnostics) { FilteredMods = filtered };
    }

    public static bool IsValidModId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith('.') || id.EndsWith('.')) return false;
        foreach (char c in id)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        }

        return true;
    }

    internal static int CompareSemVer(string a, string b)
    {
        int[] pa = ParseVersionParts(a);
        int[] pb = ParseVersionParts(b);
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < pa.Length ? pa[i] : 0;
            int vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }

        return 0;
    }

    private static int[] ParseVersionParts(string version)
    {
        string core = version.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return core.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(seg => int.TryParse(seg, out int v) ? v : 0)
            .ToArray();
    }
}

/// <summary>
/// 分层 Mod 叠加虚拟文件系统（Base Game + 有序 Mod 栈 + 按 Mod ID 命名空间隔离）：
/// <list type="bullet">
///   <item><description>本体挂载在 <c>/</c> 与 <c>@base/...</c>；</description></item>
///   <item><description>每个已启用的 Mod 挂载在只读命名空间 <c>@&lt;modAlias&gt;/...</c>；</description></item>
///   <item><description>高优先级且允许覆盖的 Mod 可无缝覆盖底层同名数据/口上文件，未获授权的 Mod 绝不允许覆盖本体或越权逃逸。</description></item>
/// </list>
/// </summary>
public sealed class EraModLayeredFileSystem : IEraFileSystem
{
    private readonly IEraFileSystem _baseGameFs;
    private readonly IReadOnlyList<EraModPackage> _orderedMods;
    private readonly EraVirtualFileSystem _composite;
    private readonly bool _allowModOverrides;

    public bool IsReadOnly => true;
    public IReadOnlyList<EraModPackage> OrderedMods => _orderedMods;

    public EraModLayeredFileSystem(
        IEraFileSystem baseGameFs,
        IReadOnlyList<EraModPackage> orderedMods,
        bool allowModOverrides = true)
    {
        _baseGameFs = baseGameFs ?? throw new ArgumentNullException(nameof(baseGameFs));
        _orderedMods = orderedMods ?? throw new ArgumentNullException(nameof(orderedMods));
        _allowModOverrides = allowModOverrides;

        _composite = new EraVirtualFileSystem(baseGameFs);
        _composite.MountExternal("base", baseGameFs);

        foreach (var mod in orderedMods)
        {
            _composite.MountExternal(mod.MountAlias, mod.FileSystem);
        }
    }

    /// <summary>继续挂载额外只读外部模块（如宿主共享库 <c>@sdk/...</c>）。</summary>
    public EraModLayeredFileSystem MountExternal(string alias, IEraFileSystem fs)
    {
        _composite.MountExternal(alias, fs);
        return this;
    }

    public string NormalizePath(string path, string? fromVirtualFile = null) =>
        _composite.NormalizePath(path, fromVirtualFile);

    public string? ResolveImportPath(string specifier, string? fromVirtualFile = null) =>
        ImportCandidates.ForFileSystem(this, specifier, fromVirtualFile).FirstOrDefault(FileExists);

    public bool FileExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@')) return _composite.FileExists(normalized);

        if (_allowModOverrides)
        {
            for (int i = _orderedMods.Count - 1; i >= 0; i--)
            {
                var mod = _orderedMods[i];
                if (mod.Manifest.AllowOverrideBaseFiles && mod.FileSystem.FileExists(normalized))
                {
                    return true;
                }
            }
        }

        return _baseGameFs.FileExists(normalized);
    }

    public bool DirectoryExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@')) return _composite.DirectoryExists(normalized);

        if (_allowModOverrides)
        {
            for (int i = _orderedMods.Count - 1; i >= 0; i--)
            {
                if (_orderedMods[i].Manifest.AllowOverrideBaseFiles && _orderedMods[i].FileSystem.DirectoryExists(normalized))
                {
                    return true;
                }
            }
        }

        return _baseGameFs.DirectoryExists(normalized);
    }

    public string ReadAllText(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@')) return _composite.ReadAllText(normalized);

        if (_allowModOverrides)
        {
            for (int i = _orderedMods.Count - 1; i >= 0; i--)
            {
                var mod = _orderedMods[i];
                if (mod.Manifest.AllowOverrideBaseFiles && mod.FileSystem.FileExists(normalized))
                {
                    return mod.FileSystem.ReadAllText(normalized);
                }
            }
        }

        return _baseGameFs.ReadAllText(normalized);
    }

    public ValueTask<string> ReadAllTextAsync(string virtualPath, CancellationToken ct = default)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@')) return _composite.ReadAllTextAsync(normalized, ct);

        if (_allowModOverrides)
        {
            for (int i = _orderedMods.Count - 1; i >= 0; i--)
            {
                var mod = _orderedMods[i];
                if (mod.Manifest.AllowOverrideBaseFiles && mod.FileSystem.FileExists(normalized))
                {
                    return mod.FileSystem.ReadAllTextAsync(normalized, ct);
                }
            }
        }

        return _baseGameFs.ReadAllTextAsync(normalized, ct);
    }

    public IEnumerable<string> EnumerateFiles(string virtualDirectory = "", string searchPattern = "*", bool recursive = true)
    {
        string normalized = NormalizePath(virtualDirectory);
        if (normalized.StartsWith('@')) return _composite.EnumerateFiles(normalized, searchPattern, recursive);

        var merged = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in _baseGameFs.EnumerateFiles(normalized, searchPattern, recursive))
        {
            merged.Add(f);
        }

        if (_allowModOverrides)
        {
            foreach (var mod in _orderedMods)
            {
                if (!mod.Manifest.AllowOverrideBaseFiles) continue;
                foreach (string f in mod.FileSystem.EnumerateFiles(normalized, searchPattern, recursive))
                {
                    merged.Add(f);
                }
            }
        }

        return merged;
    }

    public void WriteAllText(string virtualPath, string content) =>
        throw new EraSecurityException(virtualPath, $"Mod 分层虚拟文件系统处于严格只读沙箱模式，禁止写入 '{virtualPath}'。");

    public ValueTask WriteAllTextAsync(string virtualPath, string content, CancellationToken ct = default) =>
        throw new EraSecurityException(virtualPath, $"Mod 分层虚拟文件系统处于严格只读沙箱模式，禁止写入 '{virtualPath}'。");

    public string? TryResolvePhysicalPath(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@')) return _composite.TryResolvePhysicalPath(normalized);

        if (_allowModOverrides)
        {
            for (int i = _orderedMods.Count - 1; i >= 0; i--)
            {
                var mod = _orderedMods[i];
                if (mod.Manifest.AllowOverrideBaseFiles && mod.FileSystem.FileExists(normalized))
                {
                    return mod.FileSystem.TryResolvePhysicalPath(normalized);
                }
            }
        }

        return _baseGameFs.TryResolvePhysicalPath(normalized);
    }
}

/// <summary>
/// Steam 创意工坊与本地 Mod 总控入口（零引擎依赖、默认满血沙箱隔离）。
/// </summary>
public static class EraModManager
{
    /// <summary>扫描本地 <c>mods/</c> 目录（每个子目录包含 <c>mod.json</c> 或 <c>mod.erc</c>）。</summary>
    public static IReadOnlyList<EraModPackage> DiscoverModsFromDirectory(string modsRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(modsRootDirectory) || !Directory.Exists(modsRootDirectory))
        {
            return [];
        }

        var result = new List<EraModPackage>();
        foreach (string subDir in Directory.EnumerateDirectories(modsRootDirectory).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            ulong? workshopId = ulong.TryParse(Path.GetFileName(subDir), out ulong parsedId) ? parsedId : null;
            var pkg = TryLoadModPackageFromDirectory(subDir, workshopId);
            if (pkg is not null) result.Add(pkg);
        }

        return result;
    }

    /// <summary>
    /// 扫描 Steam 创意工坊内容目录（<c>&lt;Steam&gt;/steamapps/workshop/content/&lt;appId&gt;/</c>），
    /// 自动从数字文件夹名提取 <see cref="EraModManifest.WorkshopId"/> 并为每个订阅物品绑定独立只读牢笼。
    /// </summary>
    public static IReadOnlyList<EraModPackage> DiscoverSteamWorkshopMods(string steamWorkshopContentRoot, ulong appId) =>
        DiscoverModsFromDirectory(Path.Combine(steamWorkshopContentRoot, appId.ToString()));

    public static EraModPackage? TryLoadModPackageFromDirectory(string modDirectory, ulong? fallbackWorkshopId = null)
    {
        string fullDir = Path.GetFullPath(modDirectory);
        string jsonPath = Path.Combine(fullDir, "mod.json");
        string ercPath = Path.Combine(fullDir, "mod.erc");

        EraModManifest manifest;
        if (File.Exists(jsonPath))
        {
            manifest = EraModManifest.FromJson(File.ReadAllText(jsonPath), fallbackWorkshopId);
        }
        else if (File.Exists(ercPath))
        {
            manifest = EraModManifest.FromErc(File.ReadAllText(ercPath), ercPath, fallbackWorkshopId);
        }
        else
        {
            return null;
        }

        var jailedFs = new EraPhysicalFileSystem(fullDir, readOnly: true, manifest.Sandbox.ToFileSystemOptions());
        return new EraModPackage(manifest, jailedFs, Enabled: true, PhysicalDirectory: fullDir);
    }

    /// <summary>
    /// 一键构建「游戏本体 + 已启用 Mod 栈」的沙箱编译工作台：
    /// 1. 拓扑排序并检测缺失依赖/循环依赖/版本冲突（<c>ERA230–ERA235</c>）；
    /// 2. 构造只读 <see cref="EraModLayeredFileSystem"/>，本体在 <c>/</c> 与 <c>@base/...</c>，各 Mod 隔离在 <c>@&lt;modAlias&gt;/...</c>；
    /// 3. 将本体与所有启用 Mod 的 <c>.erc</c>/<c>.ers</c>/<c>.erk</c> 按加载顺序装入 <see cref="EraWorkspace"/>。
    /// </summary>
    public static (EraWorkspace Workspace, EraModResolutionResult Resolution, EraModLayeredFileSystem FileSystem) CreateWorkspaceWithMods(
        string workspaceName,
        IEraFileSystem baseGameFileSystem,
        IEnumerable<EraModPackage> mods,
        EraModLoadOptions? options = null)
    {
        var opts = options ?? new EraModLoadOptions();
        var resolution = EraModLoadOrderResolver.Resolve(mods, opts.CurrentGameVersion, opts.EventFilter);
        var layeredFs = new EraModLayeredFileSystem(baseGameFileSystem, resolution.OrderedMods, opts.AllowModOverrides);

        var wsOpts = opts.WorkspaceOptions ?? new EraWorkspaceOptions();
        wsOpts.FileSystem = layeredFs;
        wsOpts.EnforceWorkspaceImportBoundary = true;

        var workspace = EraWorkspace.Create(workspaceName, wsOpts);

        // 1. 载入本体层（仅枚举本体文件，若高优先级且允许覆盖的 Mod 覆盖了同名路径，layeredFs.ReadAllText 会自动返回覆盖后的版本，避免新增文件被重复编译！）
        foreach (string vpath in baseGameFileSystem.EnumerateFiles("", "*", recursive: true))
        {
            if (EraFileKindExtensions.IsSupportedExtension(vpath) &&
                !Path.GetFileName(vpath).Equals("mod.erc", StringComparison.OrdinalIgnoreCase) &&
                (opts.BaseFileFilter is null || opts.BaseFileFilter(vpath)))
            {
                workspace.AddBuildString(vpath, layeredFs.ReadAllText(vpath));
            }
        }

        // 2. 按拓扑加载顺序挂载每个启用 Mod 的增量文件（位于 @<modAlias>/... 命名空间下，防止未授权覆写本体！）
        foreach (var mod in resolution.OrderedMods)
        {
            string mountRoot = $"@{mod.MountAlias}";
            foreach (string modFile in mod.FileSystem.EnumerateFiles("", "*", recursive: true))
            {
                if (!EraFileKindExtensions.IsSupportedExtension(modFile)) continue;
                if (Path.GetFileName(modFile).Equals("mod.erc", StringComparison.OrdinalIgnoreCase)) continue;

                // 若该文件已作为覆盖文件通过根路径载入，避免重复编译同一份文件
                if (opts.AllowModOverrides && mod.Manifest.AllowOverrideBaseFiles && baseGameFileSystem.FileExists(modFile))
                {
                    continue;
                }

                string namespacedPath = $"{mountRoot}/{modFile}";
                workspace.AddBuildString(namespacedPath, mod.FileSystem.ReadAllText(modFile));
            }
        }

        return (workspace, resolution, layeredFs);
    }
}
