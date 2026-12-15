using System.Text;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

internal static class LspPresentation
{
    // 仅替换片段开头的声明名，保留其余占位符和示例文本。
    internal static string AliasSnippet(string snippet, string name, string alias) =>
        snippet.StartsWith(name, StringComparison.Ordinal) ? alias + snippet[name.Length..] : snippet;

    internal static string FormatErcEntityDoc(ErcEntityInfo info)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(info.DisplayName))
        {
            sb.Append($"**{info.DisplayName}** (`{info.Key}`)");
        }
        else
        {
            sb.Append($"`{info.Kind}(\"{info.Key}\")`");
        }

        if (!string.IsNullOrWhiteSpace(info.Description))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(info.Description);
        }

        if (info.TalentDefinition is { } td)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append($"形态: `{td.Kind}`");
            if (td.Kind == EraTalentKind.Graded && (td.Min.HasValue || td.Max.HasValue))
            {
                sb.Append($" (`{td.Min}..{td.Max}`)");
            }
            else if (td.Kind == EraTalentKind.Enum && td.AllowedValues is { Count: > 0 })
            {
                sb.Append($" (`{string.Join(" | ", td.AllowedValues)}`)");
            }
        }

        sb.AppendLine();
        sb.AppendLine();
        sb.Append($"*定义于 `{Path.GetFileName(info.FilePath)}:{info.Span.Line}`*");
        return sb.ToString();
    }

    internal static LspMarkupContent? MakeDoc(string? markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? null : new LspMarkupContent("markdown", markdown);

    internal static LspHover Hover(string language, string label, string? documentation, LspRange range)
    {
        string markdown = $"```{language}\n{label}\n```";
        if (!string.IsNullOrWhiteSpace(documentation)) markdown += $"\n\n{documentation}";
        return new LspHover(new LspMarkupContent("markdown", markdown), range);
    }

    internal static int TypeToCompletionKind(EraType type) => type switch
    {
        FunctionType => LspCompletionItemKind.Function,
        ClassType => LspCompletionItemKind.Class,
        InterfaceType => LspCompletionItemKind.Interface,
        EnumType => LspCompletionItemKind.Enum,
        RecordType => LspCompletionItemKind.Struct,
        HostObjectType { IsCharacter: false } => LspCompletionItemKind.Module,
        _ => LspCompletionItemKind.Variable,
    };
}
