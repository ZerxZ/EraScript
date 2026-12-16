using System.Text;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Lexing;
using EraScript.Semantics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    internal static int MeasureIndent(string raw)
    {
        int indent = 0;
        foreach (char c in raw)
        {
            if (c == ' ') indent++;
            else if (c == '\t') indent += 4;
            else break;
        }
        return indent;
    }

    internal static List<SourceLine> SplitLines(string source)
    {
        // 仅 CR、LF 和 CRLF 是剧本换行。保留末尾空行和用于源码定位的原始缩进。
        var lines = new List<SourceLine>(source.AsSpan().Count('\n') + 1);
        int start = 0;
        while (true)
        {
            int offset = source.AsSpan(start).IndexOfAny('\r', '\n');
            int end = offset < 0 ? source.Length : start + offset;
            string raw = source[start..end];
            lines.Add(new SourceLine(lines.Count + 1, MeasureIndent(raw), raw, raw.Trim()));
            if (end == source.Length) return lines;
            start = end + 1;
            if (source[end] == '\r' && start < source.Length && source[start] == '\n') start++;
        }
    }

    private static void SkipBlankAndComments(ParserState state)
    {
        while (!state.Eof)
        {
            string t = state.Current.Trimmed;
            if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal))
            {
                state.Index++;
            }
            else if (t.StartsWith("/*", StringComparison.Ordinal))
            {
                // 跳过单行或多行 /* ... */ 块注释
                while (!state.Eof)
                {
                    bool closes = state.Current.Trimmed.Contains("*/", StringComparison.Ordinal);
                    state.Index++;
                    if (closes) break;
                }
            }
            else
            {
                break;
            }
        }
    }

    private static void SkipBalancedBlockOrLine(ParserState state)
    {
        int baseIndent = state.Current.Indent;
        int braceDepth = 0;
        bool sawBrace = false;
        string firstLine = state.Current.Raw;
        state.Index++;
        foreach (char c in firstLine)
        {
            if (c == '{') { braceDepth++; sawBrace = true; }
            else if (c == '}') { braceDepth--; }
        }

        if (sawBrace)
        {
            while (!state.Eof && braceDepth > 0)
            {
                string raw = state.Current.Raw;
                state.Index++;
                foreach (char c in raw)
                {
                    if (c == '{') braceDepth++;
                    else if (c == '}') braceDepth--;
                }
            }

            return;
        }

        // Xmake 风格配置块：一并跳过紧随其后的缩进 set_* / add_* / remove_* / extends / *_end() 行
        while (!state.Eof)
        {
            string t = state.Current.Trimmed;
            if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal))
            {
                state.Index++;
                continue;
            }

            if (state.Current.Indent > baseIndent &&
                (t.StartsWith("set_", StringComparison.Ordinal) ||
                 t.StartsWith("add_", StringComparison.Ordinal) ||
                 t.StartsWith("remove_", StringComparison.Ordinal) ||
                 t.StartsWith("extends(", StringComparison.Ordinal) ||
                 t.StartsWith("inherit(", StringComparison.Ordinal)))
            {
                state.Index++;
                continue;
            }

            if (t.EndsWith("_end()", StringComparison.Ordinal))
            {
                state.Index++;
            }

            break;
        }
    }

    private static bool TryStripImportLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.TopLevelImport, out rest);

    private static bool TryStripKojoHeader(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.SectionHeader, out rest) ||
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.Fragment, out rest, allowEmptyTail: true) ||
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.Preset, out rest, allowEmptyTail: true);

    private static bool TryStripIf(EraKojoCatalog rules, string trimmed, out string cond) =>
        rules.TryStripDirective(trimmed.TrimEnd(':'), EraKojoDirectiveKind.ConditionIf, out cond, allowEmptyTail: true, extraDelimiter: '(');

    private static bool TryStripElseIf(EraKojoCatalog rules, string trimmed, out string cond) =>
        rules.TryStripDirective(trimmed.TrimEnd(':'), EraKojoDirectiveKind.ConditionElseIf, out cond, allowEmptyTail: true, extraDelimiter: '(');

    private static bool IsElseLine(EraKojoCatalog rules, string trimmed) =>
        rules.IsBareDirective(trimmed, EraKojoDirectiveKind.ConditionElse, allowTrailingColon: true);

    private static bool TryStripChoiceLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.ChoiceItem, out rest);

    private static bool TryStripMatchLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.MatchBlock, out rest);

    internal static bool TryStripCaseLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.CaseBranch, out rest, allowEmptyTail: true, extraDelimiter: '[') ||
        rules.IsBareDirective(trimmed, EraKojoDirectiveKind.CaseBranch, allowTrailingColon: true);

    internal static bool IsRandomLine(EraKojoCatalog rules, string trimmed) =>
        rules.IsBareDirective(trimmed, EraKojoDirectiveKind.RandomBlock, allowTrailingColon: true);

    internal static bool TryStripWhileLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed.TrimEnd(':'), EraKojoDirectiveKind.WhileLoop, out rest, allowEmptyTail: true, extraDelimiter: '(');

    internal static bool IsBreakLine(EraKojoCatalog rules, string trimmed) =>
        rules.IsBareDirective(trimmed, EraKojoDirectiveKind.BreakLoop);

    internal static bool IsContinueLine(EraKojoCatalog rules, string trimmed) =>
        rules.IsBareDirective(trimmed, EraKojoDirectiveKind.ContinueLoop);

    private static bool TryStripCallLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.SectionCall, out rest);

    private static bool TryStripJumpLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.SectionJump, out rest);

    private static bool TryStripDoLine(EraKojoCatalog rules, string trimmed, out string rest) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.DoAction, out rest, allowEmptyTail: true, extraDelimiter: '{');

    private static bool TryStripReturnLine(EraKojoCatalog rules, string trimmed, out string expr) =>
        rules.TryStripDirective(trimmed, EraKojoDirectiveKind.ReturnAction, out expr, allowEmptyTail: true);

    private static string NormalizeImportRest(string rest)
    {
        // 将顶层 IMPORT { a } FROM "./m.ers" 中的 FROM 归一化为标准 from
        int idx = rest.IndexOf(" FROM ", StringComparison.Ordinal);
        if (idx >= 0)
        {
            return rest[..idx] + " from " + rest[(idx + 6)..];
        }

        return rest;
    }

    internal static bool IsAttributeLine(string trimmed, EraKojoCatalog rules, HostTypeCatalog? catalog) =>
        TryConsumeAttributesPrefix(trimmed, rules, catalog, out int endPos) && endPos == trimmed.Length;

    private static bool TryConsumeAttributesPrefix(
        string trimmed,
        EraKojoCatalog rules,
        HostTypeCatalog? catalog,
        out int endPos)
    {
        endPos = 0;
        if (trimmed.Length < 2 || trimmed[0] != '@') return false;

        int pos = 0;
        int count = 0;
        while (pos < trimmed.Length && trimmed[pos] == '@')
        {
            int nameStart = pos + 1;
            if (nameStart >= trimmed.Length || !IsIdentStart(trimmed[nameStart]))
            {
                return false;
            }

            int nameEnd = nameStart + 1;
            while (nameEnd < trimmed.Length && IsIdentChar(trimmed[nameEnd])) nameEnd++;
            string name = trimmed[nameStart..nameEnd];

            if (rules.IsNonHookDirectiveName(name) && !ContentTagSyntax.IsTagDirective(rules, name))
            {
                return false;
            }

            // 非大写 ASCII 开头的标识符（如中/日文别名）仅在显式注册为钩子别名时才识别为特性
            if (!char.IsAsciiLetterUpper(name[0]) &&
                !rules.HooksByDirectiveOrAlias.ContainsKey(name) &&
                !(catalog?.HookAttributeAliases.ContainsKey(name) ?? false))
            {
                return false;
            }

            // @KOJO <name> 是段头声明，不是特性（除非显式写 @KOJO(...)）
            if (name == "KOJO" && (nameEnd >= trimmed.Length || trimmed[nameEnd] != '('))
            {
                return false;
            }

            pos = nameEnd;
            if (pos < trimmed.Length && trimmed[pos] == '(')
            {
                int closeParen = FindMatchingDelimiter(trimmed, pos, '(', ')');
                if (closeParen < 0) return false;
                pos = closeParen + 1;
            }

            count++;
            pos = SkipSpaces(trimmed, pos);
        }

        endPos = pos;
        return count > 0;
    }

    private static bool LooksLikeForbiddenConfigBlock(string trimmed, HostTypeCatalog? catalog)
    {
        int pos = 0;
        while (pos < trimmed.Length && IsIdentChar(trimmed[pos])) pos++;
        if (pos == 0) return false;
        string head = trimmed[..pos];
        var configRules = catalog?.ConfigDesugarCatalog ?? EraBuiltInConfigs.DefaultDesugarCatalog;
        bool isForbiddenHead = ForbiddenStructuralConfigHeads.Contains(head) ||
                               configRules.IsConfigKind(head) ||
                               (catalog is not null &&
                                (catalog.CustomConfigKinds.Contains(head) ||
                                 catalog.CustomConfigKindAliases.ContainsKey(head)));
        if (!isForbiddenHead) return false;

        string rest = trimmed[pos..].Trim();
        if (head is "include" or "includes") return rest.StartsWith('"') || rest.StartsWith('(');
        if (head == "no_auto_defaults") return rest.StartsWith('(');
        if (head == "defaults") return rest.StartsWith('(') || rest.StartsWith('{');
        return rest.StartsWith('(') || rest.Contains('{');
    }

    private static bool LooksLikeCodeDecl(string trimmed, EraKojoCatalog rules, HostTypeCatalog? catalog)
    {
        string check = trimmed;
        if (TryConsumeAttributesPrefix(trimmed, rules, catalog, out int endPos) && endPos < trimmed.Length)
        {
            check = trimmed[endPos..];
        }

        return check.StartsWith("function ", StringComparison.Ordinal) ||
               check.StartsWith("export ", StringComparison.Ordinal) ||
               check.StartsWith("enum ", StringComparison.Ordinal) ||
               check.StartsWith("record ", StringComparison.Ordinal) ||
               check.StartsWith("class ", StringComparison.Ordinal) ||
               check.StartsWith("interface ", StringComparison.Ordinal);
    }

    // 预览和编译共用选项边界。先拆掉元数据，避免把只有引号文案的选项误认作显式 ID。
    internal static (string? Id, string Label, string? Metadata) SplitChoiceHeader(
        string rest, EraKojoCatalog rules)
    {
        string? metadata = null;
        if (rest.EndsWith(']'))
        {
            int open = FindMatchingOpeningBracketFromEnd(rest);
            if (open > 0 && char.IsWhiteSpace(rest[open - 1]))
            {
                string body = rest[(open + 1)..^1].Trim();
                if (rules.LooksLikeChoiceMetaBlock(body))
                {
                    rest = rest[..open].Trim();
                    metadata = body;
                }
            }
        }

        string? id = null;
        if (rest.StartsWith('"'))
        {
            int end = FindClosingQuote(rest, 0);
            if (end > 0 && end + 1 < rest.Length && char.IsWhiteSpace(rest[end + 1]))
            {
                id = UnquoteIfWrapped(rest[..(end + 1)]);
                rest = rest[(end + 1)..].Trim();
            }
        }
        return (id, UnquoteIfWrapped(rest.Trim()), metadata);
    }

    private static int FindClosingQuote(string text, int startQuote)
    {
        for (int i = startQuote + 1; i < text.Length; i++)
        {
            if (text[i] == '"' && text[i - 1] != '\\') return i;
        }

        return -1;
    }

    private static int FindMatchingOpeningBracketFromEnd(string text)
    {
        int depth = 0;
        bool inQuotes = false;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) inQuotes = !inQuotes;
            if (inQuotes) continue;
            if (c == ']') depth++;
            else if (c == '[')
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static int FindMatchingDelimiter(string text, int openIndex, char open, char close)
    {
        int depth = 0;
        bool inQuotes = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) inQuotes = !inQuotes;
            if (inQuotes) continue;
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    internal static string UnquoteIfWrapped(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            return s[1..^1].Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\\\", "\\");
        }

        return s;
    }

    private static int SkipSpaces(string s, int index)
    {
        while (index < s.Length && (s[index] == ' ' || s[index] == '\t')) index++;
        return index;
    }

    private static string TextAfterSeparator(string line, int start) =>
        start < line.Length && line[start] == ' ' ? line[(start + 1)..] : line[start..];

    private static bool IsIdentStart(char c) => c == '_' || char.IsLetter(c);
    private static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);

    private static bool IsSimpleIdent(string s)
    {
        if (s.Length == 0 || !IsIdentStart(s[0])) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!IsIdentChar(s[i])) return false;
        }

        return true;
    }
}
