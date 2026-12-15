using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace;

/// <summary>保存一批源码的准备结果。分部合并仅替换本批次的语法树。</summary>
internal sealed record SourceBatch(
    IReadOnlyList<ParsedSource> Ordered,
    ModuleReferences References,
    InvalidationGraph Changes,
    BatchDiagnostics Diagnostics)
{
    public static SourceBatch Prepare(IEnumerable<ParsedSource> sources, IEnumerable<string> knownFiles,
        bool autoIncludeConfigDefaults)
    {
        var files = sources.ToArray();
        var changes = new InvalidationGraph();
        var diagnostics = new BatchDiagnostics();
        MergePartials(files, changes, diagnostics);
        CheckStoryStates(files, diagnostics);

        var references = ModuleReferences.Resolve(files, knownFiles, autoIncludeConfigDefaults);
        foreach (var edge in references.Dependencies)
            changes.AddDependent(edge.Dependency, edge.Consumer);

        var ordered = CompilationOrder.Sort(files, references.Dependencies, diagnostics.Report);
        return new SourceBatch(ordered, references, changes, diagnostics);
    }

    private static void CheckStoryStates(IEnumerable<ParsedSource> files, BatchDiagnostics diagnostics)
    {
        var seen = new Dictionary<string, KojoStateDecl>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!file.IsValid || file.Kind != EraFileKind.Kojo) continue;
            foreach (var state in file.Ast.Declarations.OfType<KojoStateDecl>())
            {
                if (seen.TryAdd(state.Name, state)) continue;
                var first = seen[state.Name];
                if (!Equals(first.DefaultValue, state.DefaultValue))
                    diagnostics.Report(new("ERA243", DiagnosticSeverity.Error,
                        $"@STATE {state.Name} 与 {first.Span.FilePath} 第 {first.Span.Line} 行的初值或类型不一致。", state.Span));
            }
        }
    }

    private static void MergePartials(ParsedSource[] nodes, InvalidationGraph changes, BatchDiagnostics diagnostics)
    {
        var indices = new List<int>();
        var files = new List<EraScriptFile>();
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (!node.IsValid || node.Kind != EraFileKind.Script) continue;
            files.Add(node.Ast);
            indices.Add(i);
        }

        if (files.Count == 0) return;
        var merged = EraPartialMerger.MergeFiles(files, changes.AddDependent);
        for (int i = 0; i < indices.Count; i++)
            nodes[indices[i]] = nodes[indices[i]] with { Ast = merged.Files[i] };
        foreach (var diagnostic in merged.Diagnostics) diagnostics.Report(diagnostic);
    }
}
