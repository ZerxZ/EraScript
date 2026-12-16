using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Configuration;

internal readonly record struct ConfigEntityKey(string Kind, string Name);

/// <summary>一份配置文本可以独立计算的索引项。跨文件的覆盖顺序与引用可见性由项目索引决定。</summary>
internal sealed class ConfigFileIndex
{
    internal sealed record Entity(ErcEntityInfo Info, IReadOnlyList<ConfigEntry> Entries, EraType? FlagType);
    internal sealed record Occurrence(ConfigEntityKey Key, LspLocation Location, bool Declaration, bool RequiresTypedKind);

    private readonly List<Entity> _entities = [];
    private readonly List<Occurrence> _occurrences = [];
    private HashSet<string>? _referenceKinds;

    public HostTypeCatalog Catalog { get; }
    public EraScriptFile? Ast { get; }
    public string[] InferredKinds { get; }
    public IReadOnlyList<Entity> Entities => _entities;
    public IReadOnlyList<Occurrence> Occurrences => _occurrences;

    // 空目录可能允许任意键，因此新增的第一个实体也会影响引用同类其他键的诊断。
    internal bool ReferencesAny(HashSet<string> kinds) => _referenceKinds?.Overlaps(kinds) == true;

    public ConfigFileIndex(string path, string source, HostTypeCatalog catalog, bool inferKinds)
    {
        Catalog = catalog;
        HashSet<string>? inferred = null;
        IReadOnlySet<string>? ResolveKinds(IReadOnlyList<EraDecl> declarations) =>
            inferred = ConfigKindInference.Find(declarations, catalog);

        // 显式宿主目录和清单要求严格校验块名。
        var (ast, _) = EraParser.ParseEraCode(source, path, EraFileKind.Config,
            customConfigKinds: catalog.CustomConfigKinds,
            customConfigKindAliases: catalog.CustomConfigKindAliases,
            configDesugarCatalog: catalog.ConfigDesugarCatalog,
            resolveConfigKinds: inferKinds ? ResolveKinds : null);
        Ast = ast;
        InferredKinds = inferred?.ToArray() ?? [];
        if (ast is not null) Index(ast, source);
    }

    private void Index(EraScriptFile ast, string source)
    {
        string[]? lines = null;
        foreach (var decl in ast.Declarations)
        {
            if (decl is DefaultsDecl defaults) AddReferences(defaults.TargetKind, defaults.Entries);
            if (decl is not ConfigDecl cfg) continue;
            AddReferences(cfg.Kind, cfg.Entries);
            if (string.IsNullOrWhiteSpace(cfg.Key)) continue;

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

            var flagType = cfg.Kind == "flag" ? HostTypeCatalog.ParseFlagDefinitionFromConfig(cfg).ValueType : null;
            var talent = cfg.Kind == "talent" ? HostTypeCatalog.ParseTalentDefinitionFromConfig(cfg) : null;
            var info = new ErcEntityInfo(cfg.Kind, cfg.Key, ast.FilePath, cfg.Span, displayName, desc, meta, talent);
            _entities.Add(new(info, cfg.Entries, flagType));

            lines ??= EraLspWorkspace.SplitLines(source);
            if (cfg.KeySpan is { } span) AddOccurrence(new(cfg.Kind, cfg.Key), span, lines, declaration: true, requiresTypedKind: true);
            foreach (var entry in cfg.Entries)
            {
                if (entry is { Key: "extends", Value: StringLiteralExpr parent })
                    AddOccurrence(new(cfg.Kind, parent.Value), parent.Span, lines, declaration: false, requiresTypedKind: true);
            }
        }
        void AddReferences(string? kind, IReadOnlyList<ConfigEntry> entries)
        {
            if (!Catalog.ConfigDesugarCatalog.TryGetDescriptor(kind, out var descriptor)) return;
            foreach (var use in EraConfigReferences.InSource(descriptor, entries))
            {
                lines ??= EraLspWorkspace.SplitLines(source);
                var target = ConfigScope.CanonicalKind(Catalog, use.Target.Kind);
                (_referenceKinds ??= new(StringComparer.OrdinalIgnoreCase)).Add(target);
                AddOccurrence(new(target, use.Key), use.Span, lines, declaration: false);
            }
        }
    }

    private void AddOccurrence(ConfigEntityKey key, SourceSpan span, string[] lines, bool declaration, bool requiresTypedKind = false)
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
        _occurrences.Add(new(key, location, declaration, requiresTypedKind));
    }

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
