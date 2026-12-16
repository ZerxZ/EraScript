using EraScript.Ast;
using EraScript.Compilation;
using EraScript.Semantics;
using EraScript.Workspace.Configuration;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.HotReload;

internal sealed record ReloadPlan(
    SourceBatch Batch,
    IReadOnlyList<ParsedSource> Targets,
    IReadOnlyDictionary<string, ResolvedConfig> Configs,
    ConfigDependencies ConfigDependencies);

/// <summary>根据文件变动、目录版本和上次的依赖关系选择本轮要编译的文件。发布失败的路径留待重试。</summary>
internal sealed class ReloadPlanner(EraCompiler compiler)
{
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Source, string Dependent)> _inheritance = [];
    private ReloadLayout? _layout;
    private ConfigDependencies _dependencies = new();
    private IReadOnlyDictionary<string, ResolvedConfig> _configs = new Dictionary<string, ResolvedConfig>();
    private long _indexedVersion = compiler.Catalog.Version;
    private string _diagnosticOptions = compiler.DiagnosticOptions.ComputeCacheKey();

    public bool CatalogChanged => _indexedVersion != compiler.Catalog.Version;
    private bool OptionsChanged => _diagnosticOptions != compiler.DiagnosticOptions.ComputeCacheKey();
    public bool HasPending => _pending.Count > 0 || CatalogChanged || OptionsChanged;

    public void MarkChanged(string path) => _pending.Add(path);
    public void MarkPublished(string path) => _pending.Remove(path);

    public ReloadPlan Prepare(IReadOnlyList<ParsedSource> files, bool initial, Func<string, CatalogReads?> previousReads)
    {
        bool rebuildAll = initial || CatalogChanged || OptionsChanged;
        if (!rebuildAll && _layout is not null && _layout.TryUpdate(files))
        {
            var current = _layout.Batch;
            current.Changes.IncludeAffectedFiles(_pending, previous: null);
            _pending.RemoveWhere(path => !_layout.Contains(path));
            return SelectTargets(current);
        }

        if (rebuildAll) _pending.UnionWith(files.Select(file => file.Path));

        var ordered = files.OrderBy(file => CompilationOrder.Layer(file.Kind)).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var batch = SourceBatch.Prepare(ordered, [], autoIncludeConfigDefaults: true);
        if (rebuildAll || _pending.Any(path => EraFileKindExtensions.FromFilePath(path) == EraFileKind.Config))
            RefreshConfigs(batch);

        foreach (var (source, dependent) in _inheritance)
            batch.Changes.AddDependent(source, dependent);

        // 旧的使用方也可能引用本次新增的符号。首次分析和源码改动后的新依赖在编译时登记。
        foreach (var file in batch.Ordered)
            if (previousReads(file.Path) is { } reads)
                _dependencies.Link(file.Path, reads, batch.Changes);

        _indexedVersion = compiler.Catalog.Version;
        _diagnosticOptions = compiler.DiagnosticOptions.ComputeCacheKey();
        _pending.UnionWith(batch.Diagnostics.ErrorPaths);
        batch.Changes.IncludeAffectedFiles(_pending, _layout?.Batch.Changes);
        var configEdits = new ConfigValueEdits(compiler.Catalog.ConfigDesugarCatalog,
            _inheritance.Select(edge => edge.Source));
        _layout = new ReloadLayout(files, batch, configEdits);

        // 删除的路径参与旧图传播，随后从待编译集合移除。
        _pending.IntersectWith(files.Select(file => file.Path));
        return SelectTargets(batch);
    }

    private ReloadPlan SelectTargets(SourceBatch batch)
    {
        var targets = batch.Ordered.Where(file => _pending.Contains(file.Path)).ToArray();
        return new ReloadPlan(batch, targets, _configs, _dependencies);
    }

    private void RefreshConfigs(SourceBatch batch)
    {
        _inheritance.Clear();
        _dependencies = new ConfigDependencies();
        var index = new ConfigIndex(compiler.Catalog, autoIncludeDefaults: true, _dependencies.Register);
        _configs = index.Prepare(batch.Ordered, batch.Diagnostics,
            (source, dependent) => _inheritance.Add((source, dependent)));
    }
}
