using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Parsing;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>仅为当前源码生成可审阅的编辑。客户端决定是否应用，不直接写入工作区。</summary>
internal sealed class KojoQuickFixes(EraLspWorkspace workspace, AnalyzedDocument doc)
{
    internal IReadOnlyList<LspCodeAction> ForRange(LspRange range, CancellationToken ct)
    {
        if (doc.CompileResult.Ast is not { } ast || range.Start.Line < 0 || range.End.Line < range.Start.Line) return [];
        var actions = new List<LspCodeAction>();
        bool Selected(int line) => line - 1 >= range.Start.Line && line - 1 <= range.End.Line;
        foreach (var label in ast.KojoLabels.Where(s => !s.Declaration && Selected(s.Span.Line)))
        {
            var names = KojoLabelSymbols.Declarations(doc, label.Span.Line - 1).Select(d => d.Name);
            SuggestName(label.Name, names, KojoLabelSymbols.Range(label, doc.Lines), actions);
        }

        foreach (var site in ast.KojoSections.Where(s => !s.Declaration && s.ModulePath == null && Selected(s.Span.Line)))
        {
            ct.ThrowIfCancellationRequested();
            if (doc.Catalog.Globals.ContainsKey(site.Name) ||
                ast.Declarations.OfType<ImportDecl>().Any(i => i.Names.Contains(site.Name)) ||
                ast.Declarations.OfType<FunctionDecl>().Any(f => f.Name == site.Name)) continue;
            var section = ast.Declarations.OfType<FunctionDecl>().LastOrDefault(f => f.Span.Line < site.Span.Line);
            var targets = KojoSectionSymbols.Targets(doc, ast, section).Select(t => t.Function.Name);
            SuggestName(site.Name, targets, KojoSectionSymbols.Range(site), actions);
            if (!ast.IsFragmentLibrary)
                SuggestImports(ast, site.Name, section?.IsPreset == true, actions, ct);
        }

        foreach (var diagnostic in doc.CompileResult.Diagnostics.Where(d => d.Code == "ERA240" && Selected(d.Span.Line)))
            if (string.Equals(doc.FilePath, diagnostic.Span.FilePath, StringComparison.OrdinalIgnoreCase))
                SuggestDeclaration(ast, diagnostic.Span.Line - 1, actions);
        return actions.DistinctBy(a => (a.Title, a.Edit.Changes[doc.Uri][0].Range)).ToArray();
    }

    private void SuggestImports(EraScriptFile ast, string name, bool preset, List<LspCodeAction> actions, CancellationToken ct)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (file, relative) in workspace.FindFragmentLibraries(doc, name, preset, ct))
        {
            var existing = ast.KojoSections.LastOrDefault(s => s.ModulePath is { } path &&
                file.Equals(doc.ResolvedImportPaths.GetValueOrDefault(path), comparison));
            var cursor = existing == null ? new LspPosition(0, 0) : KojoSectionSymbols.Range(existing).End;
            string newline = doc.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string directive = doc.Catalog.KojoCatalog.GetPrefixes(EraKojoDirectiveKind.TopLevelImport).First();
            string insert = existing == null ? $"{directive} {{ {name} }} FROM \"{relative}\"{newline}" : ", " + name;
            actions.Add(Edit($"从 {relative} 导入 {name}", new(cursor, cursor), insert));
        }
    }

    private void SuggestDeclaration(EraScriptFile ast, int line, List<LspCodeAction> actions)
    {
        if ((uint)line >= (uint)doc.Lines.Length) return;
        string raw = doc.Lines[line];
        var rules = doc.Catalog.KojoCatalog;
        if (!ErkKojoParser.TryReadLocal(rules, raw.Trim(), out bool declaration, out string source) || declaration) return;
        var (tokens, _) = EraLexer.Tokenize(source, doc.FilePath);
        if (tokens.Count < 3 || tokens[0].Kind != EraTokenKind.Identifier || tokens[1].Text != "=") return;
        string name = tokens[0].Text;
        int offset = raw.LastIndexOf(source, StringComparison.Ordinal);
        var locals = ast.KojoLocals.Where(v => v.VisibleAt(line + 1)).Select(v => v.Name);
        SuggestName(name, locals, new(new(line, offset), new(line, offset + name.Length)), actions);

        var section = ast.Declarations.OfType<FunctionDecl>().LastOrDefault(f => f.Span.Line <= line + 1);
        if (section == null || section.Parameters.Any(p => p.Name == name) ||
            ast.KojoLocals.Any(v => v.Name == name && (v.IsStoryState || v.SectionLine == section.Span.Line)) ||
            ast.KojoLabels.Any(l => l.SectionLine == section.Span.Line && l.Span.Line < line + 1) ||
            tokens.Skip(2).Any(t => t.Kind == EraTokenKind.Identifier && t.Text == name) ||
            name.StartsWith("__erk_", StringComparison.Ordinal)) return;
        int start = raw.Length - raw.TrimStart().Length;
        string keyword = rules.GetPrefixes(EraKojoDirectiveKind.LocalDeclaration).First();
        actions.Add(Edit($"用 {keyword} 声明局部变量 {name}", new(new(line, start),
            new(line, raw[..offset].TrimEnd().Length)), keyword));
    }

    private void SuggestName(string name, IEnumerable<string> options, LspRange range, List<LspCodeAction> actions)
    {
        var names = options.ToHashSet(StringComparer.Ordinal);
        if (names.Contains(name)) return;
        foreach (string candidate in names.Where(n => OneEdit(name, n)).Order(StringComparer.Ordinal))
            actions.Add(Edit($"将 {name} 更正为 {candidate}", range, candidate));
    }

    // 仅提供一处增删、替换或相邻字符互换的候选，不替作者猜测整段名称。
    private static bool OneEdit(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (Math.Abs(left.Length - right.Length) > 1) return false;
        int common = left.CommonPrefixLength(right);
        left = left[common..];
        right = right[common..];
        if (left.Length > right.Length) return left[1..].SequenceEqual(right);
        if (right.Length > left.Length) return right[1..].SequenceEqual(left);
        return left.Length > 0 && (left[1..].SequenceEqual(right[1..]) ||
            left.Length > 1 && left[0] == right[1] && left[1] == right[0] && left[2..].SequenceEqual(right[2..]));
    }

    private LspCodeAction Edit(string title, LspRange range, string text) =>
        new(title, new(new Dictionary<string, IReadOnlyList<LspTextEdit>> { [doc.Uri] = [new(range, text)] }));
}
