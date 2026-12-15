using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static EraExpr BuildErkTextExpr(string text, SourceSpan span, ParserState state, bool metadata = false, bool literalArgument = false)
    {
        if (literalArgument && state.ParameterNames is not { Count: > 0 }) return new StringLiteralExpr(text, span);
        if (!text.Contains('{') || (state.ParameterNames is null &&
            !text.Contains("${", StringComparison.Ordinal) && !text.Contains("{#", StringComparison.Ordinal)))
            return new StringLiteralExpr(text, span);

        var parts = new List<TemplatePart>();
        string raw = state.Lines[span.Line - 1].Raw;
        int offset = metadata ? raw.LastIndexOf(text, StringComparison.Ordinal) : raw.IndexOf(text, StringComparison.Ordinal);
        foreach (var token in KojoTextTemplate.Scan(text, state.ParameterNames is null ? null : state.ParameterNames.Contains))
        {
            // 无括号命令仅替换显式形参，不把原本的字面正文当成脚本。
            if (literalArgument && token.Kind != KojoTextTemplate.Kind.Parameter)
            {
                parts.Add(new(false, token.Text, null));
                continue;
            }
            switch (token.Kind)
            {
                case KojoTextTemplate.Kind.Parameter:
                    string name = token.Text[1..^1];
                    parts.Add(new(true, name, new IdentExpr(name, span)) { IsKojoParameter = true });
                    break;
                case KojoTextTemplate.Kind.Expression:
                    string code = token.Text[2..^1].Trim();
                    var (expr, diagnostics) = EraParser.ParseExpressionSnippet(code, state.FilePath, span.Line);
                    state.Diagnostics.AddRange(diagnostics);
                    parts.Add(new(true, code, expr ?? new StringLiteralExpr($"${{{code}}}", span)));
                    break;
                case KojoTextTemplate.Kind.Reference:
                    string key = token.Text[2..^1];
                    var keySpan = offset < 0 ? span : new SourceSpan(state.FilePath, span.Line,
                        offset + token.Start + 3, Math.Max(1, key.Length));
                    if (!IsTextKey(key))
                    {
                        state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "文案引用需要有效的键，例如 {#letter.note}。", keySpan));
                        parts.Add(new(false, token.Text, null));
                        break;
                    }
                    var reference = new KojoTextReference(key, keySpan);
                    state.TextReferences.Add(reference);
                    parts.Add(new(false, token.Text, null) { TextReference = reference });
                    break;
                case KojoTextTemplate.Kind.Unclosed:
                    string kind = token.Text[0] == '$' ? "'${...}' 插值" : "'{#...}' 文案引用";
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        $"口上台词中的 {kind}缺少闭合 '}}'。", span));
                    goto default;
                default:
                    parts.Add(new(false, token.Text, null));
                    break;
            }
        }
        if (parts is [{ IsExpression: false, TextReference: null } literal])
            return new StringLiteralExpr(literal.RawText, span);
        return new TemplateStringExpr(parts, span);
    }
}
