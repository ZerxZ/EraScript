using System.Text.RegularExpressions;
using EraScript.Ast;

namespace EraScript.Lsp.Services.Scripting;

internal static class ScriptSyntax
{
    internal static bool IsTypeAnnotationPosition(string prefix)
    {
        // 匹配 `x: |` / `foo(a: |` / `function f(): |` / `let x: |`，但排除对象字面量 `{ key: val }` 与 `switch` / `? :`
        if (Regex.IsMatch(prefix, @"\b(?:let|const|public|private|readonly|static)\s+[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"\)\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"(?:\(|,)\s*(?:public\s+|private\s+|readonly\s+)*[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$") &&
            !prefix.Contains('{'))
        {
            return true;
        }

        return false;
    }

    internal static bool TryExtractMemberAccessReceiverMultiline(string[] lines, int lineIdx, string prefix, out string receiverExpr)
    {
        if (TryExtractMemberAccessReceiver(prefix, out receiverExpr))
        {
            return true;
        }

        // 支持多行链式调用：`sb.append_line("x")\n  .indent()\n  .` 或 `  .app|`
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;
        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        string beforeDot = prefix[..(end - 1)].TrimEnd('?').Trim();
        if (!string.IsNullOrEmpty(beforeDot))
        {
            return false;
        }

        // 向上拼接延续链条，直到遇到不是以 `.` 开头的首行接收者
        var parts = new Stack<string>();
        int startPrev = Math.Min(lineIdx - 1, lines.Length - 1);
        for (int i = startPrev; i >= Math.Max(0, startPrev - 20); i--)
        {
            string prevTrimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(prevTrimmed) || prevTrimmed.StartsWith("//", StringComparison.Ordinal))
            {
                break;
            }

            if (prevTrimmed.StartsWith('.') || prevTrimmed.StartsWith("?.", StringComparison.Ordinal))
            {
                parts.Push(prevTrimmed);
                continue;
            }

            // 首行可能是 `sb.append_line(...)` 或 `const x = sb.append(...)`
            string head = ExtractReceiver(prevTrimmed);
            if (!string.IsNullOrEmpty(head))
            {
                parts.Push(head);
            }

            break;
        }

        if (parts.Count == 0)
        {
            receiverExpr = "";
            return false;
        }

        receiverExpr = string.Concat(parts);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    internal static bool TryExtractMemberAccessReceiver(string prefix, out string receiverExpr)
    {
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;

        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        receiverExpr = ExtractReceiver(prefix[..(end - 1)]);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    internal static string ExtractReceiver(string beforeDot)
    {
        int i = beforeDot.Length;
        if (i > 0 && beforeDot[i - 1] == '?') i--;
        while (i > 0 && char.IsWhiteSpace(beforeDot[i - 1])) i--;

        int end = i;
        int parenDepth = 0;
        int bracketDepth = 0;

        while (i > 0)
        {
            char c = beforeDot[i - 1];
            if (c == ')') { parenDepth++; i--; continue; }
            if (c == '(')
            {
                if (parenDepth == 0) break;
                parenDepth--;
                i--;
                continue;
            }

            if (c == ']') { bracketDepth++; i--; continue; }
            if (c == '[')
            {
                if (bracketDepth == 0) break;
                bracketDepth--;
                i--;
                continue;
            }

            if (parenDepth > 0 || bracketDepth > 0)
            {
                i--;
                continue;
            }

            if (IsIdentChar(c) || c == '.' || c == '?')
            {
                i--;
                continue;
            }

            break;
        }

        string raw = beforeDot[i..end].Trim();
        string before = beforeDot[..i].TrimEnd();
        if (before.EndsWith("new", StringComparison.Ordinal) &&
            (before.Length == 3 || !IsIdentChar(before[^4])))
        {
            raw = "new " + raw;
        }

        return raw;
    }

    internal static List<string> SplitMemberChain(string expr)
    {
        var list = new List<string>();
        int start = 0;
        int pDepth = 0;
        int bDepth = 0;
        bool inStr = false;
        char quote = '\0';

        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (inStr)
            {
                if (c == quote && (i == 0 || expr[i - 1] != '\\')) inStr = false;
                continue;
            }

            if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
            if (c == '(') pDepth++;
            else if (c == ')') pDepth = Math.Max(0, pDepth - 1);
            else if (c == '[') bDepth++;
            else if (c == ']') bDepth = Math.Max(0, bDepth - 1);
            else if (c == '.' && pDepth == 0 && bDepth == 0)
            {
                string seg = expr[start..i].Trim().TrimEnd('?');
                if (!string.IsNullOrEmpty(seg)) list.Add(seg);
                start = i + 1;
            }
        }

        string tail = expr[start..].Trim().TrimEnd('?');
        if (!string.IsNullOrEmpty(tail)) list.Add(tail);
        return list;
    }

    internal static string ExtractLeadingIdent(string seg)
    {
        int i = 0;
        while (i < seg.Length && IsIdentChar(seg[i])) i++;
        return seg[..i];
    }

    internal static bool IsCursorInsideBlock(string[] lines, int startLine1, int cursorLine1, bool isIndentBased)
    {
        if (cursorLine1 < startLine1) return false;
        if (isIndentBased) return true;

        int startIdx = Math.Max(0, startLine1 - 1);
        int cursorIdx = Math.Clamp(cursorLine1 - 1, 0, Math.Max(0, lines.Length - 1));
        int depth = 0;
        bool sawOpen = false;
        bool inStr = false;
        char quote = '\0';

        for (int i = startIdx; i < lines.Length; i++)
        {
            string l = lines[i];
            for (int cIdx = 0; cIdx < l.Length; cIdx++)
            {
                char c = l[cIdx];
                if (!inStr && c == '/' && cIdx + 1 < l.Length && l[cIdx + 1] == '/') break;
                if (inStr)
                {
                    if (c == quote && (cIdx == 0 || l[cIdx - 1] != '\\')) inStr = false;
                    continue;
                }

                if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
                if (c == '{') { depth++; sawOpen = true; }
                else if (c == '}')
                {
                    depth--;
                    if (sawOpen && depth <= 0)
                    {
                        // 块的结束行就是 i
                        return cursorIdx <= i;
                    }
                }
            }

            if (i >= cursorIdx && sawOpen && depth > 0)
            {
                return true;
            }
        }

        return sawOpen && depth > 0;
    }

    internal static string FormatTypeRef(EraTypeRef tr) => tr switch
    {
        SimpleTypeRef s => s.Name,
        NullableTypeRef n => FormatTypeRef(n.Inner) + "?",
        ArrayTypeRef a => FormatTypeRef(a.Element) + "[]",
        GenericTypeRef g => $"{g.Name}<{string.Join(", ", g.TypeArguments.Select(FormatTypeRef))}>",
        FunctionTypeRef f => $"({string.Join(", ", f.ParameterTypes.Select(FormatTypeRef))}) => {FormatTypeRef(f.ReturnType)}",
        _ => "any",
    };

    internal static bool TryGetWordRangeAt(string line, int col, out string word, out int start, out int end)
    {
        col = Math.Clamp(col, 0, line.Length);
        if (col == line.Length && col > 0 && IsIdentChar(line[col - 1])) col--;
        else if (col > 0 && col < line.Length && !IsIdentChar(line[col]) && IsIdentChar(line[col - 1])) col--;

        if (col >= line.Length || !IsIdentChar(line[col]))
        {
            word = "";
            start = end = col;
            return false;
        }

        start = col;
        while (start > 0 && IsIdentChar(line[start - 1])) start--;
        end = col + 1;
        while (end < line.Length && IsIdentChar(line[end])) end++;
        word = line[start..end];
        return word.Length > 0;
    }

    internal static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);
}
