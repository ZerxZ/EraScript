using System.Text.Json;
using EraScript.Kojo;

namespace EraScript.Visual;

/// <summary>只限制清单显式声明的类别。语言可回退，资源键始终区分大小写。</summary>
public sealed class ErkResourceManifest
{
    private readonly Dictionary<ErkResourceKind, Dictionary<string, HashSet<string>>> _keys = [];

    /// <summary>编辑期列出通用和各语言版本的键，实际可用性按试走所选语言判断。</summary>
    public IEnumerable<string> Keys(ErkResourceKind kind) =>
        _keys.TryGetValue(kind, out var variants)
            ? variants.Values.SelectMany(keys => keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            : [];

    public bool Contains(ErkResourceReference item, IReadOnlyList<string> languages) =>
        !_keys.TryGetValue(item.Kind, out var variants) ||
        languages.Any(tag => variants.TryGetValue(tag, out var keys) && keys.Contains(item.Key));

    public static string RequireLocale(string value) =>
        EraResourceResolver.NormalizeLocale(value) ?? throw new InvalidDataException($"无效的资源语言 {value}。");

    public static ErkResourceManifest Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var catalog = new ErkResourceManifest();
        catalog.ReadGroups(document.RootElement, "");
        return catalog;
    }

    private void ReadGroups(JsonElement groups, string locale)
    {
        if (groups.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("资源清单应为按类别分组的 JSON 对象。");
        bool hasLocales = false;
        foreach (var field in groups.EnumerateObject())
        {
            if (locale.Length == 0 && field.Name.Equals("Locales", StringComparison.OrdinalIgnoreCase))
            {
                if (hasLocales || field.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Locales 只能声明一次，内容应为按语言分组的对象。");
                hasLocales = true;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var variant in field.Value.EnumerateObject())
                {
                    string tag = RequireLocale(variant.Name);
                    if (!seen.Add(tag)) throw new InvalidDataException($"资源语言重复 {tag}。");
                    ReadGroups(variant.Value, tag);
                }
                continue;
            }
            if (field.Name.Length == 0 || !char.IsAsciiLetter(field.Name[0]) ||
                !Enum.TryParse<ErkResourceKind>(field.Name, true, out var kind) ||
                !string.Equals(kind.ToString(), field.Name, StringComparison.OrdinalIgnoreCase) ||
                field.Value.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"无效的资源类别或列表 {field.Name}。");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (!_keys.TryGetValue(kind, out var variants)) _keys.Add(kind, variants = new(StringComparer.Ordinal));
            if (!variants.TryAdd(locale, keys)) throw new InvalidDataException($"资源类别重复 {field.Name}。");
            foreach (var element in field.Value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()) ||
                    !keys.Add(element.GetString()!))
                    throw new InvalidDataException($"资源键无效或重复 {field.Name} {element}。");
            }
        }
    }
}
