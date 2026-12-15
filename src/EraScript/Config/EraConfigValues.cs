using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Config;

/// <summary>编译校验与 Lua 发射共用配置合并规则。</summary>
internal static class EraConfigValues
{
    internal static void AppendDefaults(List<ConfigEntry> target, DefaultsDecl def)
    {
        if (def.ResetInherited) target.Clear();
        foreach (var e in def.Entries)
        {
            target.Add(def.TargetKind is not null && e.TargetKind is null
                ? e with { TargetKind = def.TargetKind }
                : e);
        }
    }

    internal static IEnumerable<(ConfigDecl Entity, EraConfigKindDescriptor Descriptor, Dictionary<string, EraExpr> Fields)>
        EffectiveConfigs(EraScriptFile file, EraConfigDesugarCatalog catalog, IEnumerable<ConfigEntry> inheritedDefaults,
            IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? bases,
            Func<EraConfigFieldDescriptor, bool> needsCheck)
    {
        var defaults = new List<ConfigEntry>(inheritedDefaults);
        foreach (var declaration in file.Declarations)
        {
            if (declaration is DefaultsDecl d) AppendDefaults(defaults, d);
            if (declaration is ConfigDecl cfg && catalog.TryGetDescriptor(cfg.Kind, out var descriptor) &&
                descriptor.Fields.Values.Any(needsCheck))
                yield return (cfg, descriptor, Merge(cfg, defaults, bases));
        }
    }

    internal static Dictionary<string, EraExpr> Merge(ConfigDecl cfg, IEnumerable<ConfigEntry> defaults,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? bases)
    {
        var merged = new Dictionary<string, EraExpr>(StringComparer.Ordinal);
        foreach (var d in defaults)
        {
            if (d.TargetKind is null || string.Equals(d.TargetKind, cfg.Kind, StringComparison.OrdinalIgnoreCase))
            {
                ApplyConfigEntry(merged, d);
            }
        }

        // 若实体声明了 extends("base_key") / inherit("base_key")，先合入已展开的多级基类字段
        if (bases is not null && !string.IsNullOrWhiteSpace(cfg.Key) &&
            bases.TryGetValue((cfg.Kind.ToLowerInvariant(), cfg.Key), out var inheritedEntries))
        {
            foreach (var be in inheritedEntries)
            {
                if (be.Key != "extends") ApplyConfigEntry(merged, be);
            }
        }

        foreach (var e in cfg.Entries)
        {
            if (e.Key != "extends") ApplyConfigEntry(merged, e);
        }

        return merged;
    }

    private static void ApplyConfigEntry(Dictionary<string, EraExpr> merged, ConfigEntry e)
    {
        if (e.Key.StartsWith("add_", StringComparison.Ordinal) && e.Key.Length > 4)
        {
            string baseKey = e.Key[4..];
            if (merged.TryGetValue(baseKey, out var existing))
            {
                if (existing is ObjectLiteralExpr || e.Value is ObjectLiteralExpr)
                {
                    var entries = new List<ObjectEntry>();
                    AppendAsObjectEntries(entries, existing, e.Span);
                    AppendAsObjectEntries(entries, e.Value, e.Span);
                    merged[baseKey] = new ObjectLiteralExpr(DeduplicateObjectEntries(entries), e.Span);
                }
                else
                {
                    // 只注册块名的宿主没有字段类型，首次 set_x(1) 为标量。追加时把该值作为首项。
                    merged[baseKey] = new ArrayLiteralExpr(
                        [new ArrayElement(!EraConfigAstReader.IsScalarLiteral(existing), existing), new ArrayElement(true, e.Value)], e.Span);
                }
            }
            else
            {
                merged[baseKey] = e.Value;
            }

            return;
        }

        if (e.Key.StartsWith("remove_", StringComparison.Ordinal) && e.Key.Length > 7 && e.Value is ArrayLiteralExpr removeArr)
        {
            string baseKey = e.Key[7..];
            if (merged.TryGetValue(baseKey, out var existingVal))
            {
                var toRemove = new HashSet<object>();
                foreach (var el in removeArr.Elements)
                    if (!el.IsSpread && RemovalKey(el.Expression) is { } item) toRemove.Add(item);

                if (existingVal is ArrayLiteralExpr || EraConfigAstReader.IsScalarLiteral(existingVal))
                {
                    var flattened = new List<ArrayElement>();
                    if (existingVal is ArrayLiteralExpr existingArr) FlattenArrayElements(flattened, existingArr);
                    else flattened.Add(new ArrayElement(false, existingVal));
                    flattened.RemoveAll(el => !el.IsSpread && RemovalKey(el.Expression) is { } item && toRemove.Contains(item));
                    merged[baseKey] = new ArrayLiteralExpr(flattened, existingVal.Span);
                    return;
                }

                if (existingVal is ObjectLiteralExpr existingObj)
                {
                    var kept = existingObj.Entries
                        .Where(oe => !(!oe.IsSpread && oe.Key is not null && toRemove.Contains(oe.Key)))
                        .ToArray();
                    merged[baseKey] = new ObjectLiteralExpr(kept, existingObj.Span);
                    return;
                }
            }

            return;
        }

        merged[e.Key] = e.Value;
    }

    private static object? RemovalKey(EraExpr expr)
    {
        if (!EraConfigAstReader.IsScalarLiteral(expr) || !EraConfigAstReader.TryReadScalarObject(expr, out var value)) return null;

        // Lua 中 1 和 1.0 相等。统一使用整数键，避免把不同的 64 位整数舍入为同一个 double。
        return value switch
        {
            int i => (long)i,
            double d when d >= long.MinValue && d < (double)long.MaxValue && d == Math.Truncate(d) => (long)d,
            _ => value,
        };
    }

    internal static void FlattenArrayElements(List<ArrayElement> target, ArrayLiteralExpr arr)
    {
        foreach (var el in arr.Elements)
        {
            if (el.IsSpread && el.Expression is ArrayLiteralExpr inner)
            {
                FlattenArrayElements(target, inner);
            }
            else
            {
                target.Add(el);
            }
        }
    }

    private static void AppendAsObjectEntries(List<ObjectEntry> target, EraExpr expr, SourceSpan span)
    {
        if (expr is ObjectLiteralExpr obj)
        {
            target.AddRange(obj.Entries);
        }
        else if (expr is ArrayLiteralExpr arr)
        {
            foreach (var el in arr.Elements)
            {
                if (el.IsSpread)
                {
                    AppendAsObjectEntries(target, el.Expression, span);
                }
                else if (el.Expression is StringLiteralExpr sv)
                {
                    target.Add(new ObjectEntry(false, sv.Value, new BoolLiteralExpr(true, sv.Span), sv.Span));
                }
            }
        }
        else
        {
            target.Add(new ObjectEntry(true, null, expr, span));
        }
    }

    internal static IReadOnlyList<ObjectEntry> DeduplicateObjectEntries(IReadOnlyList<ObjectEntry> entries)
    {
        var result = new List<ObjectEntry>(entries.Count);
        var keyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!entry.IsSpread && entry.Key is not null)
            {
                if (keyIndex.TryGetValue(entry.Key, out int idx))
                {
                    result[idx] = entry;
                }
                else
                {
                    keyIndex[entry.Key] = result.Count;
                    result.Add(entry);
                }
            }
            else
            {
                result.Add(entry);
            }
        }

        return result;
    }
}
