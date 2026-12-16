namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private LspReferenceIndex? _references;

    internal long Revision
    {
        get { lock (_sync) return _revision; }
    }

    internal string[] ReferenceCandidates(string name, CancellationToken cancellationToken, string? replacement = null)
    {
        while (true)
        {
            long revision;
            LspReferenceIndex index;
            bool discover, initial;
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_references is { IsCurrent: true }) return _references.Candidates(name, replacement);
                revision = _revision;
                initial = _references is null;
                index = _references ?? new();
                discover = index.NeedsDiscovery;
            }

            // 磁盘扫描和词法分析不占用工作区锁。一次查询只提交同一版本的完整变更。
            var files = discover ? AllEraFiles(cancellationToken).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            string[] pending;
            lock (_sync)
            {
                if (revision != _revision || _references is { IsCurrent: true }) continue;
                pending = index.Pending(files);
            }

            var changes = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                changes[path] = (files is null || files.Contains(path)) && GetDocumentText(path) is { } source
                    ? LspReferenceIndex.CollectNames(path, source, cancellationToken)
                    : null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (initial) index.Apply(changes);

            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (revision != _revision) continue;
                _references ??= index;
                if (!_references.IsCurrent) _references.Apply(changes);
                return _references.Candidates(name, replacement);
            }
        }
    }
}
