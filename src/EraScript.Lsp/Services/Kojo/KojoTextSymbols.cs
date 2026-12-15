using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Parsing;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>文案键的作用域仅限当前文件。使用解析出的引用，避免替换同名角色、脚本变量或正文。</summary>
internal static class KojoTextSymbols
{
    internal sealed record Occurrence(string Key, LspRange Range, bool Declaration);

    internal static LspRange KeyRange(KojoTextDecl declaration, string[] lines)
    {
        int line = declaration.Span.Line - 1;
        string raw = lines[line];
        int start = raw.Length - raw.TrimStart().Length;
        if (raw[start] == '@')
        {
            while (start < raw.Length && !char.IsWhiteSpace(raw[start])) start++;
            while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
        }
        return new(new(line, start), new(line, start + declaration.Key.Length));
    }

    internal static IEnumerable<Occurrence> Occurrences(EraScriptFile? ast, string[] lines)
    {
        if (ast is not { FileKind: EraFileKind.Kojo }) yield break;
        foreach (var declaration in ast.Declarations.OfType<KojoTextDecl>())
            yield return new(declaration.Key, KeyRange(declaration, lines), true);
        foreach (var reference in ast.KojoTextReferences)
        {
            int line = reference.Span.Line - 1;
            int start = reference.Span.Column - 1;
            // 经过转义的元数据可能无法映射回原始列。只允许精确命中的键参与编辑。
            if (start < 2 || !lines[line].AsSpan(start - 2).StartsWith("{#" + reference.Key + "}", StringComparison.Ordinal))
                continue;
            yield return new(reference.Key, new(new(line, start), new(line, start + reference.Key.Length)), false);
        }
    }

    internal static Occurrence? At(AnalyzedDocument doc, LspPosition position) =>
        Occurrences(doc.CompileResult.Ast, doc.Lines).FirstOrDefault(item =>
            item.Range.Start.Line == position.Line && position.Character >= item.Range.Start.Character &&
            position.Character <= item.Range.End.Character);

    internal static LspLocation? Definition(AnalyzedDocument doc, string key) =>
        doc.CompileResult.KojoTexts.FirstOrDefault(t => t.Key == key) is { } text
            ? new(doc.Uri, KeyRange(text, doc.Lines)) : null;

    internal static LspHover? Hover(AnalyzedDocument doc, Occurrence item) =>
        doc.CompileResult.KojoTexts.FirstOrDefault(t => t.Key == item.Key) is { } text
            ? new(new("plaintext", $"@TEXT {text.Key}\n{text.Text}"), item.Range) : null;

    internal static bool CanRename(AnalyzedDocument doc, string key, string replacement) =>
        ErkKojoParser.IsTextKey(replacement) && doc.CompileResult.KojoTexts.Any(t => t.Key == key) &&
        !doc.CompileResult.KojoTexts.Any(t => t.Key == replacement && t.Key != key);

    internal static bool IsStaticText(string[] lines, EraKojoCatalog rules, int line)
    {
        for (int i = Math.Min(line, lines.Length - 1); i >= 0; i--)
        {
            string raw = lines[i];
            if (string.IsNullOrWhiteSpace(raw) || char.IsWhiteSpace(raw[0]) ||
                raw.StartsWith("//", StringComparison.Ordinal) || raw.StartsWith("--", StringComparison.Ordinal))
                continue;
            return rules.TryStripDirective(raw, Attributes.EraKojoDirectiveKind.TextBlock,
                out _, allowEmptyTail: true, extraDelimiter: '(');
        }
        return false;
    }

    internal static LspCompletionList? Complete(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        var match = Regex.Match(prefix, @"(?<!\\)\{#([\p{L}\p{Nd}_.]*)$");
        if (!match.Success || IsStaticText(doc.Lines, doc.Catalog.KojoCatalog, pos.Line)) return null;
        string typed = match.Groups[1].Value;
        int part = typed.LastIndexOf('.') + 1;
        string suffix = doc.Lines[pos.Line].AsSpan(pos.Character).StartsWith("}", StringComparison.Ordinal) ? "" : "}";
        var items = doc.CompileResult.KojoTexts
            .Where(text => text.Key.StartsWith(typed, StringComparison.Ordinal))
            .Select(text => new LspCompletionItem(text.Key, LspCompletionItemKind.Constant, "@TEXT",
                new LspMarkupContent("plaintext", text.Text), text.Key[part..] + suffix, FilterText: text.Key[part..]))
            .ToList();
        return new(false, items);
    }
}
