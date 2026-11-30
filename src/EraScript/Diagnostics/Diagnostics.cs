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

/// <summary>
/// 诊断与非阻塞提示开关配置：允许开发者按需关闭所有 Info 提示、Lua 兼容风格提示（<c>ERA401</c>）、
/// 对象属性拼写提示（<c>ERA214</c>）、本地化风格/标签告警（<c>ERA301</c>–<c>ERA303</c>）或按诊断码精确屏蔽。
/// <para>注意：<see cref="DiagnosticSeverity.Error"/> 级别的语法/语义/安全错误始终保留，不可被静默屏蔽。</para>
/// </summary>
public sealed class EraDiagnosticOptions
{
    public static EraDiagnosticOptions Default { get; } = new();

    /// <summary>是否输出非阻塞 <see cref="DiagnosticSeverity.Info"/> 提示（默认 true）。</summary>
    public bool EnableInfoHints { get; set; } = true;

    /// <summary>是否输出原生 Lua 兼容写法提示（<c>ERA401</c>，默认 true）。</summary>
    public bool EnableLuaCompatHints { get; set; } = true;

    /// <summary>是否输出对象字面量未知属性拼写提示（<c>ERA214</c>，默认 true）。</summary>
    public bool EnableUnknownFieldWarnings { get; set; } = true;

    /// <summary>是否输出本地化台词风格与占位符/标签告警（<c>ERA301</c>/<c>ERA302</c>/<c>ERA303</c>，默认 true）。</summary>
    public bool EnableLocalizationWarnings { get; set; } = true;

    /// <summary>需要精确屏蔽的非阻塞诊断码集合（大小写不敏感，例如 <c>"ERA401"</c>、<c>"ERA214"</c>、<c>"ERA301"</c>）。</summary>
    public HashSet<string> SuppressedCodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一键创建静默提示配置：关闭所有 Info 与风格/拼写/本地化提示，仅保留真正阻断编译的 Error。</summary>
    public static EraDiagnosticOptions Quiet() => new()
    {
        EnableInfoHints = false,
        EnableLuaCompatHints = false,
        EnableUnknownFieldWarnings = false,
        EnableLocalizationWarnings = false,
    };

    /// <summary>仅关闭 Lua 兼容风格提示（<c>ERA401</c>），保留其他所有校验与告警。</summary>
    public static EraDiagnosticOptions WithoutLuaCompatHints() => new()
    {
        EnableLuaCompatHints = false,
    };

    public bool ShouldReport(string code, DiagnosticSeverity severity)
    {
        if (severity == DiagnosticSeverity.Error) return true;
        if (SuppressedCodes.Count > 0 && SuppressedCodes.Contains(code)) return false;
        if (severity == DiagnosticSeverity.Info && !EnableInfoHints) return false;
        if (code.Equals("ERA401", StringComparison.OrdinalIgnoreCase) && !EnableLuaCompatHints) return false;
        if (code.Equals("ERA214", StringComparison.OrdinalIgnoreCase) && !EnableUnknownFieldWarnings) return false;
        if ((code.Equals("ERA301", StringComparison.OrdinalIgnoreCase) ||
             code.Equals("ERA302", StringComparison.OrdinalIgnoreCase) ||
             code.Equals("ERA303", StringComparison.OrdinalIgnoreCase)) && !EnableLocalizationWarnings)
        {
            return false;
        }

        return true;
    }

    public List<EraDiagnostic> Filter(IEnumerable<EraDiagnostic> diagnostics)
    {
        var list = new List<EraDiagnostic>();
        foreach (var d in diagnostics)
        {
            if (ShouldReport(d.Code, d.Severity))
            {
                list.Add(d);
            }
        }

        return list;
    }

    internal string ComputeCacheKey()
    {
        string suppressed = SuppressedCodes.Count == 0
            ? ""
            : string.Join(",", SuppressedCodes.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
        return $"{EnableInfoHints}:{EnableLuaCompatHints}:{EnableUnknownFieldWarnings}:{EnableLocalizationWarnings}:{suppressed}";
    }
}
