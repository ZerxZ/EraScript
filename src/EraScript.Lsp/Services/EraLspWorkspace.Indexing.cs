using EraScript.Ast;
using EraScript.Config;
using EraScript.Kojo;
using EraScript.Lsp.Services.Compatibility;
using EraScript.Lsp.Services.Configuration;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private void RebuildWorkspaceIndexUnsafe()
    {
        _cache = new();
        _stageManifests.Clear();
        _configSchemas.Clear();
        _workspaceMetaLuaFiles.Clear();

        var configs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var csFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in LspWorkspaceScanner.Files(_rootFolders))
        {
            if (file.EndsWith(".erc", StringComparison.OrdinalIgnoreCase)) configs.Add(file);
            else if (file.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase)) _workspaceMetaLuaFiles.Add(file);
            else if (LspWorkspaceScanner.IsHostSource(file)) csFiles.Add(file);
        }

        // 编辑器可能已新建配置文件，磁盘上尚无对应条目。
        configs.UnionWith(_openDocuments.Keys.Where(path => path.EndsWith(".erc", StringComparison.OrdinalIgnoreCase)));
        _workspaceMetaLuaFiles.Sort(StringComparer.OrdinalIgnoreCase);
        csFiles.UnionWith(_openDocuments.Keys.Where(LspWorkspaceScanner.IsHostSource));
        Entities = IndexConfigs(configs);
        _hostIndex = CSharpHostIndex.Build(csFiles, GetDocumentText);
    }

    private ConfigEntityIndex IndexConfigs(IEnumerable<string> paths)
    {
        var entities = new ConfigEntityIndex();
        var catalogs = new Dictionary<IReadOnlyList<EraConfigKindDescriptor>, HostTypeCatalog>(ReferenceEqualityComparer.Instance);
        foreach (string path in paths)
        {
            string? source = GetDocumentText(path);
            if (string.IsNullOrWhiteSpace(source)) continue;
            var schema = ConfigSchema(path);
            var key = schema ?? Array.Empty<EraConfigKindDescriptor>();
            if (!catalogs.TryGetValue(key, out var catalog))
            {
                catalog = HostTypeCatalog.CreateDefault();
                ConfigureHostCatalog(catalog, schema);
                EraBuiltInKojo.RegisterCommonStageGlobalsIfMissing(catalog);
                entities.IncludeCatalog(catalog);
                catalogs.Add(key, catalog);
            }

            // 有明确配置目录时保留未知块的报错，避免把拼错的块名推断成新的类型。
            var (ast, _) = EraParser.ParseEraCode(source, path, EraFileKind.Config,
                customConfigKinds: catalog.CustomConfigKinds,
                customConfigKindAliases: catalog.CustomConfigKindAliases,
                configDesugarCatalog: catalog.ConfigDesugarCatalog,
                resolveConfigKinds: ConfigureCatalog is null && schema is null ? ResolveKinds : null);
            if (ast is null) continue;
            _cache.SyntaxTrees[path] = ast;
            entities.Add(ast, source, catalog);

            IReadOnlySet<string>? ResolveKinds(IReadOnlyList<EraDecl> declarations)
            {
                var kinds = ConfigKindInference.Find(declarations, catalog);
                if (kinds is null) return null;
                entities.RememberKinds(path, kinds);
                return kinds;
            }
        }

        entities.IndexActors(_actorConfigKinds);
        return entities;
    }
}
