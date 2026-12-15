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

    public IReadOnlyList<LspLocation> GetReferences(AnalyzedDocument doc, LspPosition pos, bool includeDeclaration = true)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return [];

        if (KojoTextSymbols.At(doc, pos) is { } textKey)
            return KojoTextSymbols.Occurrences(doc.CompileResult.Ast, doc.Lines)
                .Where(item => item.Key == textKey.Key && (includeDeclaration || !item.Declaration))
                .Select(item => new LspLocation(doc.Uri, item.Range)).ToArray();

        var entities = _workspace.Entities;
        if (entities.At(doc.FilePath, pos) is { } key) return entities.References(key, includeDeclaration);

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
        var candidatePaths = new HashSet<string>(_workspace.GetAllEraDocumentPaths(), StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(doc.FilePath),
        };

        foreach (string path in candidatePaths)
        {
            string? text = _workspace.GetDocumentText(path);
            if (string.IsNullOrEmpty(text)) continue;

            string uri = EraLspWorkspace.FilePathToUri(path);
            var kind = EraFileKindExtensions.FromFilePath(path);
            var occurrences = CollectSymbolOccurrences(text, path, kind, symbol);
            if (occurrences.Count == 0) continue;
            if (kind == EraFileKind.Kojo)
            {
                var keys = KojoTextSymbols.Occurrences(_workspace.GetParsedAst(path), EraLspWorkspace.SplitLines(text)).ToArray();
                occurrences.RemoveAll(range => keys.Any(item => item.Range.Start.Line == range.Start.Line &&
                    item.Range.Start.Character <= range.Start.Character && item.Range.End.Character >= range.End.Character));
            }
            foreach (var range in occurrences)
            {
                // 自定义配置键只参与本类型的引用查询，避免反向重命名同名脚本变量时覆盖它。
                if (kind == EraFileKind.Config && entities.At(path, range.Start) is not null) continue;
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

    public LspWorkspaceEdit? RenameSymbol(AnalyzedDocument doc, LspPosition pos, string newName)
    {
        if (KojoTextSymbols.At(doc, pos) is { } textKey)
        {
            if (!KojoTextSymbols.CanRename(doc, textKey.Key, newName)) return null;
        }
        else if (!IsValidIdentifier(newName) || EraLexer.KeywordKinds.ContainsKey(newName)) return null;

        var locations = GetReferences(doc, pos, includeDeclaration: true);
        if (locations.Count == 0) return null;

        var changes = new Dictionary<string, IReadOnlyList<LspTextEdit>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in locations.GroupBy(l => l.Uri, StringComparer.OrdinalIgnoreCase))
        {
            var edits = group
                .OrderByDescending(l => l.Range.Start.Line)
                .ThenByDescending(l => l.Range.Start.Character)
                .Select(l => new LspTextEdit(l.Range, newName))
                .ToArray();
            changes[group.Key] = edits;
        }

        return new LspWorkspaceEdit(changes);
    }

    private static List<LspRange> CollectSymbolOccurrences(string text, string filePath, EraFileKind kind, string target)
    {
        var ranges = new List<LspRange>();
        if (kind is EraFileKind.Script or EraFileKind.Config)
        {
            var (tokens, _) = EraLexer.Tokenize(text, filePath);
            foreach (var tok in tokens)
            {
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
            string raw = lines[ln];
            string trimmed = raw.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            int idx = 0;
            while ((idx = raw.IndexOf(target, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || !(raw[idx - 1] == '_' || char.IsLetterOrDigit(raw[idx - 1]));
                int end = idx + target.Length;
                bool rightOk = end >= raw.Length || !(raw[end] == '_' || char.IsLetterOrDigit(raw[end]));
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
