using System.Collections.ObjectModel;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>从工作区配置 AST 建立按类型分组的实体索引。构建完毕后才发布给查询。</summary>
internal sealed class ConfigEntityIndex
{
    internal readonly record struct Key(string Kind, string Name);
    private sealed record Occurrence(Key Key, LspLocation Location, bool Declaration);

    private readonly Dictionary<string, Dictionary<string, ErcEntityInfo>> _entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Occurrence>> _byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Key, List<Occurrence>> _byKey = [];
    private readonly Dictionary<string, IReadOnlyList<ConfigEntry>> _characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _flagTypes = new(StringComparer.Ordinal);

    internal EraType? FlagType(string key) => _flagTypes.GetValueOrDefault(key);

    internal void RegisterSymbols(HostTypeCatalog catalog)
    {
        if (catalog.NamedTypes.TryGetValue("Chara", out var character))
        {
            foreach (var (name, entries) in _characters)
                catalog.RegisterGlobal(name, catalog.BuildCharacterTypeWithExpressions(name, character, entries));
        }

        foreach (var info in OfKind("talent").Values)
            if (info.TalentDefinition is { } talent) catalog.RegisterTalent(talent);
    }

    internal IReadOnlyDictionary<string, ErcEntityInfo> OfKind(string kind) =>
        _entities.TryGetValue(kind, out var entities) ? entities : ReadOnlyDictionary<string, ErcEntityInfo>.Empty;

    internal void Add(EraScriptFile ast, string source, HostTypeCatalog? catalog)
    {
        string[]? lines = null;
        foreach (var decl in ast.Declarations)
        {
            if (decl is not ConfigDecl cfg || string.IsNullOrWhiteSpace(cfg.Key)) continue;

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            string? displayName = null;
            string? desc = null;

            foreach (var entry in cfg.Entries)
            {
                string valStr = FormatExprSummary(entry.Value);
                meta[entry.Key] = valStr;
                if (entry.Key == "name" && entry.Value is StringLiteralExpr ns) displayName = ns.Value;
                if (entry.Key is "desc" or "bio" && entry.Value is StringLiteralExpr ds) desc = ds.Value;
            }

            if (!_entities.TryGetValue(cfg.Kind, out var entries))
                _entities[cfg.Kind] = entries = new(StringComparer.Ordinal);
            if (cfg.Kind == "chara") _characters[cfg.Key] = cfg.Entries;
            if (cfg.Kind == "flag") _flagTypes[cfg.Key] = HostTypeCatalog.ParseFlagDefinitionFromConfig(cfg).ValueType;
            var talent = cfg.Kind == "talent" ? HostTypeCatalog.ParseTalentDefinitionFromConfig(cfg) : null;
            entries[cfg.Key] = new(cfg.Kind, cfg.Key, ast.FilePath, cfg.Span, displayName, desc, meta, talent);

            // 内置角色等符号还可以直接出现在脚本和口上。宿主扩展只索引可确定类型的声明和继承。
            if (catalog?.CustomConfigKinds.Contains(cfg.Kind) != true) continue;
            lines ??= EraLspWorkspace.SplitLines(source);
            if (cfg.KeySpan is { } span) AddOccurrence(new(cfg.Kind, cfg.Key), span, lines, declaration: true);
            foreach (var entry in cfg.Entries)
            {
                if (entry is { Key: "extends", Value: StringLiteralExpr parent })
                    AddOccurrence(new(cfg.Kind, parent.Value), parent.Span, lines, declaration: false);
            }
        }
    }

    private void AddOccurrence(Key key, SourceSpan span, string[] lines, bool declaration)
    {
        int line = span.Line - 1;
        int column = span.Column - 1;
        if ((uint)line >= lines.Length || (uint)column >= lines[line].Length) return;
        int end = column + span.Length;
        if (lines[line][column] is '"' or '\'')
        {
            column++;
            end--;
        }

        if (end <= column || end > lines[line].Length) return;
        var range = new LspRange(new(line, column), new(line, end));
        var location = new LspLocation(EraLspWorkspace.FilePathToUri(span.FilePath), range);
        var occurrence = new Occurrence(key, location, declaration);
        if (!_byFile.TryGetValue(span.FilePath, out var file)) _byFile[span.FilePath] = file = [];
        if (!_byKey.TryGetValue(key, out var references)) _byKey[key] = references = [];
        file.Add(occurrence);
        references.Add(occurrence);
    }

    internal Key? At(string filePath, LspPosition position)
    {
        if (!_byFile.TryGetValue(filePath, out var occurrences)) return null;
        foreach (var occurrence in occurrences)
        {
            var range = occurrence.Location.Range;
            if (range.Start.Line == position.Line && position.Character >= range.Start.Character &&
                position.Character <= range.End.Character) return occurrence.Key;
        }

        return null;
    }

    internal LspLocation? Definition(Key key) =>
        _byKey.GetValueOrDefault(key)?.LastOrDefault(o => o.Declaration)?.Location;

    internal IReadOnlyList<LspLocation> References(Key key, bool includeDeclaration) =>
        _byKey.TryGetValue(key, out var occurrences)
            ? occurrences.Where(o => includeDeclaration || !o.Declaration).Select(o => o.Location).ToArray() : [];

    private static string FormatExprSummary(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => s.Value,
        IntLiteralExpr i => i.Value.ToString(),
        FloatLiteralExpr f => f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        BoolLiteralExpr b => b.Value ? "true" : "false",
        UnaryExpr { Operator: "-", Operand: IntLiteralExpr i } => (-i.Value).ToString(),
        ArrayLiteralExpr arr => "[" + string.Join(", ", arr.Elements.Select(e => FormatExprSummary(e.Expression))) + "]",
        ObjectLiteralExpr obj => "{ " + string.Join(", ", obj.Entries.Where(e => e.Key is not null).Select(e => $"{e.Key}: {FormatExprSummary(e.Value)}")) + " }",
        _ => "...",
    };
}
