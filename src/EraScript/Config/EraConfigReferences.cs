using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Config;

/// <summary>校验只读取最终生效的值。编辑器定位则保留被覆盖和移除的源码引用。</summary>
internal sealed class EraConfigReferences(HostTypeCatalog catalog, Func<string, IReadOnlySet<string>> keys)
{
    internal readonly record struct Use(EraConfigReference Target, string Key, SourceSpan Span);
    private readonly Dictionary<string, IReadOnlySet<string>> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<(string Kind, SourceSpan Span)> _reported = [];

    internal IEnumerable<EraDiagnostic> Validate(EraScriptFile file, IEnumerable<ConfigEntry> defaults,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? bases)
    {
        var configs = EraConfigValues.EffectiveConfigs(file, catalog.ConfigDesugarCatalog, defaults, bases,
            static f => f.KeyReference != null || f.ValueReference != null);
        foreach (var (entity, descriptor, fields) in configs)
        foreach (var (name, value) in fields)
        {
            if (!descriptor.Fields.TryGetValue(name, out var field)) continue;
            foreach (var use in Read(field, value, effective: true))
            {
                string kind = catalog.CustomConfigKindAliases.GetValueOrDefault(use.Target.Kind, use.Target.Kind);
                if (!_keys.TryGetValue(kind, out var known)) _keys[kind] = known = keys(kind.ToLowerInvariant());
                if (known.Contains(use.Key) || known.Count == 0 && use.Target.AllowEmptyCatalog) continue;
                // 一条默认值或基类引用可能被多个实体继承，错误归到书写它的位置。
                if (!_reported.Add((kind, use.Span))) continue;
                yield return new EraDiagnostic("ERA229", DiagnosticSeverity.Error,
                    $"配置字段 '{entity.Kind}.{field.Name}' 引用了未声明的 {kind}(\"{use.Key}\")。", use.Span);
            }
        }
    }

    internal static IEnumerable<Use> InSource(EraConfigKindDescriptor descriptor, IReadOnlyList<ConfigEntry> entries)
    {
        foreach (var entry in entries)
        {
            bool remove = entry.Key.StartsWith("remove_", StringComparison.Ordinal);
            string name = remove ? entry.Key[7..] : entry.Key.StartsWith("add_", StringComparison.Ordinal)
                ? entry.Key[4..] : entry.Key;
            if (!descriptor.Fields.TryGetValue(name, out var field)) continue;
            foreach (var use in Read(field, entry.Value, effective: false, remove)) yield return use;
        }
    }

    private static IEnumerable<Use> Read(EraConfigFieldDescriptor field, EraExpr value, bool effective, bool remove = false)
    {
        if (field.KeyReference == null && field.ValueReference == null) yield break;
        switch (value)
        {
            case StringLiteralExpr scalar when field.ValueReference is { } target:
                yield return new(target, scalar.Value, scalar.Span);
                break;
            case ArrayLiteralExpr array:
                var reference = field.IsMap && (remove || field.IsArray) ? field.KeyReference : field.ValueReference;
                if (reference == null) yield break;
                var items = new List<ArrayElement>();
                EraConfigValues.FlattenArrayElements(items, array);
                foreach (var item in items)
                    if (item is { IsSpread: false, Expression: StringLiteralExpr text })
                        yield return new(reference, text.Value, text.Span);
                break;
            case ObjectLiteralExpr map:
                var pairs = effective ? EraConfigValues.DeduplicateObjectEntries(map.Entries) : map.Entries;
                foreach (var pair in pairs)
                {
                    if (pair.IsSpread) continue;
                    if (field.KeyReference is { } key && pair.Key != null)
                        yield return new(key, pair.Key, pair.KeySpan ?? pair.Span);
                    if (field.ValueReference is { } element && pair.Value is StringLiteralExpr literal)
                        yield return new(element, literal.Value, literal.Span);
                }
                break;
        }
    }
}
