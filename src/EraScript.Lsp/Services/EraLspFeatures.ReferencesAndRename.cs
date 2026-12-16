using static EraScript.Lsp.Services.Scripting.ScriptSyntax;
using EraScript.Ast;
using EraScript.Formatting;
using EraScript.Lexing;
using EraScript.Lsp.Services.Kojo;
using EraScript.Lsp.Protocol;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    // =========================================================================
    // 9. Document Formatting / Find References / Rename Symbol
    // =========================================================================

    public IReadOnlyList<LspTextEdit> FormatDocument(AnalyzedDocument doc, int tabSize = 4)
    {
        string formatted = EraFormatter.Format(doc.Text, doc.FileKind, tabSize);
        if (string.Equals(formatted, doc.Text, StringComparison.Ordinal))
        {
            return [];
        }

        int lastLine = Math.Max(0, doc.Lines.Length - 1);
        int lastChar = doc.Lines.Length > 0 ? doc.Lines[^1].Length : 0;
        var fullRange = new LspRange(new LspPosition(0, 0), new LspPosition(lastLine, lastChar));
        return [new LspTextEdit(fullRange, formatted)];
    }

    public IReadOnlyList<LspLocation> GetReferences(AnalyzedDocument doc, LspPosition pos, bool includeDeclaration = true) =>
        GetReferences(doc, pos, includeDeclaration, CancellationToken.None);

    public IReadOnlyList<LspLocation> GetReferences(AnalyzedDocument doc, LspPosition pos, bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var matches = FindReferences(doc, pos, includeDeclaration, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return matches;
    }

    private IReadOnlyList<LspLocation> FindReferences(AnalyzedDocument doc, LspPosition pos, bool includeDeclaration,
        CancellationToken cancellationToken)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return [];

        if (KojoTextSymbols.At(doc, pos) is { } textKey)
            return KojoTextSymbols.Occurrences(doc.CompileResult.Ast, doc.Lines)
                .Where(item => item.Key == textKey.Key && (includeDeclaration || !item.Declaration))
                .Select(item => new LspLocation(doc.Uri, item.Range)).ToArray();

        if (KojoLabelSymbols.At(doc, pos) is { } label)
            return doc.CompileResult.Ast!.KojoLabels
                .Where(site => site.SectionLine == label.SectionLine && site.Name == label.Name && (includeDeclaration || !site.Declaration))
                .Select(site => new LspLocation(doc.Uri, KojoLabelSymbols.Range(site, doc.Lines))).ToArray();

        if (KojoSymbols.AliasAt(doc, pos) is { } alias)
            return doc.CompileResult.Ast!.KojoAliases
                .Where(s => s.Name == alias.Name && (includeDeclaration || !s.Declaration))
                .Select(s => new LspLocation(doc.Uri, KojoSymbols.AliasRange(s))).ToArray();

        if (KojoSectionSymbols.At(doc, pos) is { } site)
            return _sections.Resolve(doc, site) is { } binding ? _sections.References(binding, includeDeclaration, cancellationToken) : [];

        var selectedLocal = KojoLocalSymbols.At(doc, pos);
        if (selectedLocal is { IsStoryState: true } state)
            return StoryChapters(doc, state.Name, cancellationToken).SelectMany(chapter =>
                KojoLocalSymbols.Occurrences(chapter.Ast, chapter.Lines, doc.Catalog.KojoCatalog, state.Name)
                    .Where(hit => hit.Local.IsStoryState &&
                        (includeDeclaration || hit.Range != KojoLocalSymbols.Declaration(hit.Local)))
                    .Select(hit => new LspLocation(chapter.Uri, hit.Range))).ToArray();

        if (selectedLocal is { } local)
            return KojoLocalSymbols.Occurrences(doc.CompileResult.Ast, doc.Lines, doc.Catalog.KojoCatalog, local.Name)
                .Where(hit => hit.Local == local && (includeDeclaration || hit.Range != KojoLocalSymbols.Declaration(local)))
                .Select(hit => new LspLocation(doc.Uri, hit.Range)).ToArray();

        var entities = _workspace.Entities;
        var selected = entities.At(doc.FilePath, pos);
        if (selected is { } key && doc.Catalog.CustomConfigKinds.Contains(key.Kind))
            return entities.References(key, includeDeclaration);

        string? symbol = null;
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal) && !string.IsNullOrWhiteSpace(strVal))
        {
            symbol = strVal;
        }
        else if (TryGetWordRangeAt(line, pos.Character, out string word, out _, out _))
        {
            symbol = word;
        }

        if (string.IsNullOrWhiteSpace(symbol) || EraLexer.KeywordKinds.ContainsKey(symbol))
        {
            return [];
        }

        var defLoc = !includeDeclaration ? GetDefinition(doc, pos) : null;
        var results = new List<LspLocation>();
        var candidatePaths = new HashSet<string>(_workspace.ReferenceCandidates(symbol, cancellationToken), StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(doc.FilePath),
        };

        foreach (string path in candidatePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? text = _workspace.GetDocumentText(path);
            if (string.IsNullOrEmpty(text)) continue;

            string uri = EraLspWorkspace.FilePathToUri(path);
            var kind = EraFileKindExtensions.FromFilePath(path);
            var occurrences = CollectSymbolOccurrences(text, path, kind, symbol, cancellationToken);
            if (occurrences.Count == 0) continue;
            if (kind == EraFileKind.Kojo)
            {
                var ast = _workspace.GetParsedAst(path);
                var lines = EraLspWorkspace.SplitLines(text);
                var reserved = KojoTextSymbols.Occurrences(ast, lines).Select(item => item.Range)
                    .Concat((ast?.KojoLabels ?? []).Select(site => KojoLabelSymbols.Range(site, lines)))
                    .Concat((ast?.KojoSections ?? []).Select(KojoSectionSymbols.Range))
                    .Concat((ast?.KojoAliases ?? []).Select(KojoSymbols.AliasRange))
                    .Concat(KojoLocalSymbols.Occurrences(ast, lines, doc.Catalog.KojoCatalog, symbol).Select(hit => hit.Range)).ToArray();
                occurrences.RemoveAll(range => reserved.Any(item => item.Start.Line == range.Start.Line &&
                    item.Start.Character <= range.Start.Character && item.End.Character >= range.End.Character));
            }
            foreach (var range in occurrences)
            {
                // 自定义配置键只参与本类型的引用查询，避免反向重命名同名脚本变量时覆盖它。
                if (kind == EraFileKind.Config)
                {
                    var occurrence = entities.At(path, range.Start);
                    if (selected.HasValue && occurrence != selected) continue;
                    if (occurrence is { } hit && doc.Catalog.CustomConfigKinds.Contains(hit.Kind)) continue;
                }
                if (defLoc is not null &&
                    string.Equals(defLoc.Uri, uri, StringComparison.OrdinalIgnoreCase) &&
                    defLoc.Range.Start.Line == range.Start.Line &&
                    defLoc.Range.Start.Character == range.Start.Character)
                {
                    continue;
                }

                results.Add(new LspLocation(uri, range));
            }
        }

        return results;
    }

    private IEnumerable<(string Uri, EraScriptFile Ast, string[] Lines)> StoryChapters(
        AnalyzedDocument doc, string name, CancellationToken cancellationToken, string? replacement = null)
    {
        yield return (doc.Uri, doc.CompileResult.Ast!, doc.Lines);
        foreach (var path in _workspace.ReferenceCandidates(name, cancellationToken, replacement))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!path.EndsWith(".erk", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, doc.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            if (_workspace.GetDocumentText(path) is not { } text || !text.Contains(name, StringComparison.Ordinal) &&
                (replacement == null || !text.Contains(replacement, StringComparison.Ordinal))) continue;
            if (_workspace.GetParsedAst(path) is { } ast &&
                ast.KojoLocals.Any(v => v.IsStoryState && (v.Name == name || v.Name == replacement)))
                yield return (EraLspWorkspace.FilePathToUri(path), ast, EraLspWorkspace.SplitLines(text));
        }
    }

    public LspWorkspaceEdit? RenameSymbol(AnalyzedDocument doc, LspPosition pos, string newName) =>
        RenameSymbol(doc, pos, newName, CancellationToken.None);

    public LspWorkspaceEdit? RenameSymbol(AnalyzedDocument doc, LspPosition pos, string newName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long revision = _workspace.Revision;
        if (_workspace.GetDocumentText(doc.FilePath) != doc.Text) return null;
        if (KojoTextSymbols.At(doc, pos) is { } textKey)
        {
            if (!KojoTextSymbols.CanRename(doc, textKey.Key, newName)) return null;
        }
        else if (!IsValidIdentifier(newName) || EraLexer.KeywordKinds.ContainsKey(newName)) return null;
        if (KojoSymbols.AliasAt(doc, pos) != null && (newName == "self" || _workspace.Characters.ContainsKey(newName) ||
            doc.CompileResult.Ast!.KojoSpeakerAliases.Any(kv => kv.Key == newName || kv.Value == newName))) return null;
        if (KojoSectionSymbols.At(doc, pos) is { } site &&
            (_sections.Resolve(doc, site) is not { } binding || !_sections.CanRename(binding, newName, cancellationToken))) return null;
        if (KojoLabelSymbols.At(doc, pos) is { } label && label.Name != newName &&
            KojoLabelSymbols.Declarations(doc, pos.Line).Any(site => site.Name == newName)) return null;

        if (KojoLocalSymbols.At(doc, pos) is { } local)
        {
            if (local.IsStoryState)
            {
                foreach (var (_, ast, _) in StoryChapters(doc, local.Name, cancellationToken, newName))
                {
                    // 只有新名称的章节也必须检查，否则会把两条路线的存档键合并。
                    var state = ast.KojoLocals.FirstOrDefault(v => v.IsStoryState && v.Name == local.Name);
                    if (state == null || !KojoLocalSymbols.CanRename(ast, state, newName)) return null;
                }
            }
            else if (!KojoLocalSymbols.CanRename(doc.CompileResult.Ast!, local, newName)) return null;
        }
        var locations = GetReferences(doc, pos, includeDeclaration: true, cancellationToken);
        if (locations.Count == 0) return null;

        var changes = new Dictionary<string, IReadOnlyList<LspTextEdit>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in locations.GroupBy(l => l.Uri, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edits = group
                .OrderByDescending(l => l.Range.Start.Line)
                .ThenByDescending(l => l.Range.Start.Character)
                .Select(l => new LspTextEdit(l.Range, newName))
                .ToArray();
            changes[group.Key] = edits;
        }

        // 重命名的冲突检查和编辑范围必须来自同一版本。
        cancellationToken.ThrowIfCancellationRequested();
        return revision == _workspace.Revision ? new LspWorkspaceEdit(changes) : null;
    }

    private static List<LspRange> CollectSymbolOccurrences(string text, string filePath, EraFileKind kind, string target,
        CancellationToken cancellationToken)
    {
        var ranges = new List<LspRange>();
        if (kind is EraFileKind.Script or EraFileKind.Config)
        {
            var (tokens, _) = EraLexer.Tokenize(text, filePath);
            foreach (var tok in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tok.Kind == EraTokenKind.Identifier && string.Equals(tok.Text, target, StringComparison.Ordinal))
                {
                    int ln = Math.Max(0, tok.Span.Line - 1);
                    int col = Math.Max(0, tok.Span.Column - 1);
                    ranges.Add(new LspRange(new LspPosition(ln, col), new LspPosition(ln, col + tok.Span.Length)));
                }
                else if (kind == EraFileKind.Config &&
                         tok.Kind == EraTokenKind.StringLiteral &&
                         string.Equals(tok.Text, target, StringComparison.Ordinal))
                {
                    // .erc 中的实体键字面量（如 chara("aria") / add_talents("barista_ace")）：仅替换引号内部内容
                    int ln = Math.Max(0, tok.Span.Line - 1);
                    int col = Math.Max(0, tok.Span.Column); // 跳过起始引号（1-based Column -> 0-based col+1 == Span.Column）
                    ranges.Add(new LspRange(new LspPosition(ln, col), new LspPosition(ln, col + target.Length)));
                }
            }

            return ranges;
        }

        // .erk 口上文件：扫描非注释行中的标识符词边界（覆盖说话人、表情、@KOJO 段名、@CALL/@JUMP 与表达式标识符）
        string[] lines = EraLspWorkspace.SplitLines(text);
        for (int ln = 0; ln < lines.Length; ln++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string raw = lines[ln];
            string trimmed = raw.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            int idx = 0;
            while ((idx = raw.IndexOf(target, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || !LspReferenceIndex.IsWordCharacter(raw[idx - 1]);
                int end = idx + target.Length;
                bool rightOk = end >= raw.Length || !LspReferenceIndex.IsWordCharacter(raw[end]);
                if (leftOk && rightOk)
                {
                    ranges.Add(new LspRange(new LspPosition(ln, idx), new LspPosition(ln, end)));
                }

                idx = end;
            }
        }

        return ranges;
    }

    private static bool IsValidIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (!(s[0] == '_' || char.IsLetter(s[0]))) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!(s[i] == '_' || char.IsLetterOrDigit(s[i]))) return false;
        }

        return true;
    }
}
