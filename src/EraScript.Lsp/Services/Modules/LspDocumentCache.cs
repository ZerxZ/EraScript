using EraScript.Ast;
using EraScript.Semantics;
using EraScript.Workspace.Dependencies;

namespace EraScript.Lsp.Services.Modules;

/// <summary>缓存与依赖边在工作区锁内一起更新。影响范围按物理路径传播，导出只能在原来的挂载上下文中复用。</summary>
internal sealed class LspDocumentCache
{
    private sealed record CachedExports(string Root, string VirtualPath, EraModuleExports Symbols);

    private readonly Dictionary<string, CachedExports> _exports = new(StringComparer.OrdinalIgnoreCase);
    private readonly InvalidationGraph _dependencies = new();

    public Dictionary<string, AnalyzedDocument> Documents { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, EraScriptFile> SyntaxTrees { get; } = new(StringComparer.OrdinalIgnoreCase);

    public EraModuleExports? FindExports(string root, ModulePath path) =>
        _exports.TryGetValue(path.Physical, out var cached) &&
        cached.Root == root && cached.VirtualPath == path.Virtual ? cached.Symbols : null;

    public void StoreExports(string root, ModulePath path, EraModuleExports exports) =>
        _exports[path.Physical] = new(root, path.Virtual, exports);

    public void Observe(string candidate, string importer) =>
        _dependencies.AddDependent(candidate, importer);

    public HashSet<string> Invalidate(IEnumerable<string> changed)
    {
        var affected = new HashSet<string>(changed, StringComparer.OrdinalIgnoreCase);
        _dependencies.IncludeAffectedFiles(affected, previous: null);
        foreach (var path in affected)
        {
            Documents.Remove(path);
            SyntaxTrees.Remove(path);
            _exports.Remove(path);
            _dependencies.RemoveInputs(path);
        }
        return affected;
    }
}
