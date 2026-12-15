using System.Text;

namespace EraScript.Kojo;

/// <summary>编译与预览共用的单遍扫描。静态文案和脚本表达式的结果不会再次参与扫描。</summary>
internal static class KojoTextTemplate
{
    internal enum Kind { Literal, Reference, Expression, Unclosed }
    internal readonly record struct Token(Kind Kind, int Start, string Text);

    internal static IEnumerable<Token> Scan(string text)
    {
        int start = 0;
        for (int i = 0; i + 1 < text.Length; i++)
        {
            bool expression = text[i] == '$' && text[i + 1] == '{';
            if (!expression && (text[i] != '{' || text[i + 1] != '#')) continue;
            if (!expression && i > start && text[i - 1] == '\\')
            {
                if (i - 1 > start) yield return new(Kind.Literal, start, text[start..(i - 1)]);
                start = i;
                continue;
            }

            if (i > start) yield return new(Kind.Literal, start, text[start..i]);
            int end = expression ? EndOfExpression(text, i + 2) : text.IndexOf('}', i + 2);
            if (end < 0)
            {
                yield return new(Kind.Unclosed, i, text[i..]);
                yield break;
            }

            yield return new(expression ? Kind.Expression : Kind.Reference, i, text[i..(end + 1)]);
            i = end;
            start = end + 1;
        }
        if (start < text.Length) yield return new(Kind.Literal, start, text[start..]);
    }

    private static int EndOfExpression(string text, int start)
    {
        int depth = 1;
        char quote = '\0';
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }
        return -1;
    }

    internal static string Preview(string text, IReadOnlyDictionary<string, string> texts)
    {
        if (!text.Contains("{#", StringComparison.Ordinal)) return text;

        var result = new StringBuilder();
        foreach (var token in Scan(text))
        {
            if (token.Kind == Kind.Reference && texts.TryGetValue(token.Text[2..^1], out var value))
                result.Append(value);
            else result.Append(token.Text);
        }
        return result.ToString();
    }
}
