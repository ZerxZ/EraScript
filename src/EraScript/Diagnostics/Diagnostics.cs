namespace EraScript.Diagnostics;

/// <summary>
/// 源码精确位置范围（1-based 行列号）。
/// </summary>
public readonly record struct SourceSpan(
    string FilePath,
    int Line,
    int Column,
    int Length)
{
    public static readonly SourceSpan Empty = new("<unknown>", 1, 1, 0);

    public SourceSpan Merge(SourceSpan end) =>
        new(FilePath, Line, Column, Math.Max(Length, end.Column - Column + end.Length));

    public override string ToString() => $"{FilePath}({Line},{Column})";
}

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// 编译器或校验器产出的结构化诊断信息。
/// </summary>
public sealed record EraDiagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Message,
    SourceSpan Span)
{
    public override string ToString() => $"{Span}: {Severity} {Code}: {Message}";
}
