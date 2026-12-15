using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Config;

/// <summary>按合并结果检查声明式约束。计算表达式留给宿主求值。</summary>
public static class EraConfigValidation
{
    internal static void ValidateFile(EraScriptFile file, EraConfigDesugarCatalog catalog,
        IEnumerable<ConfigEntry> inheritedDefaults,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? bases,
        Action<EraDiagnostic> report)
    {
        foreach (var (cfg, descriptor, fields) in EraConfigValues.EffectiveConfigs(file, catalog, inheritedDefaults, bases, HasRules))
        {
            bool incomplete = cfg.Entries.Any(e => e.Key == "extends") &&
                (cfg.Key is null || bases?.ContainsKey((cfg.Kind.ToLowerInvariant(), cfg.Key)) != true);
            Check(cfg, descriptor, fields, report, incomplete);
        }
    }

    /// <summary>直接读取 AST 时，依次传入已解析的默认项与祖先字段。</summary>
    public static IReadOnlyList<EraDiagnostic> Validate(ConfigDecl cfg, EraConfigKindDescriptor descriptor,
        IEnumerable<ConfigEntry>? inherited = null)
    {
        var result = new List<EraDiagnostic>();
        Check(cfg, descriptor, EraConfigValues.Merge(cfg, inherited ?? [], null), result.Add, false);
        return result;
    }

    private static bool HasRules(EraConfigFieldDescriptor f) =>
        f.Required || f.Length.HasValue || f.Range.HasValue || f.ElementRange.HasValue || f.AllowedValues.Count > 0;

    private static void Check(ConfigDecl cfg, EraConfigKindDescriptor descriptor, Dictionary<string, EraExpr> merged,
        Action<EraDiagnostic> report, bool incomplete)
    {
        foreach (var (name, field) in descriptor.Fields)
        {
            if (name != field.Name || !HasRules(field)) continue;
            void Error(string message, SourceSpan span) => report(new EraDiagnostic("ERA222", DiagnosticSeverity.Error,
                $"配置字段 '{cfg.Kind}.{name}' {message}。", span));

            if (!merged.TryGetValue(name, out var value) || value is NullLiteralExpr)
            {
                if (field.Required && !incomplete) Error("为必填项", value?.Span ?? cfg.Span);
                continue;
            }

            void CheckOption(EraExpr expr)
            {
                if (field.AllowedValues.Count == 0 || expr is not StringLiteralExpr literal) return;
                var comparer = field.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (field.AllowedValues.Contains(literal.Value, comparer)) return;
                Error($"仅允许 {string.Join(" / ", field.AllowedValues)}", expr.Span);
            }

            void CheckRange(EraExpr expr, (long Min, long Max) bounds)
            {
                bool invalid = EraConfigAstReader.TryReadLong(expr, out long i)
                    ? i < bounds.Min || i > bounds.Max
                    : EraConfigAstReader.TryReadDouble(expr, out double d) && (d < bounds.Min || d > bounds.Max);
                if (invalid) Error($"超出范围 [{bounds.Min}, {bounds.Max}]", expr.Span);
            }
            if (field.Range is { } range) CheckRange(value, range);
            int? count = null;
            if (value is ArrayLiteralExpr array)
            {
                var items = new List<ArrayElement>();
                EraConfigValues.FlattenArrayElements(items, array);
                if (!items.Any(e => e.IsSpread)) count = items.Count;
                foreach (var item in items)
                {
                    if (item.IsSpread) continue;
                    CheckOption(item.Expression);
                    if (field.ElementRange is { } bounds) CheckRange(item.Expression, bounds);
                }
            }
            else if (value is ObjectLiteralExpr obj)
            {
                var entries = EraConfigValues.DeduplicateObjectEntries(obj.Entries);
                if (!entries.Any(e => e.IsSpread)) count = entries.Count;
                foreach (var pair in entries)
                {
                    if (pair.IsSpread) continue;
                    CheckOption(pair.Value);
                    if (field.ElementRange is { } bounds) CheckRange(pair.Value, bounds);
                }
            }
            else
            {
                CheckOption(value);
                if (value is StringLiteralExpr text) count = text.Value.Length;
            }
            if (field.Length is { } length && count is int n && (n < length.Min || n > length.Max))
                Error($"长度应为 [{length.Min}, {length.Max}]，实际为 {n}", value.Span);
        }
    }
}
