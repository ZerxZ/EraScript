using System.Text;
using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

public static partial class LuaAnnotationLoader
{
    private static void PopulateInlineTableFields(string tableText, Dictionary<string, EraType> target, AnalysisState state)
    {
        string trimmed = tableText.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return;
        string inside = trimmed[1..^1].Trim();
        if (inside.Length == 0) return;

        foreach (string item in SplitTopLevel(inside, ','))
        {
            ParseSingleTableFieldSegment(item, target, state);
        }
    }

    private static void ParseSingleTableFieldSegment(string segment, Dictionary<string, EraType> target, AnalysisState state)
    {
        string item = segment.Trim();
        if (item.Length == 0) return;
        int eq = FindTopLevelChar(item, '=');
        if (eq <= 0) return;

        string rawKey = item[..eq].Trim();
        string val = item[(eq + 1)..].Trim();

        string? key = null;
        if (IsIdent(rawKey))
        {
            key = rawKey;
        }
        else if (rawKey.StartsWith('[') && rawKey.EndsWith(']'))
        {
            string inner = rawKey[1..^1].Trim();
            if (IsSingleStringLiteral(inner)) key = inner[1..^1];
        }

        if (key is not null)
        {
            target[key] = InferLuaExprType(val, state, null);
        }
    }

    private static int FindMatchingBlockEnd(string[] lines, int startLine)
    {
        int depth = 0;
        for (int i = startLine; i < lines.Length; i++)
        {
            string code = StripInlineLuaComment(lines[i]);
            if (code.Length == 0) continue;
            depth += CountBlockDelta(code);
            if (depth <= 0) return i;
        }

        return lines.Length - 1;
    }

    private static int FindMatchingBraceEnd(string[] lines, int startLine)
    {
        int depth = 0;
        for (int i = startLine; i < lines.Length; i++)
        {
            string code = StripInlineLuaComment(lines[i]);
            if (code.Length == 0) continue;
            depth += CountBraceDelta(code);
            if (depth <= 0) return i;
        }

        return lines.Length - 1;
    }

    private static int CountBlockDelta(string code)
    {
        string clean = StripStringLiterals(code);
        int delta = 0;
        foreach (Match m in BlockKeywordRegex().Matches(clean))
        {
            switch (m.Value)
            {
                case "function" or "then" or "do" or "repeat":
                    delta++;
                    break;
                case "end" or "until":
                    delta--;
                    break;
                case "elseif":
                    // `elseif ... then` 中的 `then` 会 +1，这里抵消 1，保持净增量为 0
                    delta--;
                    break;
            }
        }

        return delta;
    }

    private static int CountBraceDelta(string code)
    {
        int delta = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (c == '"' && !inSingle && (i == 0 || code[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || code[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c == '{') delta++;
            else if (c == '}') delta--;
        }

        return delta;
    }

    private static bool TryFindClosingBraceInSingleLine(string text, int openIndex, out int closeIndex)
    {
        closeIndex = FindClosingBraceIndexInLine(text, openIndex);
        return closeIndex >= 0;
    }

    private static int FindClosingBraceIndexInLine(string text, int openIndex)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static string StripStringLiterals(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\'))
            {
                inDouble = !inDouble;
                sb.Append(' ');
                continue;
            }

            if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\'))
            {
                inSingle = !inSingle;
                sb.Append(' ');
                continue;
            }

            sb.Append(inDouble || inSingle ? ' ' : c);
        }

        return sb.ToString();
    }

    private static bool IsSingleStringLiteral(string s)
    {
        if (s.Length < 2) return false;
        char q = s[0];
        if ((q != '"' && q != '\'') || s[^1] != q) return false;
        for (int i = 1; i < s.Length - 1; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }

            if (s[i] == q) return false;
        }

        return true;
    }

