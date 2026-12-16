using EraScript.Kojo;

namespace EraScript.Runtime;

// 只约束调度需要的元数据。具体后端保留各自的函数句柄和参数类型。
internal interface IRuntimeHook
{
    string AttributeName { get; }
    int Priority { get; }
    bool Once { get; }
    bool HasFired { get; }
    void MarkFired();
    IReadOnlyList<string> Tags { get; }
    string? SourceFile { get; }
}

internal sealed class HookDispatcher<TEntry> where TEntry : class, IRuntimeHook
{
    private readonly Dictionary<string, List<TEntry>> _hooks = new(StringComparer.Ordinal);
    internal EraEventFilter EventFilter { get; } = new();

    internal void Register(TEntry entry)
    {
        if (!_hooks.TryGetValue(entry.AttributeName, out var group))
            _hooks.Add(entry.AttributeName, group = []);

        // 插在最后一个同优先级条目之后，跨文件也保留注册顺序。
        int index = group.Count;
        while (index > 0 && group[index - 1].Priority < entry.Priority) index--;
        group.Insert(index, entry);
    }

    internal IReadOnlyList<TEntry> GetHooks(string attributeName) =>
        _hooks.TryGetValue(attributeName, out var group) ? group : [];

    private bool Eligible(TEntry entry) =>
        !(entry.Once && entry.HasFired) && EventFilter.Allows(entry.Tags);

    internal IReadOnlyList<TEntry> GetEligibleHooks(string attributeName) =>
        GetHooks(attributeName).Where(Eligible).ToArray();

    internal async ValueTask<int> DispatchAsync(string attributeName, Func<TEntry, bool>? predicate,
        Func<TEntry, CancellationToken, ValueTask<bool>> invoke, bool stopOnHandled, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_hooks.TryGetValue(attributeName, out var group) || group.Count == 0) return 0;

        int invoked = 0;
        // 固定本轮候选名单。每次调用前重新检查偏好和 ONCE，以支持回调中的修改和重入。
        foreach (var entry in group.ToArray())
        {
            if (!Eligible(entry) || (predicate != null && !predicate(entry))) continue;
            ct.ThrowIfCancellationRequested();
            entry.MarkFired();
            invoked++;
            bool handled = await invoke(entry, ct);
            if (handled && stopOnHandled) break;
        }
        return invoked;
    }

    internal int UnregisterBySourceFile(string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(sourceFile)) return 0;
        int removed = 0;
        foreach (var group in _hooks.Values)
            removed += group.RemoveAll(e => string.Equals(e.SourceFile, sourceFile, StringComparison.OrdinalIgnoreCase));
        return removed;
    }

    internal void Clear() => _hooks.Clear();
}
