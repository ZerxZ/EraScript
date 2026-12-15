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
        HostTypeCatalog? catalog = null;
        if (ConfigureCatalog is not null)
        {
            catalog = HostTypeCatalog.CreateDefault();
            ConfigureCatalog(catalog);
        }

        var entities = new ConfigEntityIndex();
        foreach (string path in paths)
        {
            string? source = GetDocumentText(path);
            if (string.IsNullOrWhiteSpace(source)) continue;
            var (ast, _) = EraParser.Parse(source, path, catalog);
            if (ast is null) continue;
            _cache.SyntaxTrees[path] = ast;
            entities.Add(ast, source, catalog);
        }

        return entities;
    }
}
