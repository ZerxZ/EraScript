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

        foreach (string ercPath in ercFiles)
        {
            IndexErcFile(ercPath);
        }

        foreach (string csPath in csFiles)
        {
            IndexCSharpHostBindings(csPath);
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

    private void IndexErcFile(string ercPath)
    {
        string? src = GetDocumentText(ercPath);
        if (string.IsNullOrWhiteSpace(src)) return;

        var (ast, _) = EraParser.Parse(src, ercPath);
        if (ast is null) return;

        _astCache[ercPath] = ast;

        foreach (var decl in ast.Declarations)
        {
            if (decl is not ConfigDecl cfg || string.IsNullOrWhiteSpace(cfg.Key)) continue;

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            string? displayName = null;
            string? desc = null;

            foreach (var entry in cfg.Entries)
            {
                string valStr = FormatExprSummary(entry.Value);
                meta[entry.Key] = valStr;
                if (entry.Key == "name" && entry.Value is StringLiteralExpr ns) displayName = ns.Value;
                if (entry.Key is "desc" or "bio" && entry.Value is StringLiteralExpr ds) desc = ds.Value;
            }

            switch (cfg.Kind.ToLowerInvariant())
            {
                case "chara":
                    _charas[cfg.Key] = new ErcEntityInfo("chara", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "talent":
                    var talentDef = HostTypeCatalog.ParseTalentDefinitionFromConfig(cfg);
                    _talents[cfg.Key] = new ErcEntityInfo("talent", cfg.Key, ercPath, cfg.Span, displayName, desc, meta, talentDef);
                    break;
                case "flag":
                    _flags[cfg.Key] = new ErcEntityInfo("flag", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "item":
                    _items[cfg.Key] = new ErcEntityInfo("item", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "location":
                    _locations[cfg.Key] = new ErcEntityInfo("location", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "game":
                    _games[cfg.Key] = new ErcEntityInfo("game", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
            }
        }
    }

    /// <summary>
    /// 轻量扫描工作区 C# 中的 <c>[EraModule]</c> / <c>[EraGlobal]</c> / <c>[EraHostType]</c> 与
    /// <c>SetGlobal</c>/<c>RegisterGlobal</c> 绑定（与 <c>EraScript.Generators</c> 命名规范一致），
    /// 让开发者在 <c>.ers</c> 中无需先运行生成产物即可直接补全 C# 宿主 API（如 <c>CafeApi</c>、<c>guest</c>）。
    /// </summary>
    private void IndexCSharpHostBindings(string csPath)
    {
        string? src = GetDocumentText(csPath);
        if (string.IsNullOrEmpty(src)) return;

        bool hasAttr = src.Contains("[EraModule", StringComparison.Ordinal) ||
                       src.Contains("[EraGlobal", StringComparison.Ordinal) ||
                       src.Contains("[EraHostType", StringComparison.Ordinal);

        if (hasAttr)
        {
            foreach (Match m in CSharpEraClassRegex().Matches(src))
            {
                string attrKind = m.Groups[1].Value;
                string? explicitName = m.Groups[2].Success ? m.Groups[2].Value : null;
                string className = m.Groups[3].Value;
                int bodyStart = m.Index + m.Length;
                int lineNum = CountLinesUpTo(src, m.Index);
                string? body = ExtractBraceBody(src, bodyStart - 1);
                if (body is null) continue;

                var members = ParseCSharpMembers(body);
                if (attrKind == "EraModule")
                {
                    string modName = explicitName ?? DeriveModuleName(className);
                    if (modName is "Math" or "Str" or "Rng" or "Workspace") continue;
                    _csharpHostGlobals[modName] = new HostObjectType(modName, members);
                    _csharpHostLocations[modName] = (csPath, lineNum);
                }
                else if (attrKind == "EraGlobal")
                {
                    if (className == "EraBuildDslGlobals") continue;
                    foreach (var (k, v) in members)
                    {
                        if (v is FunctionType)
                        {
                            _csharpHostGlobals[k] = v;
                            _csharpHostLocations[k] = (csPath, lineNum);
                        }
                    }
                }
                else if (attrKind == "EraHostType")
                {
                    string typeName = explicitName ?? className;
                    _csharpHostTypes[typeName] = new HostObjectType(typeName, members);
                    _csharpHostLocations[typeName] = (csPath, lineNum);
                }
            }
        }

        // 扫描类似 `SetHostObject("guest", guest)` 或 `RegisterGlobal("guest", GuestProfile.HostType)` 的实例绑定
        if (src.Contains("RegisterGlobal", StringComparison.Ordinal) ||
            src.Contains("SetHostObject", StringComparison.Ordinal) ||
            src.Contains("ToLuaTable", StringComparison.Ordinal))
        {
            foreach (Match gm in CSharpHostGlobalBindRegex().Matches(src))
            {
                string globalName = gm.Groups[1].Value;
                string typeName = gm.Groups[2].Value;
                if (_csharpHostTypes.TryGetValue(typeName, out var hostType))
                {
                    _csharpHostGlobals[globalName] = hostType;
                    if (_csharpHostLocations.TryGetValue(typeName, out var loc))
                    {
                        _csharpHostLocations[globalName] = loc;
                    }
                }
            }

            // 匹配 `var guest = new GuestProfile ...` + `SetGlobal("guest", guest.ToLuaTable(...))` 或 `RegisterGlobal("guest", ...)`
            foreach (Match lm in CSharpLocalNewHostRegex().Matches(src))
            {
                string varName = lm.Groups[1].Value;
                string typeName = lm.Groups[2].Value;
                if (_csharpHostTypes.TryGetValue(typeName, out var hostType) &&
                    (src.Contains($"\"{varName}\"", StringComparison.Ordinal)))
                {
                    _csharpHostGlobals.TryAdd(varName, hostType);
                    if (_csharpHostLocations.TryGetValue(typeName, out var loc))
                    {
                        _csharpHostLocations.TryAdd(varName, loc);
                    }
                }
            }
        }
    }

    private static Dictionary<string, EraType> ParseCSharpMembers(string body)
    {
        var members = new Dictionary<string, EraType>(StringComparer.Ordinal);
        string[] lines = SplitLines(body);
        bool ignoreNext = false;
        string? customNameNext = null;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Contains("[EraIgnore", StringComparison.Ordinal))
            {
                ignoreNext = true;
                continue;
            }

            var nameAttr = CSharpEraNameAttrRegex().Match(trimmed);
            if (nameAttr.Success)
            {
                customNameNext = nameAttr.Groups[1].Value;
                continue;
            }

            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('['))
            {
                continue;
            }

            // 属性：public string Name { get; set; }
            var propMatch = CSharpPublicPropRegex().Match(trimmed);
            if (propMatch.Success)
            {
                if (!ignoreNext)
                {
                    string csharpType = propMatch.Groups[1].Value.Trim();
                    string propName = propMatch.Groups[2].Value;
                    string eraName = customNameNext ?? ToSnakeCase(propName);
                    members[eraName] = MapCSharpType(csharpType);
                }

                ignoreNext = false;
                customNameNext = null;
                continue;
            }

            // 方法：public async ValueTask<string> BrewDrinkAsync(string drinkName, int aromaLevel, CancellationToken ct)
            var methodMatch = CSharpPublicMethodRegex().Match(trimmed);
            if (methodMatch.Success)
            {
                if (!ignoreNext)
                {
                    string retTypeStr = methodMatch.Groups[1].Value.Trim();
                    string methodName = methodMatch.Groups[2].Value;
                    string rawParams = methodMatch.Groups[3].Value;
                    string stripped = methodName.EndsWith("Async", StringComparison.Ordinal) && methodName.Length > 5
                        ? methodName[..^5]
                        : methodName;
                    string eraName = customNameNext ?? ToSnakeCase(stripped);

                    var parameters = new List<(string Name, EraType Type, bool Optional)>();
                    if (!string.IsNullOrWhiteSpace(rawParams))
                    {
                        foreach (string seg in rawParams.Split(','))
                        {
                            string p = seg.Trim();
                            if (string.IsNullOrEmpty(p) || p.Contains("CancellationToken", StringComparison.Ordinal)) continue;
                            bool optional = p.Contains('=');
                            string beforeEq = optional ? p[..p.IndexOf('=')].Trim() : p;
                            int lastSpace = beforeEq.LastIndexOf(' ');
                            if (lastSpace <= 0) continue;
                            string pType = beforeEq[..lastSpace].Replace("params ", "").Trim();
                            string pName = beforeEq[(lastSpace + 1)..].Trim();
                            parameters.Add((ToSnakeCase(pName), MapCSharpType(pType), optional));
                        }
                    }

                    members[eraName] = new FunctionType(parameters, MapCSharpType(retTypeStr));
                }

                ignoreNext = false;
                customNameNext = null;
            }
        }

        return members;
    }

    private static EraType MapCSharpType(string raw)
    {
        string t = raw.Trim();
        if (t.StartsWith("ValueTask<", StringComparison.Ordinal) && t.EndsWith('>')) t = t[10..^1].Trim();
        else if (t.StartsWith("Task<", StringComparison.Ordinal) && t.EndsWith('>')) t = t[5..^1].Trim();
        else if (t is "Task" or "ValueTask" or "void") return EraType.Void;

        bool nullable = t.EndsWith('?');
        if (nullable) t = t[..^1].Trim();

        EraType mapped = t switch
        {
            "int" or "long" or "short" or "byte" => EraType.Int,
            "double" or "float" or "decimal" => EraType.Float,
            "bool" => EraType.Bool,
            "string" => EraType.String,
            _ when t.EndsWith("[]", StringComparison.Ordinal) => new ArrayType(MapCSharpType(t[..^2])),
            _ when t.StartsWith("List<", StringComparison.Ordinal) && t.EndsWith('>') => new ArrayType(MapCSharpType(t[5..^1])),
            _ => EraType.Any,
        };
        return nullable ? mapped.MakeNullable() : mapped;
    }

    private static string DeriveModuleName(string className)
    {
        string name = className;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
            name = name[3..];
        if (name.EndsWith("Module", StringComparison.Ordinal) && name.Length > 6)
            name = name[..^6];
        return name;
    }

    private static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' &&
                    (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string? ExtractBraceBody(string src, int openBraceIdx)
    {
        if (openBraceIdx < 0 || openBraceIdx >= src.Length || src[openBraceIdx] != '{') return null;
        int depth = 0;
        for (int i = openBraceIdx; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}')
            {
                depth--;
                if (depth == 0) return src[(openBraceIdx + 1)..i];
            }
        }

        return null;
    }

    private static int CountLinesUpTo(string src, int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < src.Length; i++)
        {
            if (src[i] == '\n') line++;
        }

        return line;
    }

    private EraVirtualFileSystem? BuildVirtualFileSystemForFile(string filePath, out string virtualFilePath)
    {
        string full = Path.GetFullPath(filePath);
        string? workspaceRoot = FindOwningWorkspaceRoot(full);
        if (workspaceRoot is null || !Directory.Exists(workspaceRoot))
        {
            virtualFilePath = Path.GetFileName(full);
            return null;
        }

        virtualFilePath = Path.GetRelativePath(workspaceRoot, full).Replace('\\', '/');
        var vfs = EraVirtualFileSystem.CreateSandboxedDirectory(workspaceRoot, readOnly: true);

        // 1. 挂载宿主/VS Code 配置中显式批准的外部只读模块（@alias/...）
        foreach (var (alias, rawDir) in _externalModules)
        {
            string resolvedDir = Path.IsPathRooted(rawDir)
                ? Path.GetFullPath(rawDir)
                : Path.GetFullPath(Path.Combine(workspaceRoot, rawDir));
            if (Directory.Exists(resolvedDir))
            {
                vfs.MountExternalDirectory(alias, resolvedDir);
            }
        }

        // 2. 若工作区下存在 mods/ 目录，自动挂载合法 Mod 包到 @<modAlias>/... 命名空间，方便 Mod 开发者跨 Mod 智能提示
        string modsDir = Path.Combine(workspaceRoot, "mods");
        if (Directory.Exists(modsDir))
        {
            try
            {
                foreach (var mod in EraModManager.DiscoverModsFromDirectory(modsDir))
                {
                    if (!vfs.HasExternalMount(mod.MountAlias))
                    {
                        vfs.MountExternal(mod.MountAlias, mod.FileSystem);
                    }
                }
            }
            catch
            {
                // 忽略个别损坏的 mod.json
            }
        }

        // 3. 将当前工作区内所有已打开但尚未落盘的编辑器缓冲区叠加到 VFS（编辑 .lua/.ers 实时生效）
        var rootJail = new EraPhysicalFileSystem(workspaceRoot, readOnly: true);
        foreach (var (openPath, openText) in _openDocuments)
        {
            if (rootJail.IsPhysicalPathWithinRoot(openPath))
            {
                string rel = Path.GetRelativePath(workspaceRoot, openPath).Replace('\\', '/');
                try
                {
                    vfs.SetOverlayFile(rel, openText);
                }
                catch
                {
                    // 忽略非法虚拟路径
                }
            }
        }

        return vfs;
    }

    private string? FindOwningWorkspaceRoot(string fullFilePath)
    {
        string? best = null;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string root in _rootFolders)
        {
            string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string withSep = normRoot + Path.DirectorySeparatorChar;
            if (fullFilePath.Equals(normRoot, cmp) || fullFilePath.StartsWith(withSep, cmp))
            {
                if (best is null || normRoot.Length > best.Length)
                {
                    best = normRoot;
                }
            }
        }

        return best ?? Path.GetDirectoryName(fullFilePath);
    }

    private AnalyzedDocument AnalyzeDocumentCore(string uri, string filePath, string text)
    {
        var fileKind = EraFileKindExtensions.FromFilePath(filePath);
        var catalog = BuildCatalogForFile(filePath, text, out bool isBuildScript);
        var vfs = BuildVirtualFileSystemForFile(filePath, out string virtualFilePath);

        var (astForImports, _) = EraParser.Parse(text, filePath, catalog);
        var resolvedImportPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var importedModules = new Dictionary<string, EraModuleExports>(StringComparer.Ordinal);

        if (astForImports is not null)
        {
            string? dir = Path.GetDirectoryName(filePath);
            foreach (var decl in astForImports.Declarations)
            {
                if (decl is not ImportDecl imp) continue;

                string? targetPath = null;
                if (vfs is not null)
                {
                    try
                    {
                        string? vfsResolved = vfs.ResolveImportPath(imp.ModulePath, virtualFilePath);
                        if (vfsResolved is not null)
                        {
                            targetPath = vfs.TryResolvePhysicalPath(vfsResolved);
                        }
                    }
                    catch (EraSecurityException)
                    {
                        // 越界或未授权外部模块：绝不读取磁盘，交由 EraTypeChecker 在导入处产出 ERA226 错误
                        continue;
                    }
                }
                else
                {
                    targetPath = ResolveRelativeModulePath(dir, imp.ModulePath);
                }

                if (targetPath is null) continue;

                resolvedImportPaths[imp.ModulePath] = targetPath;
                var exports = LoadModuleExports(targetPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { filePath }, vfs);
                if (exports is not null)
                {
                    importedModules[imp.ModulePath] = exports;
                }
            }
        }

        var compiler = new EraCompiler(catalog)
        {
            DiagnosticOptions = new EraDiagnosticOptions
            {
                EnableInfoHints = EnableInfoHints,
            },
        };

        var compileResult = compiler.Compile(
            text,
            filePath,
            useCache: false,
            importedModules: importedModules.Count > 0 ? importedModules : null,
            fileSystem: vfs,
            enforceWorkspaceBoundary: vfs is not null,
            virtualFilePath: virtualFilePath);

        string[] lines = SplitLines(text);
        return new AnalyzedDocument(
            uri,
            filePath,
            text,
            lines,
            fileKind,
            isBuildScript,
            compileResult,
            catalog,
            resolvedImportPaths,
            importedModules);
    }

    private EraModuleExports? LoadModuleExports(
        string modulePath,
        HashSet<string> visiting,
        EraVirtualFileSystem? activeVfs = null)
    {
        string full = Path.GetFullPath(modulePath);
        if (_exportsCache.TryGetValue(full, out var cached))
        {
            return cached;
        }

        if (!visiting.Add(full))
        {
            return null;
        }

        string? src = GetDocumentText(full);
        if (src is null) return null;

        // 原生 .lua 模块：直接复用升级版 LuaAnnotationLoader.AnalyzeModule（单点真源，免注解也能自动推导多行表、参数与返回类型）
        if (full.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
        {
            var luaExports = LuaAnnotationLoader.AnalyzeModule(src, full);
            _exportsCache[full] = luaExports;
            return luaExports;
        }

        var catalog = BuildCatalogForFile(full, src, out _);
        var (ast, _) = EraParser.Parse(src, full, catalog);
        if (ast is null) return null;

        var nestedVfs = activeVfs ?? BuildVirtualFileSystemForFile(full, out _);
        string? nestedVirtual = null;
        string? owningRoot = FindOwningWorkspaceRoot(full);
        if (owningRoot is not null)
        {
            nestedVirtual = Path.GetRelativePath(owningRoot, full).Replace('\\', '/');
        }

        var nestedImports = new Dictionary<string, EraModuleExports>(StringComparer.Ordinal);
        string? dir = Path.GetDirectoryName(full);
        foreach (var decl in ast.Declarations)
        {
            if (decl is ImportDecl imp)
            {
                string? resolved = null;
                if (nestedVfs is not null && nestedVirtual is not null)
                {
                    try
                    {
                        string? vfsRes = nestedVfs.ResolveImportPath(imp.ModulePath, nestedVirtual);
                        if (vfsRes is not null) resolved = nestedVfs.TryResolvePhysicalPath(vfsRes);
                    }
                    catch (EraSecurityException)
                    {
                        continue;
                    }
                }
                else
                {
                    resolved = ResolveRelativeModulePath(dir, imp.ModulePath);
                }

                if (resolved is not null)
                {
                    var nested = LoadModuleExports(resolved, visiting, nestedVfs);
                    if (nested is not null) nestedImports[imp.ModulePath] = nested;
                }
            }
        }

        var compiler = new EraCompiler(catalog);
        var res = compiler.Compile(
            src,
            full,
            useCache: false,
            importedModules: nestedImports.Count > 0 ? nestedImports : null,
            fileSystem: nestedVfs,
            enforceWorkspaceBoundary: nestedVfs is not null,
            virtualFilePath: nestedVirtual);
        if (res.Ast is not null) _astCache[full] = res.Ast;
        if (res.TypeInfo is not null)
        {
            var exports = AugmentGeneratedPartialExports(res.Ast, res.TypeInfo.Exports);
            _exportsCache[full] = exports;
            return exports;
        }

        return null;
    }

    /// <summary>
    /// 为标记了内置 <c>@AutoSummary</c> / 常见 <c>@AutoSnapshot</c> 的 <c>partial class</c>
    /// 补充静态生成的方法签名，避免跨文件调用 <c>tracker.describe()</c> 时缺少补全或误报。
    /// </summary>
    private static EraModuleExports AugmentGeneratedPartialExports(EraScriptFile? ast, EraModuleExports exports)
    {
        if (ast is null) return exports;
        Dictionary<string, EraType>? updatedTypes = null;

        foreach (var cls in ast.Declarations.OfType<ClassDecl>())
        {
            if (!cls.IsPartial || !exports.NamedTypes.TryGetValue(cls.Name, out var existing) || existing is not ClassType ct)
            {
                continue;
            }

            bool hasAutoSummary = cls.Attributes.Any(a => a.Name == "AutoSummary");
            bool hasAutoSnapshot = cls.Attributes.Any(a => a.Name == "AutoSnapshot");
            if (!hasAutoSummary && !hasAutoSnapshot) continue;

            var members = new Dictionary<string, ClassMemberInfo>(ct.Members, StringComparer.Ordinal);
            if (hasAutoSummary)
            {
                members.TryAdd("describe", new ClassMemberInfo("describe", new FunctionType([], EraType.String), true, false, true, false, false));
            }

            if (hasAutoSnapshot)
            {
                members.TryAdd("to_snapshot", new ClassMemberInfo("to_snapshot", new FunctionType([], EraType.Any), true, false, true, false, false));
                members.TryAdd("snapshot_fields", new ClassMemberInfo("snapshot_fields", new FunctionType([], new ArrayType(EraType.String)), true, false, true, false, false));
            }

            updatedTypes ??= new Dictionary<string, EraType>(exports.NamedTypes, StringComparer.Ordinal);
            updatedTypes[cls.Name] = ct with { Members = members };
        }

        return updatedTypes is null
            ? exports
            : new EraModuleExports(exports.VirtualPath, exports.Values, updatedTypes, exports.ClassDecls, exports.FunctionDecls);
    }

    private HostTypeCatalog BuildCatalogForFile(string filePath, string source, out bool isBuildScript)
    {
        var catalog = HostTypeCatalog.CreateDefault();

        // 1. 零反射注册 CoreStd（Math / Str / Rng）
        EraMathModule.RegisterToCatalog(catalog);
        EraStrModule.RegisterToCatalog(catalog);
        EraRngModule.RegisterToCatalog(catalog);

        // 2. 注入工作区 .erc 索引（角色、素質、标志等）
        if (catalog.NamedTypes.TryGetValue("Chara", out var charaType))
        {
            foreach (var (key, _) in _charas)
            {
                catalog.RegisterGlobal(key, charaType);
            }
        }

        foreach (var (_, info) in _talents)
        {
            if (info.TalentDefinition is not null)
            {
                catalog.RegisterTalent(info.TalentDefinition);
            }
        }

        // 3. 注入工作区 C# [EraModule] / [EraGlobal] / [EraHostType] 绑定
        foreach (var (k, v) in _csharpHostTypes)
        {
            if (!catalog.NamedTypes.ContainsKey(k)) catalog.RegisterType(k, v);
        }

        foreach (var (k, v) in _csharpHostGlobals)
        {
            if (!catalog.Globals.ContainsKey(k)) catalog.RegisterGlobal(k, v);
        }

        // 4. 向上查找最近的 .luarc.json 并加载原生 Lua 生态类型（支持 lua_interop 示例等）
        string? nearestLuaRc = FindNearestLuaRc(filePath);
        if (nearestLuaRc is not null)
        {
            try
            {
                catalog.LoadFromLuaRc(nearestLuaRc, loadStdLib: true);
            }
            catch
            {
                // 忽略损坏的 .luarc.json
            }
        }

        // 5. 加载工作区自动生成的 *.meta.lua
        foreach (string metaPath in _workspaceMetaLuaFiles)
        {
            try
            {
                catalog.LoadLuaFile(metaPath);
            }
            catch
            {
                // 忽略个别解析失败
            }
        }

        // 6. 若为 build.ers 或源代码生成器脚本，自动注册 Xmake 构建 DSL 与强类型 GeneratorContext
        isBuildScript = LooksLikeBuildOrGeneratorScript(filePath, source);
        if (isBuildScript)
        {
            RegisterBuildAndGeneratorDsl(catalog);
        }

        // 7. 常用舞台演出全局函数补充
        RegisterCommonStageGlobals(catalog);

        return catalog;
    }

    private static void RegisterCommonStageGlobals(HostTypeCatalog catalog)
    {
        void RegisterIfMissing(string name, EraType type)
        {
            if (!catalog.Globals.ContainsKey(name))
            {
                catalog.RegisterGlobal(name, type);
            }
        }

        RegisterIfMissing("bgm", new FunctionType([("track", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("sfx", new FunctionType([("sound", EraType.String, false)], EraType.Void));
        RegisterIfMissing("se", new FunctionType([("clip", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("bg", new FunctionType([("image", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("camera_zoom", new FunctionType([("scale", EraType.Float, false), ("duration", EraType.Float, true)], EraType.Void));
    }

    private static void RegisterBuildAndGeneratorDsl(HostTypeCatalog catalog)
    {
        EraWorkspaceModule.RegisterToCatalog(catalog);
        EraBuildDslGlobals.RegisterToCatalog(catalog);
        EraBuildDslGlobals.RegisterConstantsToCatalog(catalog);

        var genConfigType = new HostObjectType(
            "GeneratorConfigInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["kind"] = EraType.String,
                ["key"] = EraType.String,
                ["file"] = EraType.String,
                ["fields"] = new HostObjectType("ConfigFields", new Dictionary<string, EraType>(), AllowDynamicMembers: true),
            });

        var genClassType = new HostObjectType(
            "GeneratorClassInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_partial"] = EraType.Bool,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["attributes"] = new ArrayType(EraType.String),
                ["fields"] = new ArrayType(EraType.String),
                ["methods"] = new ArrayType(EraType.String),
            });

        var genEnumType = new HostObjectType(
            "GeneratorEnumInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_partial"] = EraType.Bool,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["members"] = new ArrayType(EraType.String),
            });

        var genFnType = new HostObjectType(
            "GeneratorFunctionInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["attributes"] = new ArrayType(EraType.String),
            });

        var genContextType = new HostObjectType(
            "GeneratorContext",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["workspace"] = EraType.String,
                ["project"] = EraType.String,
                ["version"] = EraType.String,
                ["add_source"] = new FunctionType([("hint_name", EraType.String, false), ("source", EraType.String, false)], EraType.Void),
                ["report_error"] = new FunctionType([("code", EraType.String, false), ("message", EraType.String, false)], EraType.Void),
                ["report_warning"] = new FunctionType([("code", EraType.String, false), ("message", EraType.String, false)], EraType.Void),
                ["configs"] = new FunctionType([("kind", EraType.String, true)], new ArrayType(genConfigType)),
                ["classes"] = new FunctionType([("attribute", EraType.String, true)], new ArrayType(genClassType)),
                ["enums"] = new FunctionType([], new ArrayType(genEnumType)),
                ["functions"] = new FunctionType([("attribute", EraType.String, true)], new ArrayType(genFnType)),
            });

        catalog
            .RegisterType("GeneratorContext", genContextType)
            .RegisterType("GeneratorConfigInfo", genConfigType)
            .RegisterType("GeneratorClassInfo", genClassType)
            .RegisterType("GeneratorEnumInfo", genEnumType)
            .RegisterType("GeneratorFunctionInfo", genFnType)
            .RegisterGlobal("OUTPUT_DIR", EraType.String.MakeNullable())
            .RegisterGlobal("on_generate", new FunctionType(
                [("callback", new FunctionType([("ctx", genContextType, false)], EraType.Void), false)],
                EraType.Void));
    }

    private static bool LooksLikeBuildOrGeneratorScript(string filePath, string source)
    {
        string fileName = Path.GetFileName(filePath);
        if (fileName.Equals("build.ers", StringComparison.OrdinalIgnoreCase)) return true;

        string normalized = filePath.Replace('\\', '/');
        if (normalized.Contains("/generators/", StringComparison.OrdinalIgnoreCase)) return true;

        return BuildDslHintRegex().IsMatch(source);
    }

    [GeneratedRegex(@"(?m)^\s*(set_project|target|option|rule|generator)\s*\(")]
    private static partial Regex BuildDslHintRegex();

    [GeneratedRegex(@"\[(EraModule|EraGlobal|EraHostType)(?:\s*\(\s*""([^""]+)""\s*\))?\s*\][\s\r\n]+public\s+(?:sealed\s+|static\s+)?partial\s+(?:class|record)\s+([A-Za-z_][A-Za-z0-9_]*)[^{]*\{")]
    private static partial Regex CSharpEraClassRegex();

    [GeneratedRegex(@"\[EraName\s*\(\s*""([^""]+)""\s*\)\]")]
    private static partial Regex CSharpEraNameAttrRegex();

    [GeneratedRegex(@"^public\s+(?:static\s+)?([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{\s*get\b")]
    private static partial Regex CSharpPublicPropRegex();

    [GeneratedRegex(@"^public\s+(?:static\s+)?(?:async\s+)?([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)")]
    private static partial Regex CSharpPublicMethodRegex();

    [GeneratedRegex(@"(?:RegisterGlobal|SetHostObject)\s*\(\s*""([A-Za-z_][A-Za-z0-9_]*)""\s*,\s*([A-Za-z_][A-Za-z0-9_]*)\.")]
    private static partial Regex CSharpHostGlobalBindRegex();

    [GeneratedRegex(@"(?:var|[A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*new\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex CSharpLocalNewHostRegex();

    private string? FindNearestLuaRc(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, ".luarc.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (_rootFolders.Any(r => dir.Equals(r, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public static string? ResolveRelativeModulePath(string? currentDir, string modulePath)
    {
        if (string.IsNullOrWhiteSpace(currentDir) || string.IsNullOrWhiteSpace(modulePath)) return null;

        string candidate = Path.IsPathRooted(modulePath)
            ? modulePath
            : Path.GetFullPath(Path.Combine(currentDir, modulePath));

        if (File.Exists(candidate)) return candidate;
        if (File.Exists(candidate + ".ers")) return candidate + ".ers";
        if (File.Exists(candidate + ".lua")) return candidate + ".lua";
        if (File.Exists(candidate + ".erc")) return candidate + ".erc";
        return null;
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

    private static string FormatExprSummary(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => s.Value,
        IntLiteralExpr i => i.Value.ToString(),
        FloatLiteralExpr f => f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        BoolLiteralExpr b => b.Value ? "true" : "false",
        UnaryExpr { Operator: "-", Operand: IntLiteralExpr i } => (-i.Value).ToString(),
        ArrayLiteralExpr arr => "[" + string.Join(", ", arr.Elements.Select(e => FormatExprSummary(e.Expression))) + "]",
        ObjectLiteralExpr obj => "{ " + string.Join(", ", obj.Entries.Where(e => e.Key is not null).Select(e => $"{e.Key}: {FormatExprSummary(e.Value)}")) + " }",
        _ => "...",
    };
}
