using System.Collections.Concurrent;
using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Lsp.Services.Compatibility;
using EraScript.Lsp.Services.Configuration;
using EraScript.Lsp.Services.Modules;
using EraScript.LuaInterop;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed record ErcEntityInfo(
    string Kind,
    string Key,
    string FilePath,
    SourceSpan Span,
    string? DisplayName,
    string? Description,
    IReadOnlyDictionary<string, string> Metadata,
    EraTalentDefinition? TalentDefinition = null);

public sealed record AnalyzedDocument(
    string Uri,
    string FilePath,
    string Text,
    string[] Lines,
    EraFileKind FileKind,
    bool IsBuildScript,
    EraCompileResult CompileResult,
    HostTypeCatalog Catalog,
    IReadOnlyDictionary<string, string> ResolvedImportPaths,
    IReadOnlyDictionary<string, EraModuleExports> ImportedModules);

/// <summary>
/// EraScript LSP 工作区索引与分析引擎：
/// 复用编译器的单文件分析管线、<see cref="HostTypeCatalog"/>、<see cref="EraParser"/>、<see cref="LuaAnnotationLoader"/>
/// 与 Roslyn 源生成器注册方法，自动发现工作区内的：
/// <list type="bullet">
///   <item><description><c>.erc</c> 角色/素質/标志/道具/地点实体；</description></item>
///   <item><description><c>.ers</c> 跨文件导出与 <c>.lua</c> 原生模块（有注解 / 无注解均可自动推导）；</description></item>
///   <item><description><c>.luarc.json</c> 与 <c>*.meta.lua</c> 声明文件；</description></item>
///   <item><description>工作区 C# <c>[EraModule]</c> / <c>[EraGlobal]</c> / <c>[EraHostType]</c> 宿主绑定；</description></item>
///   <item><description><c>build.ers</c> / 生成器脚本的 Xmake DSL 与强类型 <c>GeneratorContext</c>。</description></item>
/// </list>
/// </summary>
public sealed partial class EraLspWorkspace
{
    private readonly object _sync = new();
    private readonly List<string> _rootFolders = [];
    private readonly ConcurrentDictionary<string, string> _openDocuments = new(StringComparer.OrdinalIgnoreCase);
    private LspDocumentCache _cache = new();

    internal ConfigEntityIndex Entities { get; private set; } = new();
    private readonly List<string> _workspaceMetaLuaFiles = [];
    private CSharpHostIndex _hostIndex = new();
    private readonly Dictionary<string, string> _externalModules = new(StringComparer.OrdinalIgnoreCase);

    public bool EnableInfoHints
    {
        get;
        set
        {
            lock (_sync)
            {
                if (field == value) return;
                field = value;
                _cache.Documents.Clear();
            }
        }
    } = true;

    public bool EnableInlayHints { get; set; } = true;

    /// <summary>可选宿主类型目录扩展回调（例如注入下游宿主 <c>[EraConfig]</c> 源生成描述符 <c>MyConfig.RegisterToCatalog</c>）。</summary>
    public Action<HostTypeCatalog>? ConfigureCatalog
    {
        get;
        set
        {
            lock (_sync)
            {
                if (field == value) return;
                field = value;
                RebuildWorkspaceIndexUnsafe();
            }
        }
    }

    public IReadOnlyDictionary<string, string> ExternalModules => _externalModules;

    /// <summary>配置允许导入的显式外部模块挂载表（<c>@alias</c> → 外部只读目录路径）。</summary>
    public void SetExternalModules(IReadOnlyDictionary<string, string> mounts)
    {
        lock (_sync)
        {
            _externalModules.Clear();
            _stageManifests.Clear();
            foreach (var (alias, dir) in mounts)
            {
                string clean = alias.Trim().TrimStart('@');
                if (EraVirtualPath.IsValidMountAlias(clean) && !string.IsNullOrWhiteSpace(dir))
                {
                    _externalModules[clean] = dir.Trim();
                }
            }

            _cache = new();
        }
    }

    private string[] _actorConfigKinds = [];

    /// <summary>将宿主的配置实体作为剧本角色索引。内置 chara 优先，其余按传入顺序匹配。</summary>
    public void SetActorConfigKinds(IEnumerable<string> kinds)
    {
        var selected = kinds.Select(k => k.Trim()).Where(k => k.Length > 0 && k != "chara" &&
            (k[0] == '_' || char.IsLetter(k[0])) && k.All(c => c == '_' || char.IsLetterOrDigit(c)))
            .Distinct(StringComparer.Ordinal).ToArray();
        lock (_sync)
        {
            if (_actorConfigKinds.SequenceEqual(selected)) return;
            _actorConfigKinds = selected;
            RebuildWorkspaceIndexUnsafe();
        }
    }

