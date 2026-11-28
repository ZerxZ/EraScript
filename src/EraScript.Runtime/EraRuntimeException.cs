using EraScript.Diagnostics;

namespace EraScript.Runtime;

/// <summary>
/// EraScript 编译期存在诊断错误时抛出的异常。
/// </summary>
public sealed class EraCompilationException : Exception
{
    public IReadOnlyList<EraDiagnostic> Diagnostics { get; }

    public EraCompilationException(IReadOnlyList<EraDiagnostic> diagnostics)
        : base(FormatDiagnostics(diagnostics))
    {
        Diagnostics = diagnostics;
    }

    private static string FormatDiagnostics(IReadOnlyList<EraDiagnostic> diagnostics)
    {
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString());
        return "EraScript 编译失败:\n" + string.Join("\n", errors);
    }
}

/// <summary>
/// EraScript 运行期异常，已通过 SourceMap 自动将生成 Lua 的行号还原为原始 `.ers` 文件行号。
/// </summary>
public sealed class EraRuntimeException : Exception
{
    public string RawLuaMessage { get; }
    public string SourceFile { get; }

    public EraRuntimeException(string sourceFile, string mappedMessage, string rawLuaMessage, Exception? innerException = null)
        : base(mappedMessage, innerException)
    {
        SourceFile = sourceFile;
        RawLuaMessage = rawLuaMessage;
    }
}
