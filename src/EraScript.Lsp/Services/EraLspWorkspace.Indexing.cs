using EraScript.Lsp.Services.Modules;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private long _revision;
    private long _projectRevision;
    private CancellationTokenSource? _rootScan;
    private string[]? _requestedRoots;

    private void RecordChange(bool affectsProject)
    {
        _revision++;
        // 普通 .ers / .erk 输入只改动分析和引用，连续输入时也允许配置与宿主索引完成。
        if (affectsProject) _projectRevision++;
    }

    private static string[] NormalizeRoots(IEnumerable<string> roots) =>
        roots.Select(UriToFilePath).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public void SetWorkspaceRoots(IEnumerable<string> rootUrisOrPaths)
    {
        var roots = NormalizeRoots(rootUrisOrPaths);
        lock (_sync)
        {
            _rootScan?.Cancel();
            _requestedRoots = null;
            RebuildWorkspaceIndexUnsafe(roots);
        }
    }

    /// <summary>后台构建索引。发布成功返回 true，被更新的根目录请求取代时返回 false。调用者取消时抛出取消异常。</summary>
    public async Task<bool> SetWorkspaceRootsAsync(IEnumerable<string> rootUrisOrPaths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var roots = NormalizeRoots(rootUrisOrPaths);
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            scan.Token.ThrowIfCancellationRequested();
            _rootScan?.Cancel();
            _rootScan = scan;
            _requestedRoots = roots;
        }

        try
        {
            await BuildAndPublishAsync(roots, scan.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_rootScan, scan))
                {
                    _rootScan = null;
                    _requestedRoots = null;
                }
            }
        }
    }

    // 连续的工作区增删通知以最近一次请求为基准，查询仍使用已发布的根目录。
    internal Task<bool> ChangeFoldersAsync(IEnumerable<string> removed, IEnumerable<string> added, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var roots = (_requestedRoots ?? _project.Roots).Except(removed.Select(UriToFilePath), StringComparer.OrdinalIgnoreCase);
            return SetWorkspaceRootsAsync(roots.Concat(added), cancellationToken);
        }
    }

    internal async Task<string[]> ApplyDiskChangesAsync(IEnumerable<string> uris, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var paths = uris.Select(UriToFilePath).ToArray();
        lock (_sync)
        {
            bool rebuild = paths.Any(AffectsProjectIndex);
            RecordChange(rebuild);
            if (!rebuild) return Invalidate(paths, membershipMayChange: true);
        }

        await BuildAndPublishAsync(null, cancellationToken).ConfigureAwait(false);
        return OpenEraFiles();
    }

    private async Task BuildAndPublishAsync(string[]? requestedRoots, CancellationToken cancellationToken)
    {
        while (true)
        {
            LspProjectIndex project;
            Dictionary<string, string> open, mounts;
            long revision;
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                revision = _projectRevision;
                project = new(requestedRoots ?? _project.Roots.ToArray(), _actorConfigKinds, ConfigureCatalog);
                open = new(_openDocuments, StringComparer.OrdinalIgnoreCase);
                mounts = new(_externalModules, StringComparer.OrdinalIgnoreCase);
            }

            var cache = await Task.Run(() => project.Build(open, mounts, cancellationToken), cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 扫描期间文档、挂载或宿主契约可能改变。保留切换目录的意图，用当前输入重建。
                if (_projectRevision != revision) continue;
                Publish(project, cache);
                return;
            }
        }
    }

    private void RebuildWorkspaceIndexUnsafe(string[]? roots = null)
    {
        var project = new LspProjectIndex(roots ?? _project.Roots.ToArray(), _actorConfigKinds, ConfigureCatalog);
        Publish(project, project.Build(_openDocuments, _externalModules, CancellationToken.None));
    }

    private void Publish(LspProjectIndex project, LspDocumentCache cache)
    {
        _stageManifests.Clear();
        _references = null;
        _cache = cache;
        _project = project;
        RecordChange(affectsProject: true);
    }

    private string[] UpdateConfig(string path, string source)
    {
        var previous = Entities;
        var before = _project.Config(path);
        _project.IndexConfig(path, source, _project.ConfigSchema(path, _externalModules, _openDocuments));
        var after = _project.Config(path);
        if (before is not null && after is not null && !ReferenceEquals(before.Catalog, after.Catalog))
        {
            // 打开文件时可能刚发现一份更近的清单。同目录其他配置也要重新解释。
            RebuildWorkspaceIndexUnsafe();
            return OpenEraFiles();
        }
        bool valuesOnly = _project.ReplaceEntities(before, after);

        // 每份分析都持有自己的目录，未使用过的角色也可能出现在下一次补全中。
        if (!valuesOnly && !Entities.HasSameSymbols(previous))
        {
            _cache = _project.CreateCache();
            return OpenEraFiles();
        }

        var affected = _cache.Invalidate([path]);
        if (after?.Ast is { } ast) _cache.SyntaxTrees[path] = ast;

        // ERA229 在发布诊断时查询最新的实体表。键集合变化时只通知对应配置，无需丢弃其分析。
        if (!valuesOnly)
        {
            var changedKinds = Entities.ChangedKeyKinds(previous, before, after);
            if (changedKinds.Count != 0)
                foreach (var open in _openDocuments.Keys)
                    if (_project.Config(open) is { } file && file.ReferencesAny(changedKinds))
                        affected.Add(open);
        }

        return affected.Where(file => _openDocuments.ContainsKey(file) && IsEraSourceFile(file)).ToArray();
    }
}
