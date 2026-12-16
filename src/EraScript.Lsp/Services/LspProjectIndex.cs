using EraScript.Config;
using EraScript.Kojo;
using EraScript.Lsp.Services.Compatibility;
using EraScript.Lsp.Services.Configuration;
using EraScript.Lsp.Services.Modules;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

/// <summary>一组工作区根对应的项目索引。构建期间只读取调用者提供的缓冲区和挂载快照。</summary>
internal sealed class LspProjectIndex(string[] roots, string[] actorKinds, Action<HostTypeCatalog>? configureCatalog)
{
    private readonly SortedDictionary<string, ConfigFileIndex> _configFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IReadOnlyList<EraConfigKindDescriptor>, HostTypeCatalog> _indexCatalogs =
        new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<string, IReadOnlyList<EraConfigKindDescriptor>?> _schemas = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<string> Roots => roots;
    internal List<string> MetaLuaFiles { get; } = [];
    internal CSharpHostIndex Host { get; private set; } = new();
    internal ConfigEntityIndex Entities { get; private set; } = new();
    internal ConfigFileIndex? Config(string path) => _configFiles.GetValueOrDefault(path);

    internal LspDocumentCache Build(IReadOnlyDictionary<string, string> open, IReadOnlyDictionary<string, string> mounts,
        CancellationToken cancellationToken)
    {
        string? Read(string path) => ReadDocument(path, open);

        var configs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var csFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in LspWorkspaceScanner.Files(roots, cancellationToken))
        {
            if (file.EndsWith(".erc", StringComparison.OrdinalIgnoreCase)) configs.Add(file);
            else if (file.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase)) MetaLuaFiles.Add(file);
            else if (LspWorkspaceScanner.IsHostSource(file)) csFiles.Add(file);
        }

        // 编辑器可能已新建配置文件，磁盘上尚无对应条目。
        configs.UnionWith(open.Keys.Where(path => path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase)));
        MetaLuaFiles.Sort(StringComparer.OrdinalIgnoreCase);
        csFiles.UnionWith(open.Keys.Where(LspWorkspaceScanner.IsHostSource));
        // 每次扫描独立缓存，连同“没有清单”的结果一起复用。目录边界仍由 VFS 判定。
        var schemas = new Dictionary<string, IReadOnlyList<EraConfigKindDescriptor>?>(StringComparer.Ordinal);
        foreach (string path in configs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = Path.GetDirectoryName(path) ?? "";
            if (!schemas.TryGetValue(directory, out var schema))
                schemas[directory] = schema = ConfigSchema(path, mounts, open);
            IndexConfig(path, Read(path), schema);
        }
        Entities = BuildConfigIndex(cancellationToken);
        Host = CSharpHostIndex.Build(csFiles, Read, cancellationToken);
        return CreateCache(cancellationToken);
    }

    // 嵌入式宿主已经声明完整契约，不用工作区中的文本覆盖它。
    internal IReadOnlyList<EraConfigKindDescriptor>? ConfigSchema(string path, IReadOnlyDictionary<string, string> mounts,
        IReadOnlyDictionary<string, string> open) => configureCatalog is null
            ? new LspProjectFiles(path, roots, mounts, open).NearestManifest(EraConfigSchema.FileName, _schemas, EraConfigSchema.Parse)
            : null;

    internal void ConfigureHostCatalog(HostTypeCatalog catalog, IReadOnlyList<EraConfigKindDescriptor>? schema)
    {
        configureCatalog?.Invoke(catalog);
        if (schema is not null)
            foreach (var descriptor in schema)
                catalog.RegisterConfigDescriptor(descriptor);
        foreach (var kind in actorKinds)
            if (!catalog.ConfigDesugarCatalog.IsConfigKind(kind)) catalog.RegisterConfigKind(kind);
    }

    internal static string? ReadDocument(string filePath, IReadOnlyDictionary<string, string> open)
    {
        string normalized = Path.GetFullPath(filePath);
        if (open.TryGetValue(normalized, out var text))
        {
            return text;
        }

        if (File.Exists(normalized))
        {
            try
            {
                return File.ReadAllText(normalized);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    internal void IndexConfig(string path, string? source, IReadOnlyList<EraConfigKindDescriptor>? schema)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            _configFiles.Remove(path);
            return;
        }

        var key = schema ?? Array.Empty<EraConfigKindDescriptor>();
        if (!_indexCatalogs.TryGetValue(key, out var catalog))
        {
            catalog = HostTypeCatalog.CreateDefault();
            ConfigureHostCatalog(catalog, schema);
            EraBuiltInKojo.RegisterCommonStageGlobalsIfMissing(catalog);
            _indexCatalogs.Add(key, catalog);
        }

        _configFiles[path] = new ConfigFileIndex(path, source, catalog, configureCatalog is null && schema is null);
    }

    internal bool ReplaceEntities(ConfigFileIndex? before, ConfigFileIndex? after)
    {
        var replacement = Entities.ReplaceValues(before, after, actorKinds);
        Entities = replacement ?? BuildConfigIndex();
        return replacement is not null;
    }

    internal LspDocumentCache CreateCache(CancellationToken cancellationToken = default)
    {
        var cache = new LspDocumentCache();
        foreach (var (path, file) in _configFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Ast is not null) cache.SyntaxTrees[path] = file.Ast;
        }
        return cache;
    }

    private ConfigEntityIndex BuildConfigIndex(CancellationToken cancellationToken = default)
    {
        var entities = new ConfigEntityIndex();
        var seen = new HashSet<HostTypeCatalog>(ReferenceEqualityComparer.Instance);
        foreach (var (path, file) in _configFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Add(file.Catalog)) entities.IncludeCatalog(file.Catalog);
            entities.Add(path, file);
        }

        entities.IndexActors(actorKinds);
        return entities;
    }
}
