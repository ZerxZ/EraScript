using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Config;

/// <summary>工作台和单文件编译共用的实体索引。只展开实体自己的字段，文件默认值由调用方应用一次。</summary>
internal sealed class EraConfigInheritance
{
    private readonly Dictionary<(string Kind, string Key), ConfigDecl> _entities = [];
    internal Dictionary<(string Kind, string Key), IReadOnlyList<string>> BaseTags { get; } = [];

    public void Add(ConfigDecl declaration)
    {
        if (!string.IsNullOrWhiteSpace(declaration.Key))
            _entities.TryAdd((declaration.Kind.ToLowerInvariant(), declaration.Key), declaration);
    }

    public Dictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>> Resolve(
        Action<EraDiagnostic> report, bool requireKnownBase, Action<string, string>? onDependency = null)
    {
        var resolved = new Dictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>();
        BaseTags.Clear();
        foreach (var (target, declaration) in _entities)
        {
            var parent = Parent(declaration);
            if (parent is null) continue;
            var visited = new HashSet<(string Kind, string Key)> { target };
            var ancestors = new Stack<ConfigDecl>();
            while (parent?.Value is StringLiteralExpr key)
            {
                var id = (target.Kind, key.Value);
                if (!visited.Add(id))
                {
                    report(new EraDiagnostic("ERA229", DiagnosticSeverity.Error,
                        $"配置实体 {target.Kind}(\"{target.Key}\") 检测到循环继承 extends(\"{key.Value}\")。", parent.Span));
                    break;
                }

                if (!_entities.TryGetValue(id, out var ancestor))
                {
                    // 单文件分析（包括 LSP）看不到其他文件，悬空引用留给完整工作台判断。
                    if (requireKnownBase)
                        report(new EraDiagnostic("ERA229", DiagnosticSeverity.Error,
                            $"配置实体 {target.Kind}(\"{target.Key}\") 继承了不存在的基类 {target.Kind}(\"{key.Value}\")。", parent.Span));
                    break;
                }
                if (ancestors.Count == 0) onDependency?.Invoke(ancestor.Span.FilePath, declaration.Span.FilePath);
                ancestors.Push(ancestor);
                parent = Parent(ancestor);
            }

            var entries = new List<ConfigEntry>();
            var inheritedTags = ancestors.SelectMany(a => a.EventTags).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (inheritedTags.Length > 0) BaseTags[target] = inheritedTags;
            foreach (var ancestor in ancestors)
                foreach (var entry in ancestor.Entries)
                    if (entry.Key != "extends") entries.Add(entry);
            if (entries.Count > 0 || parent is null) resolved.Add(target, entries);
        }

        return resolved;
    }

    private static ConfigEntry? Parent(ConfigDecl cfg) =>
        cfg.Entries.LastOrDefault(e => e.Key == "extends" && e.Value is StringLiteralExpr);

    public IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? ResolveFile(
        EraScriptFile file, Action<EraDiagnostic> report)
    {
        if (file.FileKind != EraFileKind.Config ||
            !file.Declarations.Any(d => d is ConfigDecl cfg && Parent(cfg) is not null)) return null;

        foreach (var declaration in file.Declarations.OfType<ConfigDecl>()) Add(declaration);
        return Resolve(report, requireKnownBase: false);
    }
}
