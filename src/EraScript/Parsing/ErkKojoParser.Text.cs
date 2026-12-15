using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static bool TryStripTextHeader(EraKojoCatalog rules, string line, out string key) =>
        rules.TryStripDirective(line, EraKojoDirectiveKind.TextBlock, out key,
            allowEmptyTail: true, extraDelimiter: '(');

    private static KojoTextDecl? ParseTextBlock(ParserState state, string key, HashSet<string> keys)
    {
        var header = state.Current;
        var span = state.LineSpan(header);
        state.Index++;
        var lines = new List<string>();
        while (true)
        {
            SkipBlankAndComments(state);
            if (state.Eof || state.Current.Indent <= header.Indent) break;
            var line = state.Current;
            state.Index++;
            // 正文按字面读取，冒号、占位符和引号都属于文本。> 可转义指令、注释或保留空行。
            if (line.Trimmed.StartsWith('@'))
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    "@TEXT 正文不接受指令。需要显示 @ 开头的文字时，请在行首加 > 。", state.LineSpan(line)));
                continue;
            }
            lines.Add(line.Trimmed.StartsWith('>') ? TrimLeadingSingleSpace(line.Trimmed[1..]) : line.Trimmed);
        }

        string text = string.Join('\n', lines);
        string? error = header.Indent != 0 ? "@TEXT 只能在文件顶层声明。"
            : !key.Split('.').All(IsSimpleIdent) ? "@TEXT 需要标识符或点分键，例如 @TEXT letter.note。"
            : string.IsNullOrWhiteSpace(text) ? $"@TEXT {key} 需要缩进的非空正文。"
            : !keys.Add(key) ? $"同一文件重复声明 @TEXT {key}。"
            : null;
        if (error is null) return new KojoTextDecl(key, text, span);
        state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, error, span));
        return null;
    }
}