    private void ConfigureHostCatalog(HostTypeCatalog catalog, IReadOnlyList<EraConfigKindDescriptor>? schema)
    {
        ConfigureCatalog?.Invoke(catalog);
        if (schema is not null)
            foreach (var descriptor in schema)
                catalog.RegisterConfigDescriptor(descriptor);
        foreach (var kind in _actorConfigKinds)
            if (!catalog.ConfigDesugarCatalog.IsConfigKind(kind)) catalog.RegisterConfigKind(kind);
    }

    public IReadOnlyDictionary<string, ErcEntityInfo> Characters => Entities.Actors;
    public IReadOnlyDictionary<string, ErcEntityInfo> Talents => Entities.OfKind("talent");
    public IReadOnlyDictionary<string, ErcEntityInfo> Flags => Entities.OfKind("flag");
    public IReadOnlyDictionary<string, ErcEntityInfo> Items => Entities.OfKind("item");
    public IReadOnlyDictionary<string, ErcEntityInfo> Locations => Entities.OfKind("location");
    public IReadOnlyDictionary<string, ErcEntityInfo> Games => Entities.OfKind("game");

    public void SetWorkspaceRoots(IEnumerable<string> rootUrisOrPaths)
    {
        lock (_sync)
        {
            _rootFolders.Clear();
            foreach (string raw in rootUrisOrPaths)
            {
                string path = UriToFilePath(raw);
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    string full = Path.GetFullPath(path);
                    if (!_rootFolders.Contains(full, StringComparer.OrdinalIgnoreCase))
                    {
                        _rootFolders.Add(full);
                    }
                }
            }

            RebuildWorkspaceIndexUnsafe();
        }
    }

    public void OpenDocument(string uri, string text) => ApplyDocumentChange(uri, text);
    public void UpdateDocument(string uri, string text) => ApplyDocumentChange(uri, text);
    public void CloseDocument(string uri) => ApplyDocumentChange(uri, null);
    public void OnFileChangedOnDisk(string uri) => ApplyDiskChanges([uri]);

    internal string[] ApplyDocumentChange(string uri, string? text)
    {
        lock (_sync)
        {
            string path = UriToFilePath(uri);
            if (text is null)
                _openDocuments.TryRemove(path, out _);
            else
            {
                _openDocuments[path] = text;
                if (EnsureImplicitRootForFile(path)) return OpenEraFiles();
            }

            return Invalidate([path]);
        }
    }

    internal string[] ApplyDiskChanges(IEnumerable<string> uris)
    {
        lock (_sync)
            return Invalidate(uris.Select(UriToFilePath).ToArray());
    }

    internal string[] OpenEraFiles() => _openDocuments.Keys.Where(IsEraSourceFile).ToArray();

    public string? GetDocumentText(string filePath)
    {
        string normalized = Path.GetFullPath(filePath);
        if (_openDocuments.TryGetValue(normalized, out var open))
        {
            return open;
        }

        if (File.Exists(normalized))
        {
            try
            {
                return File.ReadAllText(normalized);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    public AnalyzedDocument? AnalyzeDocument(string uri)
    {
        lock (_sync)
        {
            string path = UriToFilePath(uri);
            string? text = GetDocumentText(path);
            if (text is null) return null;
            EnsureImplicitRootForFile(path);

            if (_cache.Documents.TryGetValue(path, out var cached))
            {
                if (cached.Text == text) return cached;
                _cache.Invalidate([path]);
            }

            var analyzed = Analyzer(ProjectFiles(path)).AnalyzeDocument(uri, text);
            _cache.Documents[path] = analyzed;
            return analyzed;
        }
    }

    public EraScriptFile? GetParsedAst(string filePath)
    {
        lock (_sync)
        {
            string path = Path.GetFullPath(filePath);
            if (path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) return null;
            if (_cache.SyntaxTrees.TryGetValue(path, out var cached)) return cached;
            if (GetDocumentText(path) is not { } text) return null;
            var (ast, _) = EraParser.Parse(text, path, BuildCatalogForFile(path, text).Catalog);
            if (ast is not null) _cache.SyntaxTrees[path] = ast;
            return ast;
        }
    }

    public EraModuleExports? GetModuleExportsForPath(string filePath)
    {
        lock (_sync)
        {
            var files = ProjectFiles(Path.GetFullPath(filePath));
            return Analyzer(files).LoadExports(files.Entry);
        }
    }

    private LspProjectFiles ProjectFiles(string path) => new(path, _rootFolders, _externalModules, _openDocuments);

    private LspModuleAnalyzer Analyzer(LspProjectFiles files) =>
        new(files, _cache, BuildCatalogForFile, new EraDiagnosticOptions { EnableInfoHints = EnableInfoHints });

    internal string? ResolvePath(AnalyzedDocument doc, string specifier) => ResolvePath(doc.FilePath, specifier);

    internal string? ResolvePath(string filePath, string specifier)
    {
        lock (_sync)
        {
            var files = ProjectFiles(filePath);
            return files.Resolve(files.Entry, specifier)?.Physical;
        }
    }

    internal string? ReadInclude(AnalyzedDocument doc, string specifier)
    {
        lock (_sync)
        {
            var files = ProjectFiles(doc.FilePath);
            return files.Resolve(files.Entry, specifier) is { } path ? files.Read(path) : null;
        }
    }

    internal EraModuleExports? GetImportSymbols(AnalyzedDocument doc, string specifier)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_cache.Documents.GetValueOrDefault(doc.FilePath), doc) &&
                doc.ImportedModules.TryGetValue(specifier, out var exports)) return exports;

            // 输入过程中声明可能还不完整，解析器尚未生成 ImportDecl。
            var files = ProjectFiles(doc.FilePath);
            return files.Resolve(files.Entry, specifier) is { } path ? Analyzer(files).LoadExports(path) : null;
        }
    }

    internal IReadOnlyList<string> ListImportDirectory(AnalyzedDocument doc, string prefix)
    {
        lock (_sync)
            return ProjectFiles(doc.FilePath).ListDirectory(prefix);
    }

    /// <summary>仅为兼容旧宿主保留的磁盘查询。编辑器查询应使用带工作区边界的 ResolvePath。</summary>
    public static string? ResolveRelativeModulePath(string? currentDir, string modulePath)
    {
        if (string.IsNullOrWhiteSpace(currentDir) || string.IsNullOrWhiteSpace(modulePath)) return null;

        string candidate = Path.IsPathRooted(modulePath)
            ? modulePath
            : Path.GetFullPath(Path.Combine(currentDir, modulePath));

        return ImportCandidates.WithExtensions(candidate).FirstOrDefault(File.Exists);
    }

    public static string UriToFilePath(string uriOrPath)
    {
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return Path.GetFullPath(uri.LocalPath);
        }

        return Path.GetFullPath(uriOrPath);
    }

    public static string FilePathToUri(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        return new Uri(full).AbsoluteUri;
    }

    public static string[] SplitLines(string text)
    {
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    public bool TryGetCSharpHostLocation(string symbolName, out (string FilePath, int Line) location) =>
        _hostIndex.TryGetLocation(symbolName, out location);

    public IReadOnlyList<string> GetWorkspaceRoots()
    {
        lock (_sync)
        {
            return _rootFolders.ToArray();
        }
    }

    /// <summary>枚举当前工作区全部已打开及磁盘上的 <c>.ers</c> / <c>.erc</c> / <c>.erk</c> 文件完整路径。</summary>
    public IReadOnlyList<string> GetAllEraDocumentPaths() =>
        LspWorkspaceScanner.Files(GetWorkspaceRoots())
            .Concat(_openDocuments.Keys)
            .Where(IsEraSourceFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool IsEraSourceFile(string path) =>
        path.EndsWith(".ers", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".erk", StringComparison.OrdinalIgnoreCase);

    private bool EnsureImplicitRootForFile(string filePath)
    {
        if (_rootFolders.Count > 0) return false;

        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;

        // 向上查找最近的 build.ers / .luarc.json / *.sln，找不到则用当前文件目录
        string? probe = dir;
        string? best = null;
        for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(probe); depth++)
        {
            if (File.Exists(Path.Combine(probe, "build.ers")) ||
                File.Exists(Path.Combine(probe, ".luarc.json")) ||
                Directory.EnumerateFiles(probe, "*.sln").Any())
            {
                best = probe;
                break;
            }

            probe = Path.GetDirectoryName(probe);
        }

        _rootFolders.Add(best ?? dir);
        RebuildWorkspaceIndexUnsafe();
        return true;
    }

    private string[] Invalidate(string[] paths)
    {
        foreach (string path in paths)
            if (Path.GetFileName(path).Equals(StageManifestName, StringComparison.OrdinalIgnoreCase))
                _stageManifests.Remove(path);

        if (paths.Any(AffectsProjectIndex))
        {
            RebuildWorkspaceIndexUnsafe();
            return OpenEraFiles();
        }

        return _cache.Invalidate(paths).Where(path => _openDocuments.ContainsKey(path) && IsEraSourceFile(path)).ToArray();
    }

    private static bool AffectsProjectIndex(string path) =>
        Path.GetFileName(path).Equals(EraConfigSchema.FileName, StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".luarc.json", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals("mod.json", StringComparison.OrdinalIgnoreCase);
}
