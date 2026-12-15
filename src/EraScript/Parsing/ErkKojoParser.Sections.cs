using EraScript.Ast;
using EraScript.Kojo;
using EraScript.Attributes;
using EraScript.Diagnostics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    internal readonly record struct SectionHeader(string Name, string? Parameters, string Attributes, bool IsFragment, bool IsPreset);

    // 先读完整的参数列表，默认字符串中的 @、逗号和冒号不能被当成段头分隔符。
    internal static string? ReadSectionHeader(EraKojoCatalog rules, string line, out SectionHeader header)
    {
        header = default;
        if (!TryStripKojoHeader(rules, line, out var source) || source.Length == 0)
            return $"'{line.TrimEnd(':')}' 后缺少名称。";
        int pos = 0;
        while (pos < source.Length && IsIdentChar(source[pos])) pos++;
        if (pos == 0) return $"非法的口上段落名: '{source}'。";

        string rest = source[pos..].Trim();
        string? parameters = null;
        if (rest.StartsWith('('))
        {
            int close = FindMatchingDelimiter(rest, 0, '(', ')');
            if (close < 0) return "口上段落参数列表缺少闭合 ')'。";
            parameters = rest[..(close + 1)];
            rest = rest[(close + 1)..].Trim();
        }
        if (rest.StartsWith(':')) rest = rest[1..].Trim();
        bool fragment = rules.TryStripDirective(line, EraKojoDirectiveKind.Fragment, out _);
        bool preset = rules.TryStripDirective(line, EraKojoDirectiveKind.Preset, out _);
        header = new(source[..pos], parameters, rest, fragment || preset, preset);
        return null;
    }

    internal static List<EraParam> ParseParameters(string? source, SourceSpan span, List<EraDiagnostic> diagnostics,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        if (source is null) return [];
        var (file, errors) = EraParser.ParseEraCode($"function __p{source} {{}}", span.FilePath,
            EraFileKind.Script, span.Line, customConfigKinds);
        diagnostics.AddRange(errors);
        return file?.Declarations.FirstOrDefault() is FunctionDecl fn ? [.. fn.Parameters] : [];
    }

    private static void ValidatePreset(ParserState state, IReadOnlyList<EraParam> parameters,
        IReadOnlyList<EraStmt> actions, SourceSpan span)
    {
        if (actions.Count == 0)
            state.Diagnostics.Add(new EraDiagnostic("ERA242", DiagnosticSeverity.Error, "@PRESET 至少需要一条演出指令。", span));
        foreach (var parameter in parameters)
            if (parameter.IsParams || parameter.DefaultValue is { } value && !IsScalarLiteral(value))
                state.Diagnostics.Add(new EraDiagnostic("ERA242", DiagnosticSeverity.Error,
                    $"预设参数 {parameter.Name} 不能是可变参数，默认值只允许标量字面量。", span));
    }

    // 用原始行计算 UTF-16 列，避免制表符缩进或导入关键字归一化移动编辑范围。
    private static SourceSpan NameSpan(ParserState state, SourceLine line, string tail, string name) =>
        new(state.FilePath, line.LineNumber, line.Raw.LastIndexOf(tail, StringComparison.Ordinal) + 1, name.Length);

    private static void RecordFragmentImport(ParserState state, SourceLine line, ImportDecl import)
    {
        int start = line.Raw.IndexOf('{') + 1;
        int end = line.Raw.IndexOf('}', start);
        if (start == 0 || end < start) return;
        foreach (var name in import.Names)
        {
            int at = line.Raw.IndexOf(name, start, end - start, StringComparison.Ordinal);
            if (at < 0) break;
            state.SectionSites.Add(new(name, new(state.FilePath, line.LineNumber, at + 1, name.Length),
                ModulePath: import.ModulePath));
            start = at + name.Length;
        }
    }

    private static void CheckFragmentNames(ParserState state, IReadOnlyList<EraDecl> declarations)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var import in declarations.OfType<ImportDecl>())
        {
            if (!import.IsFragmentImport) continue;
            foreach (string name in import.Names)
                if (!names.Add(name) || state.Sections.ContainsKey(name) || state.StateNames.Contains(name))
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        $"导入片段 {name} 与已有段落或片段重名。", import.Span));
        }
    }

    private static void BindSectionCalls(ParserState state)
    {
        foreach (var (target, arguments, span) in state.Calls)
        {
            if (!state.Sections.TryGetValue(target, out var parameters)) continue;
            if (BindArguments(parameters, arguments, span, out var bound) is { } error)
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"段落 {target} {error}", span));
                continue;
            }
            arguments.Clear();
            arguments.AddRange(bound);
        }
    }

    // 编译与静态路线共用同一签名。省略的中间参数用 nil 占位，由被调段落计算默认表达式。
    internal static string? BindArguments(IReadOnlyList<EraParam> parameters, IReadOnlyList<EraCallArg> args,
        SourceSpan span, out List<EraCallArg> bound)
    {
        bound = [];
        bool named = false;
        int position = 0;
        var slots = new EraCallArg?[parameters.Count];
        foreach (var arg in args)
        {
            int index = position;
            if (arg.Name is { } name)
            {
                named = true;
                index = 0;
                while (index < parameters.Count && parameters[index].Name != name) index++;
                if (index == parameters.Count) return $"没有参数 {name}。";
            }
            else if (named) return "命名参数后不能跟位置参数。";
            else position++;

            if (parameters.Count > 0 && parameters[^1].IsParams && index >= parameters.Count - 1)
            {
                if (named) return "可变参数需要按位置传入。";
                bound.AddRange(args);
                return null;
            }
            if (index >= parameters.Count) return "实参数量超过声明。";
            if (slots[index] is not null) return $"参数 {parameters[index].Name} 重复传入。";
            slots[index] = arg with { Name = null };
        }

        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i] is { } supplied) bound.Add(supplied);
            else if (parameters[i].DefaultValue is not null)
                bound.Add(new EraCallArg(null, new NullLiteralExpr(span), span) { UseDefault = true });
            else if (!parameters[i].IsParams) return $"缺少参数 {parameters[i].Name}。";
        }
        while (bound.Count > 0 && bound[^1].UseDefault) bound.RemoveAt(bound.Count - 1);
        return null;
    }
}
