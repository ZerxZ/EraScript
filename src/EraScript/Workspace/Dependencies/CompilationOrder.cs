using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Workspace.Dependencies;

/// <summary>依赖先于使用方。多个文件同时可编译时，优先选择原始输入位置靠前的文件。</summary>
internal static class CompilationOrder
{
    private enum VisitState { Unseen, Visiting, Complete }
    private readonly record struct Prerequisite(int Index, SourceSpan Span);

    public static int Layer(EraFileKind kind) => kind switch
    {
        EraFileKind.Config => 0,
        EraFileKind.Script => 1,
        EraFileKind.Kojo => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static IReadOnlyList<ParsedSource> Sort(IReadOnlyList<ParsedSource> files,
        IReadOnlyList<SourceDependency> dependencies, Action<EraDiagnostic> report)
    {
        if (dependencies.Count == 0) return files;

        var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var prerequisites = new List<Prerequisite>[files.Count];
        for (int index = 0; index < files.Count; index++)
        {
            indices.Add(files[index].Path, index);
            prerequisites[index] = [];
        }

        foreach (var edge in dependencies)
            prerequisites[indices[edge.Consumer]].Add(new(indices[edge.Dependency], edge.Span));

        var backEdges = FindCycles(files, prerequisites, report);
        return TopologicalSort(files, prerequisites, backEdges);
    }

    // 仅在排序时忽略闭环的边，热重载仍保留完整的传播关系。
    private static HashSet<(int Consumer, int Dependency)> FindCycles(IReadOnlyList<ParsedSource> files,
        List<Prerequisite>[] prerequisites, Action<EraDiagnostic> report)
    {
        var backEdges = new HashSet<(int, int)>();
        var state = new VisitState[files.Count];
        var chain = new List<int>();

        for (int index = 0; index < files.Count; index++)
            if (state[index] == VisitState.Unseen) Visit(index);

        return backEdges;

        void Visit(int consumer)
        {
            state[consumer] = VisitState.Visiting;
            chain.Add(consumer);

            foreach (var (dependency, span) in prerequisites[consumer])
            {
                if (state[dependency] == VisitState.Unseen)
                {
                    Visit(dependency);
                    continue;
                }

                if (state[dependency] != VisitState.Visiting) continue;
                backEdges.Add((consumer, dependency));
                var cycle = chain.Skip(chain.IndexOf(dependency)).Append(dependency).Select(index => files[index].Path);
                report(new EraDiagnostic("ERA220", DiagnosticSeverity.Error,
                    $"检测到循环模块依赖：{string.Join(" -> ", cycle)}。", span));
            }

            chain.RemoveAt(chain.Count - 1);
            state[consumer] = VisitState.Complete;
        }
    }

    private static IReadOnlyList<ParsedSource> TopologicalSort(IReadOnlyList<ParsedSource> files,
        List<Prerequisite>[] prerequisites, HashSet<(int Consumer, int Dependency)> backEdges)
    {
        var remaining = new int[files.Count];
        var consumers = new List<int>[files.Count];
        var ready = new PriorityQueue<int, int>();
        for (int index = 0; index < files.Count; index++) consumers[index] = [];

        for (int consumer = 0; consumer < files.Count; consumer++)
        {
            foreach (int dependency in prerequisites[consumer].Select(edge => edge.Index).Distinct())
            {
                if (backEdges.Contains((consumer, dependency))) continue;
                consumers[dependency].Add(consumer);
                remaining[consumer]++;
            }

            if (remaining[consumer] == 0) ready.Enqueue(consumer, consumer);
        }

        var ordered = new List<ParsedSource>(files.Count);
        while (ready.TryDequeue(out int next, out _))
        {
            ordered.Add(files[next]);
            foreach (int consumer in consumers[next])
            {
                remaining[consumer]--;
                if (remaining[consumer] == 0) ready.Enqueue(consumer, consumer);
            }
        }

        return ordered;
    }
}
