namespace EraScript.Kojo;

/// <summary>按逻辑键查找本地化资源。宿主负责限定包、文件类型和可访问的资源范围。</summary>
public static class EraResourceResolver
{
    /// <summary>将 zh_Hans_CN 标准化为 zh-hans-cn。空值、路径或含空分段的标签返回 null。</summary>
    public static string? NormalizeLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return null;
        string tag = locale.Trim().Replace('_', '-').ToLowerInvariant();
        return tag.Split('-').All(part => part.Length > 0 && part.All(char.IsAsciiLetterOrDigit)) ? tag : null;
    }

    /// <summary>首选语言及其父级、后备语言及其父级、通用资源。每个标签最多访问一次。</summary>
    public static IEnumerable<string> LanguageChain(string? locale, string? fallbackLocale = null) =>
        Parents(locale).Concat(Parents(fallbackLocale)).Append("").Distinct(StringComparer.Ordinal);

    public static string? Resolve(string? key, string? locale, Func<string, string, string?> lookup,
        string? fallbackLocale = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        foreach (var tag in LanguageChain(locale, fallbackLocale))
        {
            var resource = lookup(tag, key);
            if (!string.IsNullOrWhiteSpace(resource)) return resource;
        }
        return null;
    }

    private static IEnumerable<string> Parents(string? locale)
    {
        if (NormalizeLocale(locale) is not { } tag) yield break;
        while (true)
        {
            yield return tag;
            int separator = tag.LastIndexOf('-');
            if (separator < 0) yield break;
            tag = tag[..separator];
        }
    }
}
