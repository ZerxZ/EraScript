using EraScript.Ast;
using EraScript.Config;

namespace EraScript.Localization;

/// <summary>提取和回填共用字段路径。仅访问声明中的直接字符串、数组元素和映射值，保留原始语法树。</summary>
public static class EraConfigLocalization
{
    /// <summary>回调收到相对字段路径及原始字面量。返回 null 可只收集文本，不产生新节点。</summary>
    /// <remarks>将 includeConventions 设为 false 时只读取显式标记为可译的字段。</remarks>
    public static ConfigDecl Map(ConfigDecl declaration, EraConfigKindDescriptor? descriptor,
        Func<string, StringLiteralExpr, string?> translate, bool includeConventions = true)
    {
        if (descriptor != null && descriptor.Kind != declaration.Kind && !descriptor.Aliases.Contains(declaration.Kind))
            throw new ArgumentException($"配置 {declaration.Kind} 与描述符 {descriptor.Kind} 不匹配", nameof(descriptor));

        ConfigEntry[]? changed = null;
        for (int i = 0; i < declaration.Entries.Count; i++)
        {
            var entry = declaration.Entries[i];
            var field = descriptor?.Fields.GetValueOrDefault(entry.Key);
            string key = field?.Name ?? entry.Key;
            if (!(field?.Localized ?? (includeConventions && DefaultField(key, entry.Value)))) continue;
            var value = MapValue(key, entry.Value, translate);
            if (ReferenceEquals(value, entry.Value)) continue;
            changed ??= declaration.Entries.ToArray();
            changed[i] = entry with { Value = value };
        }
        return changed == null ? declaration : declaration with { Entries = changed };
    }

    private static bool DefaultField(string key, EraExpr value) => value switch
    {
        StringLiteralExpr => key is "name" or "call_name" or "nickname" or "title" or "bio" or "desc" or "label",
        ObjectLiteralExpr => key == "labels",
        _ => false
    };

    private static EraExpr MapValue(string key, EraExpr value, Func<string, StringLiteralExpr, string?> translate)
    {
        if (value is StringLiteralExpr scalar)
            return Replace(key, scalar);

        if (value is ArrayLiteralExpr array)
        {
            ArrayElement[]? changed = null;
            for (int i = 0; i < array.Elements.Count; i++)
            {
                var item = array.Elements[i];
                if (item.IsSpread || item.Expression is not StringLiteralExpr text) continue;
                var replacement = Replace($"{key}.{i + 1}", text);
                if (ReferenceEquals(replacement, text)) continue;
                changed ??= array.Elements.ToArray();
                changed[i] = item with { Expression = replacement };
            }
            return changed == null ? array : array with { Elements = changed };
        }

        if (value is ObjectLiteralExpr map)
        {
            ObjectEntry[]? changed = null;
            for (int i = 0; i < map.Entries.Count; i++)
            {
                var item = map.Entries[i];
                if (item.IsSpread || item.Key == null || item.Value is not StringLiteralExpr text) continue;
                var replacement = Replace($"{key}.{item.Key}", text);
                if (ReferenceEquals(replacement, text)) continue;
                changed ??= map.Entries.ToArray();
                changed[i] = item with { Value = replacement };
            }
            return changed == null ? map : map with { Entries = changed };
        }

        return value;

        StringLiteralExpr Replace(string path, StringLiteralExpr original) =>
            translate(path, original) is { } result && result != original.Value
                ? original with { Value = result } : original;
    }
}
