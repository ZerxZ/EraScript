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
        var defaults = new List<ConfigEntry>(inheritedDefaults);
        foreach (var declaration in file.Declarations)
        {
            if (declaration is DefaultsDecl d) EraConfigValues.AppendDefaults(defaults, d);
            if (declaration is not ConfigDecl cfg || !catalog.TryGetDescriptor(cfg.Kind, out var descriptor) ||
                !descriptor.Fields.Values.Any(HasRules)) continue;
            bool incomplete = cfg.Entries.Any(e => e.Key == "extends") &&
                (cfg.Key is null || bases?.ContainsKey((cfg.Kind.ToLowerInvariant(), cfg.Key)) != true);
            Check(cfg, descriptor, EraConfigValues.Merge(cfg, defaults, bases), report, incomplete);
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
        f.Required || f.Length.HasValue || f.Range.HasValue || f.ElementRange.HasValue;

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
                if (field.ElementRange is { } bounds)
                    foreach (var item in items)
                        if (!item.IsSpread) CheckRange(item.Expression, bounds);
            }
            else if (value is ObjectLiteralExpr obj)
            {
                if (!obj.Entries.Any(e => e.IsSpread)) count = obj.Entries.Count;
                if (field.ElementRange is { } bounds)
                    foreach (var pair in obj.Entries)
                        if (!pair.IsSpread) CheckRange(pair.Value, bounds);
            }
            else if (value is StringLiteralExpr text) count = text.Value.Length;
            if (field.Length is { } length && count is int n && (n < length.Min || n > length.Max))
                Error($"长度应为 [{length.Min}, {length.Max}]，实际为 {n}", value.Span);
        }
    }
}
