using EraScript.Ast;
using EraScript.Lsp.Protocol;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>只处理解析器记录的标签声明和跳转。正文里的同名词语不属于标签。</summary>
internal static class KojoLabelSymbols
{
    internal static IEnumerable<KojoLabelSite> Declarations(AnalyzedDocument doc, int line)
    {
        if (doc.CompileResult.Ast is not { } ast) return [];
        var section = ast.Declarations.OfType<FunctionDecl>().LastOrDefault(fn => fn.Span.Line <= line + 1);
        return ast.KojoLabels.Where(site => site.Declaration && site.SectionLine == section?.Span.Line);
    }

    internal static LspRange Range(KojoLabelSite site, string[] lines)
    {
        int line = site.Span.Line - 1;
        string raw = lines[line];
        int start = raw.LastIndexOf(site.Name, StringComparison.Ordinal);
        return new(new(line, start), new(line, start + site.Name.Length));
    }

    internal static KojoLabelSite? At(AnalyzedDocument doc, LspPosition pos)
    {
        foreach (var site in doc.CompileResult.Ast?.KojoLabels ?? [])
        {
            if (site.Span.Line != pos.Line + 1) continue;
            var range = Range(site, doc.Lines);
            if (pos.Character >= range.Start.Character - (site.Declaration ? 0 : 1) &&
                pos.Character <= range.End.Character) return site;
        }
        return null;
    }

    internal static LspLocation? Definition(AnalyzedDocument doc, LspPosition pos)
    {
        if (At(doc, pos) is not { } current) return null;
        var target = Declarations(doc, pos.Line).FirstOrDefault(site => site.Name == current.Name);
        return target is null ? null : new(doc.Uri, Range(target, doc.Lines));
    }
}
