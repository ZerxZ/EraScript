using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static EraExpr BuildErkTextExpr(string text, SourceSpan span, ParserState state, bool metadata = false)
    {
        if (!text.Contains("${", StringComparison.Ordinal) && !text.Contains("{#", StringComparison.Ordinal))
            return new StringLiteralExpr(text, span);

        var parts = new List<TemplatePart>();
        string raw = state.Lines[span.Line - 1].Raw;
        int offset = metadata ? raw.LastIndexOf(text, StringComparison.Ordinal) : raw.IndexOf(text, StringComparison.Ordinal);
        foreach (var token in KojoTextTemplate.Scan(text))
        {
            switch (token.Kind)
            {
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
        return new TemplateStringExpr(parts, span);
    }
}
