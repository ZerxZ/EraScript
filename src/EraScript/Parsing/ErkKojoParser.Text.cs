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

    internal static bool IsTextKey(string key) => key.Split('.').All(IsSimpleIdent);

    private static void ParseTextBlock(ParserState state, string tail, HashSet<string> keys, List<EraDecl> declarations)
    {
        var header = state.Current;
        state.Index++;
        if (header.Indent != 0)
            Error(header, "@TEXT 只能在文件顶层声明。");

        if (tail.Length == 0)
        {
            // 空标题引入同级键值列表。每行单独定位，翻译和编辑器都能直接跳到对应的键。
            int? indent = null;
            int before = declarations.Count;
            while (HasBodyLine())
            {
                var line = state.Current;
                state.Index++;
                indent ??= line.Indent;
                if (line.Indent != indent || !TryReadEntry(line.Trimmed, line))
                    Error(line, "@TEXT 分组的每一行需要相同缩进，并写成 键: 正文。");
            }
            if (declarations.Count == before)
                Error(header, "@TEXT 后需要缩进的键值列表，或指定一个文案键。");
            return;
        }

        if (TryReadEntry(tail, header))
        {
            while (HasBodyLine())
            {
                Error(state.Current, "单行 @TEXT 后不能再缩进。多行正文请省略键后的冒号。");
                state.Index++;
            }
            return;
        }

        var lines = new List<string>();
        while (HasBodyLine())
        {
            var line = state.Current;
            state.Index++;
            if (line.Trimmed.StartsWith('@'))
            {
                Error(line, "@TEXT 正文不接受指令。需要显示 @ 开头的文字时，请在行首加 > 。");
                continue;
            }
            lines.Add(line.Trimmed.StartsWith('>') ? TrimLeadingSingleSpace(line.Trimmed[1..]) : line.Trimmed);
        }
        Declare(tail, string.Join('\n', lines), header);

        bool HasBodyLine()
        {
            SkipBlankAndComments(state);
            return !state.Eof && state.Current.Indent > header.Indent;
        }

        bool TryReadEntry(string entry, SourceLine line)
        {
            int colon = entry.IndexOfAny([':', '：']);
            if (colon < 0) return false;
            Declare(entry[..colon].TrimEnd(), entry[(colon + 1)..].TrimStart(), line);
            return true;
        }

        void Declare(string key, string text, SourceLine line)
        {
            if (!IsTextKey(key)) Error(line, "@TEXT 需要标识符或点分键，例如 letter.note。");
            else if (string.IsNullOrWhiteSpace(text)) Error(line, $"@TEXT {key} 需要非空正文。");
            else if (!keys.Add(key)) Error(line, $"同一文件重复声明 @TEXT {key}。");
            else declarations.Add(new KojoTextDecl(key, text, state.LineSpan(line)));
        }

        void Error(SourceLine line, string message) =>
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, message, state.LineSpan(line)));
    }
}
