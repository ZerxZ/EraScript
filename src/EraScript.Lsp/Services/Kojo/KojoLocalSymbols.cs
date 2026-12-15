using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Parsing;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>以声明位置区分同名变量。只在表达式和占位符中查询引用，正文保留原样。</summary>
internal static class KojoLocalSymbols
{
    internal static LspRange Declaration(KojoLocal local)
    {
        int line = local.Span.Line - 1, start = local.Span.Column - 1;
        return new(new(line, start), new(line, start + local.Name.Length));
    }

    internal static KojoLocal? At(AnalyzedDocument doc, LspPosition pos)
    {
        if (doc.CompileResult.Ast is not { KojoLocals.Count: > 0 } ast ||
            (uint)pos.Line >= (uint)doc.Lines.Length ||
            !TryGetWordRangeAt(doc.Lines[pos.Line], pos.Character, out var name, out _, out _)) return null;
        return Occurrences(ast, doc.Lines, doc.Catalog.KojoCatalog, name, pos.Line)
            .FirstOrDefault(hit => pos.Character >= hit.Range.Start.Character &&
                                   pos.Character <= hit.Range.End.Character).Local;
    }

    internal static bool CanRename(EraScriptFile ast, KojoLocal local, string name) =>
        !name.StartsWith(local.IsStoryState ? "__" : "__erk_", StringComparison.Ordinal) &&
        !(local.IsStoryState && ast.Declarations.OfType<ImportDecl>().Any(d => d.Names.Contains(name))) &&
        !ast.KojoLocals.Any(other => other != local && other.Name == name &&
            other.Span.Line <= local.EndLine && local.Span.Line <= other.EndLine) &&
        !ast.Declarations.OfType<FunctionDecl>().Any(f => (local.IsStoryState || f.Span.Line == local.SectionLine) &&
            (local.IsStoryState && f.Name == name || f.Parameters.Any(p => p.Name == name)));

    internal static IEnumerable<(KojoLocal Local, LspRange Range)> Occurrences(EraScriptFile? ast, string[] lines,
        EraKojoCatalog rules, string name, int? onlyLine = null)
    {
        if (ast == null) yield break;
        var sites = ast.KojoLocals.Where(v => v.Name == name).OrderByDescending(v => v.Span.Line).ToArray();
        if (sites.Length == 0) yield break;
        int last = onlyLine ?? Math.Min(lines.Length - 1, sites.Max(v => v.EndLine) - 1);
        for (int line = onlyLine ?? sites[^1].Span.Line - 1; line <= last; line++)
        {
            if (!lines[line].Contains(name, StringComparison.Ordinal)) continue;
            var declaration = sites.FirstOrDefault(v => v.Span.Line == line + 1);
            if (declaration != null) yield return (declaration, Declaration(declaration));
            var visible = sites.FirstOrDefault(v => v.VisibleAt(line + 1));
            if (visible == null) continue;
            // @TEXT 的占位符由宿主填充，即便与跨章状态同名也不应随它重命名。
            if (visible.IsStoryState && KojoTextSymbols.IsStaticText(lines, rules, line)) continue;
            foreach (int start in Columns(lines[line], rules, name).Distinct())
            {
                if (start == declaration?.Span.Column - 1) continue;
                yield return (visible, new(new(line, start), new(line, start + name.Length)));
            }
        }
    }

    private static IEnumerable<int> Columns(string raw, EraKojoCatalog rules, string name)
    {
        string line = raw.Trim();
        if (line.StartsWith("//", StringComparison.Ordinal)) yield break;
        if (rules.TryStripScriptTailPrefix(line, out var tail) ||
            rules.TryStripDirective(line, EraKojoDirectiveKind.ConditionIf, out tail, extraDelimiter: '(') ||
            rules.TryStripDirective(line, EraKojoDirectiveKind.ConditionElseIf, out tail, extraDelimiter: '(') ||
            rules.TryStripDirective(line, EraKojoDirectiveKind.WhileLoop, out tail, extraDelimiter: '('))
        {
            foreach (int column in Identifiers(tail, name)) yield return raw.LastIndexOf(tail, StringComparison.Ordinal) + column;
            yield break;
        }
        if (rules.TryStripDirective(line, EraKojoDirectiveKind.ChoiceItem, out var choice) &&
            ErkKojoParser.SplitChoiceHeader(choice, rules).Metadata is { } metadata)
            foreach (int column in Identifiers(metadata, name)) yield return raw.LastIndexOf(metadata, StringComparison.Ordinal) + column;
        foreach (var token in KojoTextTemplate.Scan(raw, id => id == name))
        {
            if (token.Kind == KojoTextTemplate.Kind.Parameter) yield return token.Start + 1;
            if (token.Kind == KojoTextTemplate.Kind.Expression)
                foreach (int column in Identifiers(token.Text[2..^1], name)) yield return token.Start + 2 + column;
        }
    }

    private static IEnumerable<int> Identifiers(string expression, string name)
    {
        var (tokens, _) = EraLexer.Tokenize(expression, "expression.ers");
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != EraTokenKind.Identifier || token.Text != name) continue;
            if (i > 0 && tokens[i - 1].Kind is EraTokenKind.Dot or EraTokenKind.QuestionDot) continue;
            if (i + 1 < tokens.Count && tokens[i + 1].Kind == EraTokenKind.Colon) continue;
            yield return token.Span.Column - 1;
        }
    }
}
