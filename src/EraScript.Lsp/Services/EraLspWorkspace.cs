using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.LuaInterop;
using EraScript.Modding;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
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
/// 直接复用 <see cref="EraCompiler"/>、<see cref="HostTypeCatalog"/>、<see cref="EraParser"/>、<see cref="LuaAnnotationLoader"/>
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
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", ".external", "dist", "out",
    };

    private readonly object _sync = new();
    private readonly List<string> _rootFolders = [];
    private readonly ConcurrentDictionary<string, string> _openDocuments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AnalyzedDocument> _analysisCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, EraModuleExports> _exportsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, EraScriptFile> _astCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, ErcEntityInfo> _charas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ErcEntityInfo> _talents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ErcEntityInfo> _flags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ErcEntityInfo> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ErcEntityInfo> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ErcEntityInfo> _games = new(StringComparer.Ordinal);
    private readonly List<string> _workspaceMetaLuaFiles = [];
    private readonly Dictionary<string, EraType> _csharpHostTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _csharpHostGlobals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string FilePath, int Line)> _csharpHostLocations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _externalModules = new(StringComparer.OrdinalIgnoreCase);

    public bool EnableInfoHints { get; set; } = true;
    public bool EnableInlayHints { get; set; } = true;

    /// <summary>可选宿主类型目录扩展回调（例如注入下游宿主 <c>[EraConfig]</c> 源生成描述符 <c>MyConfig.RegisterToCatalog</c>）。</summary>
    public Action<HostTypeCatalog>? ConfigureCatalog { get; set; }

    public IReadOnlyDictionary<string, string> ExternalModules => _externalModules;

    /// <summary>配置允许导入的显式外部模块挂载表（<c>@alias</c> → 外部只读目录路径）。</summary>
    public void SetExternalModules(IReadOnlyDictionary<string, string> mounts)
    {
        lock (_sync)
        {
            _externalModules.Clear();
            foreach (var (alias, dir) in mounts)
            {
                string clean = alias.Trim().TrimStart('@');
                if (EraVirtualPath.IsValidMountAlias(clean) && !string.IsNullOrWhiteSpace(dir))
                {
                    _externalModules[clean] = dir.Trim();
                }
            }

            _analysisCache.Clear();
            _exportsCache.Clear();
        }
    }

    public IReadOnlyDictionary<string, ErcEntityInfo> Characters => _charas;
    public IReadOnlyDictionary<string, ErcEntityInfo> Talents => _talents;
    public IReadOnlyDictionary<string, ErcEntityInfo> Flags => _flags;
    public IReadOnlyDictionary<string, ErcEntityInfo> Items => _items;
    public IReadOnlyDictionary<string, ErcEntityInfo> Locations => _locations;
    public IReadOnlyDictionary<string, ErcEntityInfo> Games => _games;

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

    public void OpenDocument(string uri, string text)
    {
        string path = UriToFilePath(uri);
        _openDocuments[path] = text;
        EnsureImplicitRootForFile(path);
        InvalidateForFile(path);
    }

    public void UpdateDocument(string uri, string text)
    {
        string path = UriToFilePath(uri);
        _openDocuments[path] = text;
        InvalidateForFile(path);
    }

    public void CloseDocument(string uri)
    {
        string path = UriToFilePath(uri);
        _openDocuments.TryRemove(path, out _);
        InvalidateForFile(path);
    }

    public void OnFileChangedOnDisk(string uri)
    {
        string path = UriToFilePath(uri);
        InvalidateForFile(path);
    }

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
        string path = UriToFilePath(uri);
        string? text = GetDocumentText(path);
        if (text is null) return null;

        EnsureImplicitRootForFile(path);

        if (_analysisCache.TryGetValue(path, out var cached) && string.Equals(cached.Text, text, StringComparison.Ordinal))
        {
            return cached;
        }

        lock (_sync)
        {
            if (_analysisCache.TryGetValue(path, out cached) && string.Equals(cached.Text, text, StringComparison.Ordinal))
            {
                return cached;
            }

            var analyzed = AnalyzeDocumentCore(uri, path, text);
            _analysisCache[path] = analyzed;
            if (analyzed.CompileResult.Ast is not null)
            {
                _astCache[path] = analyzed.CompileResult.Ast;
            }

            if (analyzed.CompileResult.TypeInfo is not null)
            {
                _exportsCache[path] = analyzed.CompileResult.TypeInfo.Exports;
            }

            return analyzed;
        }
    }

    public EraScriptFile? GetParsedAst(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        if (full.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) return null;
        if (_astCache.TryGetValue(full, out var cached)) return cached;

        string? text = GetDocumentText(full);
        if (text is null) return null;

        var (ast, _) = EraParser.Parse(text, full, BuildCatalogForFile(full, text, out _));
        if (ast is not null) _astCache[full] = ast;
        return ast;
    }

    public EraModuleExports? GetModuleExportsForPath(string filePath)
    {
        lock (_sync)
        {
            return LoadModuleExports(filePath, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    public bool TryGetCSharpHostLocation(string symbolName, out (string FilePath, int Line) location) =>
        _csharpHostLocations.TryGetValue(symbolName, out location);

    public IReadOnlyList<string> GetWorkspaceRoots()
    {
        lock (_sync)
        {
            return _rootFolders.ToArray();
        }
    }

    /// <summary>枚举当前工作区全部已打开及磁盘上的 <c>.ers</c> / <c>.erc</c> / <c>.erk</c> 文件完整路径。</summary>
    public IReadOnlyList<string> GetAllEraDocumentPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string openPath in _openDocuments.Keys)
        {
            if (IsEraSourceFile(openPath)) paths.Add(Path.GetFullPath(openPath));
        }

        string[] roots;
        lock (_sync)
        {
            roots = _rootFolders.ToArray();
        }

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            CollectEraFilesRecursive(root, paths);
        }

        return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsEraSourceFile(string path) =>
        path.EndsWith(".ers", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".erk", StringComparison.OrdinalIgnoreCase);

    private static void CollectEraFilesRecursive(string dir, HashSet<string> sink)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                if (IsEraSourceFile(file)) sink.Add(Path.GetFullPath(file));
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (IgnoredDirectoryNames.Contains(name)) continue;
                CollectEraFilesRecursive(sub, sink);
            }
        }
        catch
        {
        }
    }

    private void EnsureImplicitRootForFile(string filePath)
    {
        lock (_sync)
        {
            if (_rootFolders.Count > 0) return;

            string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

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
        }
    }

    private void InvalidateForFile(string filePath)
    {
        lock (_sync)
        {
            string full = Path.GetFullPath(filePath);
            _analysisCache.TryRemove(full, out _);
            _astCache.TryRemove(full, out _);
            _exportsCache.TryRemove(full, out _);

            string ext = Path.GetExtension(full);
            if (ext.Equals(".erc", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                full.EndsWith(".luarc.json", StringComparison.OrdinalIgnoreCase) ||
                full.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase))
            {
                RebuildWorkspaceIndexUnsafe();
                _analysisCache.Clear();
            }
            else if (ext.Equals(".ers", StringComparison.OrdinalIgnoreCase) ||
                     ext.Equals(".lua", StringComparison.OrdinalIgnoreCase))
            {
                _analysisCache.Clear();
            }
        }
    }

    private void RebuildWorkspaceIndexUnsafe()
    {
        _charas.Clear();
        _talents.Clear();
        _flags.Clear();
        _items.Clear();
        _locations.Clear();
        _games.Clear();
        _workspaceMetaLuaFiles.Clear();
        _csharpHostTypes.Clear();
        _csharpHostGlobals.Clear();
        _csharpHostLocations.Clear();

        var ercFiles = new List<string>();
        var csFiles = new List<string>();
        foreach (string root in _rootFolders)
        {
            ScanDirectory(root, ercFiles, _workspaceMetaLuaFiles, csFiles);
        }

        // 将当前已打开但可能尚未落盘的 .erc 文件也纳入索引
        foreach (var (path, _) in _openDocuments)
        {
            if (path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase) &&
                !ercFiles.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                ercFiles.Add(path);
            }
        }

        ercFiles.Sort(StringComparer.OrdinalIgnoreCase);
        _workspaceMetaLuaFiles.Sort(StringComparer.OrdinalIgnoreCase);
        csFiles.Sort(StringComparer.OrdinalIgnoreCase);

        foreach (string ercPath in ercFiles)
        {
            IndexErcFile(ercPath);
        }

        // 两遍扫描 C# 宿主绑定：第一遍先收集所有 [EraHostType]/[EraModule]/[EraGlobal] 类型声明，
        // 第二遍再绑定 SetHostObject/RegisterGlobal 实例，彻底消除 Linux ext4 目录枚举无序导致的解析依赖失败
        foreach (string csPath in csFiles)
        {
            IndexCSharpHostDeclarations(csPath);
        }

        foreach (string csPath in csFiles)
        {
            IndexCSharpHostGlobalBindings(csPath);
        }
    }

    private static void ScanDirectory(
        string dir,
        List<string> ercFiles,
        List<string> metaLuaFiles,
        List<string> csFiles)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir);
        }
        catch
        {
            return;
        }

        foreach (string entry in entries)
        {
            if (Directory.Exists(entry))
            {
                string name = Path.GetFileName(entry);
                if (IgnoredDirectoryNames.Contains(name))
                {
                    // 允许扫描 dist/meta/*.meta.lua（Roslyn/Workspace 导出的声明文件）
                    if (name.Equals("dist", StringComparison.OrdinalIgnoreCase))
                    {
                        CollectMetaLuaFiles(Path.Combine(entry, "meta"), metaLuaFiles);
                    }

                    continue;
                }

                ScanDirectory(entry, ercFiles, metaLuaFiles, csFiles);
            }
            else
            {
                if (entry.EndsWith(".erc", StringComparison.OrdinalIgnoreCase))
                {
                    ercFiles.Add(Path.GetFullPath(entry));
                }
                else if (entry.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase))
                {
                    metaLuaFiles.Add(Path.GetFullPath(entry));
                }
                else if (entry.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    string normalized = entry.Replace('\\', '/');
                    // 跳过单元测试目录和编译器自身核心目录（仅扫描业务/示例/宿主绑定代码）
                    if (!normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) &&
                        !normalized.Contains("/src/EraScript/", StringComparison.OrdinalIgnoreCase) &&
                        !normalized.Contains("/src/EraScript.Generators/", StringComparison.OrdinalIgnoreCase) &&
                        !normalized.Contains("/src/EraScript.Lsp/", StringComparison.OrdinalIgnoreCase))
                    {
                        csFiles.Add(Path.GetFullPath(entry));
                    }
                }
            }
        }
    }

    private static void CollectMetaLuaFiles(string metaDir, List<string> metaLuaFiles)
    {
        if (!Directory.Exists(metaDir)) return;
        try
        {
            foreach (string mf in Directory.EnumerateFiles(metaDir, "*.meta.lua", SearchOption.TopDirectoryOnly))
            {
                metaLuaFiles.Add(Path.GetFullPath(mf));
            }
        }
        catch
        {
            // 忽略权限异常
        }
    }

}
