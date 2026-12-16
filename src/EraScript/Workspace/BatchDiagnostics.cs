using EraScript.Diagnostics;

namespace EraScript.Workspace;

/// <summary>按诊断的实际源码位置归档，跨文件错误可能来自另一个编译单元。</summary>
internal sealed class BatchDiagnostics
{
    private readonly Dictionary<string, List<EraDiagnostic>> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty => _byPath.Count == 0;

    public IReadOnlyList<EraDiagnostic> For(string path) =>
        _byPath.TryGetValue(path, out var diagnostics) ? diagnostics : [];

    public void Report(EraDiagnostic diagnostic)
    {
        string path = diagnostic.Span.FilePath;
        if (!_byPath.TryGetValue(path, out var diagnostics))
        {
            diagnostics = [];
            _byPath.Add(path, diagnostics);
        }

        diagnostics.Add(diagnostic);
    }

    public IEnumerable<string> ErrorPaths => _byPath
        .Where(pair => pair.Value.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        .Select(pair => pair.Key);
}
