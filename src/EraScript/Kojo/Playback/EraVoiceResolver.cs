namespace EraScript.Kojo;

/// <summary>按语言优先级请求宿主资源。语言和资源路径不参与台词 ID 或阅读进度的计算。</summary>
public static class EraVoiceResolver
{
    /// <param name="key">计划的 VoiceKey。</param>
    /// <param name="locale">首选语言，如 zh_Hans_CN。</param>
    /// <param name="lookup">接收小写语言标签和原始键。空标签代表通用资源，返回 null 表示缺失。</param>
    /// <param name="fallbackLocale">首选语言及其父级未命中时尝试的后备语言。</param>
    public static string? Resolve(string? key, string? locale, Func<string, string, string?> lookup,
        string? fallbackLocale = null) =>
        EraResourceResolver.Resolve(key, locale, lookup, fallbackLocale);
}
