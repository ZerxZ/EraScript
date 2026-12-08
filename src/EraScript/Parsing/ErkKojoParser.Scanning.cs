using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Semantics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static List<SourceLine> SplitLines(string source)
    {
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawParts = normalized.Split('\n');
        var list = new List<SourceLine>(rawParts.Length);
        for (int i = 0; i < rawParts.Length; i++)
        {
            string raw = rawParts[i];
            int indent = 0;
            foreach (char c in raw)
            {
                if (c == ' ') indent++;
                else if (c == '\t') indent += 4;
                else break;
            }

            list.Add(new SourceLine(i + 1, indent, raw, raw.Trim()));
        }

        return list;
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

    private static bool TryStripLeadingKeyword(string trimmed, string[] keywords, out string rest)
    {
        foreach (string kw in keywords)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                char.IsWhiteSpace(trimmed[kw.Length]))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool TryStripKojoHeader(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, KojoHeaderKeywords, out rest);

    private static bool TryStripIf(string trimmed, out string cond)
    {
        foreach (string kw in IfKeywords)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '('))
            {
                cond = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        cond = "";
        return false;
    }

    private static bool TryStripElseIf(string trimmed, out string cond)
    {
        foreach (string kw in ElseIfPrefixes)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '('))
            {
                cond = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        cond = "";
        return false;
    }

    private static bool IsElseLine(string trimmed)
    {
        string clean = trimmed.TrimEnd(':').Trim();
        foreach (string kw in ElseKeywords)
        {
            if (clean == kw) return true;
        }

        return false;
    }

    private static bool TryStripChoiceLine(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, ChoiceKeywords, out rest);

    private static bool TryStripMatchLine(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, MatchKeywords, out rest);

    private static bool TryStripCaseLine(string trimmed, out string rest)
    {
        foreach (string kw in CaseKeywords)
        {
            if (trimmed == kw || trimmed == kw + ":")
            {
                rest = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '['))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool IsRandomLine(string trimmed)
    {
        string clean = trimmed.TrimEnd(':').Trim();
        return RandomKeywords.Contains(clean);
    }

    private static bool TryStripWhileLine(string trimmed, out string rest)
    {
        foreach (string kw in WhileKeywords)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '('))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool IsBreakLine(string trimmed) => BreakKeywords.Contains(trimmed);
    private static bool IsContinueLine(string trimmed) => ContinueKeywords.Contains(trimmed);

    private static bool TryStripCallLine(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, CallKeywords, out rest);

    private static bool TryStripJumpLine(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, JumpKeywords, out rest);

    private static bool TryStripDoLine(string trimmed, out string rest)
    {
        foreach (string kw in DoKeywords)
        {
            if (trimmed == kw)
            {
                rest = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '{'))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool TryStripReturnLine(string trimmed, out string expr)
    {
        foreach (string kw in ReturnKeywords)
        {
            if (trimmed == kw)
            {
                expr = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                char.IsWhiteSpace(trimmed[kw.Length]))
            {
                expr = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        expr = "";
        return false;
    }

    private static string NormalizeReturnPrefix(string stmt)
    {
        foreach (string kw in ReturnKeywords)
        {
            if (stmt == kw) return "return";
            if (stmt.StartsWith(kw, StringComparison.Ordinal) &&
                stmt.Length > kw.Length &&
                char.IsWhiteSpace(stmt[kw.Length]))
            {
                return "return " + stmt[kw.Length..].Trim();
            }
        }

        return stmt;
    }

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

    private static bool IsAttributeLine(string trimmed) =>
        TryConsumeAttributesPrefix(trimmed, out int endPos) && endPos == trimmed.Length;

    private static bool TryConsumeAttributesPrefix(string trimmed, out int endPos)
    {
        endPos = 0;
        if (trimmed.Length < 2 || trimmed[0] != '@') return false;

        int pos = 0;
        int count = 0;
        while (pos < trimmed.Length && trimmed[pos] == '@')
        {
            int nameStart = pos + 1;
            if (nameStart >= trimmed.Length || !char.IsAsciiLetterUpper(trimmed[nameStart]))
            {
                return false;
            }

            int nameEnd = nameStart + 1;
            while (nameEnd < trimmed.Length && IsIdentChar(trimmed[nameEnd])) nameEnd++;
            string name = trimmed[nameStart..nameEnd];

            if (ReservedDirectiveNames.Contains(name))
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
        bool isForbiddenHead = ForbiddenConfigHeads.Contains(head) ||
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

    private static bool LooksLikeCodeDecl(string trimmed)
    {
        string check = trimmed;
        if (TryConsumeAttributesPrefix(trimmed, out int endPos) && endPos < trimmed.Length)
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

    private static bool LooksLikeChoiceMeta(string inside)
    {
        int colon = inside.IndexOf(':');
        if (colon <= 0) return false;
        string firstKey = inside[..colon].Trim();
        return firstKey is "WHEN" or "IF" or "LOCK" or "REASON" or "ID";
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

    private static string UnquoteIfWrapped(string s)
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

    private static string TrimLeadingSingleSpace(string s) =>
        s.Length > 0 && s[0] == ' ' ? s[1..] : s;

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
