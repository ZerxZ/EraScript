using EraScript.Semantics;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.HotReload;

/// <summary>管理内存中的源码和上次交付的路径。删除后在同一批恢复原路径时，宿主只收到更新。</summary>
internal sealed class ReloadSources(Action<string> markChanged)
{
    internal sealed class TrackedUnit(string path, string source)
    {
        private string? _sourceHash;
        public string Path { get; } = path;
        public string Source { get; } = source;
        public string SourceHash => _sourceHash ??= LuaOutputCache.SourceHash(Path, Source);
        public ParsedSource? Parsed { get; set; }
        public CatalogReads? Reads { get; set; }
        public EraCompileResult? Compiled { get; set; }
    }

    private readonly Dictionary<string, TrackedUnit> _units = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _published = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

    public TrackedUnit this[string path] => _units[path];
    public IReadOnlyCollection<string> Paths => _units.Keys;
    public IReadOnlyCollection<string> Removed => _removed;

    public EraCompileResult? GetUnit(string virtualPath) =>
        _units.GetValueOrDefault(SourcePaths.Normalize(virtualPath))?.Compiled;

    public void Set(string virtualPath, string source)
    {
        string path = SourcePaths.Normalize(virtualPath);
        if (_units.TryGetValue(path, out var existing) && existing.Source == source) return;
        _removed.Remove(path);
        _units[path] = new(existing?.Path ?? path, source);
        markChanged(path);
    }

    public void Remove(string virtualPath)
    {
        string path = SourcePaths.Normalize(virtualPath);
        if (!_units.Remove(path)) return;
        // 宿主挂钩按实际发布的路径清理，包括只改变文件名大小写的重命名。
        if (_published.TryGetValue(path, out var original)) _removed.Add(original);
        markChanged(path);
    }

    public void Rename(string oldPath, string newPath)
    {
        string from = SourcePaths.Normalize(oldPath);
        string to = SourcePaths.Normalize(newPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(to, nameof(newPath));
        if (!_units.TryGetValue(from, out var unit))
            throw new FileNotFoundException($"未登记的源码 '{from}'。", from);
        if (from == to) return;
        if (!from.Equals(to, StringComparison.OrdinalIgnoreCase) && _units.ContainsKey(to))
            throw new InvalidOperationException($"目标路径 '{to}' 已存在。");

        Remove(from);
        Set(to, unit.Source);
    }

    public void MarkPublished(string path) => _published.Add(path);

    public void MarkRemoved(string path)
    {
        _published.Remove(path);
        _removed.Remove(path);
    }

    public List<ParsedSource> Parse(HostTypeCatalog catalog, bool catalogChanged, CancellationToken ct)
    {
        var files = new List<ParsedSource>(_units.Count);
        foreach (var (path, unit) in _units)
        {
            ct.ThrowIfCancellationRequested();
            if (unit.Parsed is null || catalogChanged)
                unit.Parsed = ParsedSource.Parse(path, unit.Source, catalog);
            files.Add(unit.Parsed);
        }
        return files;
    }
}
