using EraScript.Diagnostics;

namespace EraScript.Kojo;

/// <summary>只记录确定发生的调用或跳转。每个文件的段落、每段的本地标签各用一张图。</summary>
internal sealed class KojoFlowGraph
{
    private readonly Dictionary<string, List<(string Target, SourceSpan Span)>> _edges = new(StringComparer.Ordinal);

    internal void Connect(string source, string target, SourceSpan span)
    {
        if (!_edges.TryGetValue(source, out var edges)) _edges.Add(source, edges = []);
        edges.Add((target, span));
    }

    internal IEnumerable<(string Source, string Route, SourceSpan Span)> Cycles()
    {
        // 用显式栈遍历长章节链，回边指向当前路径中的节点才构成循环。
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = new List<string>();
        var pending = new Stack<(string Name, int Next)>();
        foreach (string start in _edges.Keys)
        {
            if (!visited.Add(start)) continue;
            Enter(start);
            while (pending.TryPop(out var frame))
            {
                if (frame.Next == _edges[frame.Name].Count)
                {
                    active.Remove(frame.Name);
                    path.RemoveAt(path.Count - 1);
                    continue;
                }

                pending.Push((frame.Name, frame.Next + 1));
                var (target, span) = _edges[frame.Name][frame.Next];
                if (!_edges.ContainsKey(target)) continue;
                if (visited.Add(target)) Enter(target);
                else if (active.TryGetValue(target, out int index))
                {
                    string route = string.Join(" → ", path.Skip(index).Append(target));
                    yield return (frame.Name, route, span);
                }
            }
        }

        void Enter(string name)
        {
            active.Add(name, path.Count);
            path.Add(name);
            pending.Push((name, 0));
        }
    }
}
