namespace EraScript.Workspace.Dependencies;

/// <summary>文件变化时的传播关系。partial 可以双向关联，extends 只从基类传播到子类。两者都不约束编译顺序。</summary>
internal sealed class InvalidationGraph
{
    private readonly Dictionary<string, HashSet<string>> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _consumers = new(StringComparer.OrdinalIgnoreCase);

    public void AddDependent(string source, string dependent)
    {
        Add(_inputs, dependent, source);
        Add(_consumers, source, dependent);
    }

    /// <summary>重新分析文件前移除旧的入边，避免改写 import 后继续订阅旧目标。</summary>
    public void RemoveInputs(string dependent)
    {
        if (!_inputs.Remove(dependent, out var sources)) return;
        foreach (string source in sources)
        {
            var consumers = _consumers[source];
            consumers.Remove(dependent);
            if (consumers.Count == 0) _consumers.Remove(source);
        }
    }

    private static void Add(Dictionary<string, HashSet<string>> edges, string from, string to)
    {
        if (!edges.TryGetValue(from, out var paths))
        {
            paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            edges.Add(from, paths);
        }

        paths.Add(to);
    }

    public IEnumerable<string> InputsFor(string path)
    {
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        Expand(inputs, _inputs);
        return inputs;
    }

    public void IncludeAffectedFiles(HashSet<string> changed, InvalidationGraph? previous)
    {
        // 删除引用时，旧图中相连的文件也要失效。两张图的边可能交替出现在同一条传播链上。
        Expand(changed, _consumers, previous?._consumers);
    }

    private static void Expand(HashSet<string> reached, Dictionary<string, HashSet<string>> current,
        Dictionary<string, HashSet<string>>? previous = null)
    {
        var pending = new Queue<string>(reached);
        while (pending.TryDequeue(out var path))
        {
            Visit(current.GetValueOrDefault(path));
            Visit(previous?.GetValueOrDefault(path));
        }

        void Visit(HashSet<string>? neighbors)
        {
            if (neighbors is null) return;
            foreach (var neighbor in neighbors)
                if (reached.Add(neighbor)) pending.Enqueue(neighbor);
        }
    }
}
