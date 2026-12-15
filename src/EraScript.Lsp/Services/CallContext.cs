using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services;

/// <summary>从光标前的一行文本中找到最内层调用。引号尚未闭合时仍保留外部参数位置。</summary>
internal readonly record struct CallContext(
    string Name, int Argument, bool IsDirective, string CurrentArgument, bool InString)
{
    internal string? ArgumentName
    {
        get
        {
            int colon = CurrentArgument.IndexOf(':');
            return colon > 0 ? CurrentArgument[..colon].TrimEnd() : null;
        }
    }

    internal static CallContext? Find(string prefix)
    {
        var (opening, argument, argumentStart, inString) = Scan(prefix);
        if (opening < 0) return null;

        string before = prefix[..opening].TrimEnd();
        string name = ExtractReceiver(before);
        if (name.Length == 0) return null;
        int start = before.Length - name.Length;
        string current = prefix[argumentStart..].TrimStart();
        return new(name, argument, start > 0 && before[start - 1] == '@', current, inString);
    }

    internal static int ArgumentIndex(string arguments) => Scan(arguments).Argument;

    private static (int Opening, int Argument, int ArgumentStart, bool InString) Scan(string text)
    {
        var parents = new Stack<(int Opening, int Argument, int ArgumentStart)>();
        int opening = -1;
        int argument = 0;
        int argumentStart = 0;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }

            if (c is '"' or '\'' or '`') quote = c;
            else if (c is '(' or '[' or '{')
            {
                parents.Push((opening, argument, argumentStart));
                opening = i;
                argument = 0;
                argumentStart = i + 1;
            }
            else if (c is ')' or ']' or '}')
            {
                if (parents.Count != 0) (opening, argument, argumentStart) = parents.Pop();
            }
            else if (c == ',')
            {
                argument++;
                argumentStart = i + 1;
            }
        }

        // 编辑数组或对象字面量时仍显示外层调用，忽略字面量内部的逗号。
        while (opening >= 0 && text[opening] != '(')
            (opening, argument, argumentStart) = parents.Pop();
        return (opening, argument, argumentStart, quote != '\0');
    }
}