    private static bool ContainsTopLevelOperator(string expr, string op)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i <= expr.Length - op.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && expr.AsSpan(i, op.Length).SequenceEqual(op.AsSpan())) return true;
        }

        return false;
    }

    private static bool ContainsTopLevelSingleChar(string expr, char target)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && c == target)
            {
                // 跳过一元负号（位于开头）
                if (target == '-' && i == 0) continue;
                return true;
            }
        }

        return false;
    }

    private static int FindTopLevelKeyword(string expr, string keyword)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i <= expr.Length - keyword.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && expr.AsSpan(i, keyword.Length).SequenceEqual(keyword.AsSpan()))
            {
                bool leftOk = i == 0 || !(char.IsLetterOrDigit(expr[i - 1]) || expr[i - 1] == '_');
                bool rightOk = i + keyword.Length >= expr.Length || !(char.IsLetterOrDigit(expr[i + keyword.Length]) || expr[i + keyword.Length] == '_');
                if (leftOk && rightOk) return i;
            }
        }

        return -1;
    }

    private static List<string> ExtractStringLiterals(string expr)
    {
        var result = new List<string>();
        foreach (string part in SplitTopLevel(expr, '|'))
        {
            string p = part.Trim();
            if (IsSingleStringLiteral(p))
            {
                result.Add(p[1..^1]);
            }
        }

        return result;
    }

    private static string StripTrailingComment(string text)
    {
        string s = text.Trim();
        int hash = FindTopLevelChar(s, '#');
        if (hash >= 0) s = s[..hash].Trim();
        int comment = s.IndexOf("--", StringComparison.Ordinal);
        if (comment >= 0) s = s[..comment].Trim();
        int at = FindTopLevelChar(s, '@');
        if (at >= 0) s = s[..at].Trim();
        return s;
    }

    private static string StripInlineLuaComment(string text)
    {
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            else if (!inDouble && !inSingle && c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                return text[..i].Trim();
            }
        }

        return text.Trim();
    }

    private static List<string> SplitTopLevel(string text, char sep)
    {
        var parts = new List<string>();
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '<' or '{' or '[') depth++;
            else if (c is ')' or '>' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (c == sep && depth == 0)
            {
                parts.Add(text[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(text[start..].Trim());
        return parts;
    }

    private static int FindTopLevelChar(string text, char target)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '<' or '{' or '[') depth++;
            else if (c is ')' or '>' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (c == target && depth == 0) return i;
        }

        return -1;
    }

    private static int FindMatchingClose(string text, int openIndex, char open, char close)
    {
        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
        {
            if (text[i] == open) depth++;
            else if (text[i] == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static bool IsBalanced(string text)
    {
        int depth = 0;
        foreach (char c in text)
        {
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth < 0) return false;
            }
        }

        return depth == 0;
    }

    private static bool IsIdent(string s)
    {
        if (s.Length == 0 || !(char.IsLetter(s[0]) || s[0] == '_')) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_')) return false;
        }

        return true;
    }

    private static bool IsIgnored(string rootDir, string filePath, IReadOnlySet<string> ignoreDirs)
    {
        string rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments[..^1])
        {
            if (ignoreDirs.Contains(seg)) return true;
        }

        return false;
    }

    [GeneratedRegex(@"^---@class\s+(?:\(exact\)\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<(?<generics>[^>]+)>)?(?:\s*:\s*(?<base>[A-Za-z_][A-Za-z0-9_]*))?")]
    private static partial Regex ClassTagRegex();

    [GeneratedRegex(@"^---@field\s+(?:(?:public|private|protected|package|readonly)\s+)*(?<name>[A-Za-z_][A-Za-z0-9_]*)(?<opt>\??)\s+(?<type>.+)$")]
    private static partial Regex FieldTagRegex();

    [GeneratedRegex(@"^---@alias\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+(?<expr>.+)$")]
    private static partial Regex AliasTagRegex();

    [GeneratedRegex(@"^---@generic\s+(?<list>.+)$")]
    private static partial Regex GenericTagRegex();

    [GeneratedRegex(@"^---@param\s+(?<name>[A-Za-z_][A-Za-z0-9_]*|\.\.\.)(?<opt>\??)\s+(?<type>.+)$")]
    private static partial Regex ParamTagRegex();

    [GeneratedRegex(@"^---@return\s+(?<type>.+)$")]
    private static partial Regex ReturnTagRegex();

    [GeneratedRegex(@"^---@type\s+(?<type>.+)$")]
    private static partial Regex TypeTagRegex();

    [GeneratedRegex(@"^(?<local>local\s+)?function\s+(?:(?<owner>[A-Za-z_][A-Za-z0-9_]*)[.:])?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\((?<args>[^)]*)\)")]
    private static partial Regex FunctionDeclRegex();

    [GeneratedRegex(@"^function\s*\((?<args>[^)]*)\)")]
    private static partial Regex AnonFunctionHeaderRegex();

    [GeneratedRegex(@"\b(?:local\s+)?function\b")]
    private static partial Regex NestedFunctionStartRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\.(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex MemberAssignRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\[\s*[""'](?<field>[A-Za-z_][A-Za-z0-9_]*)[""']\s*\]\s*=\s*(?<rhs>.+)$")]
    private static partial Regex BracketMemberAssignRegex();

    [GeneratedRegex(@"^(?<local>local\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex VarAssignRegex();

    [GeneratedRegex(@"^local\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex LocalVarAssignInFnRegex();

    [GeneratedRegex(@"^(?:(?<key>[A-Za-z_][A-Za-z0-9_]*)|\[\s*[""'](?<bkey>[A-Za-z_][A-Za-z0-9_]*)[""']\s*\])\s*=\s*(?<val>.+)$")]
    private static partial Regex TableFieldEntryRegex();

    [GeneratedRegex(@"^return\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*;?\s*$")]
    private static partial Regex ReturnIdentRegex();

    [GeneratedRegex(@"\b(?:function|then|do|repeat|end|until|elseif)\b")]
    private static partial Regex BlockKeywordRegex();

    [GeneratedRegex(@"^(?<callee>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)\s*\(.*\)$")]
    private static partial Regex CallExprRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\.(?<field>[A-Za-z_][A-Za-z0-9_]*)$")]
    private static partial Regex MemberAccessExprRegex();
}
