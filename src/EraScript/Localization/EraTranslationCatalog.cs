using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Localization;

/// <summary>以当前原文为准校验各语言的译文。按键回退，保留原始上下文和词条顺序。</summary>
public sealed class EraTranslationCatalog
{
    private readonly Dictionary<string, ParaTranzEntry> _source;
    private readonly Dictionary<string, Dictionary<string, ParaTranzEntry>> _languages = new(StringComparer.Ordinal);

    public EraTranslationCatalog(IEnumerable<ParaTranzEntry> source) => _source = Index(source, "原文");

    /// <summary>按当前原文顺序比较一份语言包，保留已经移除的条目供作者复核。</summary>
    public EraTranslationComparison Compare(IEnumerable<ParaTranzEntry> translations) =>
        new(_source.Values, Index(translations, "译文"));

    private static Dictionary<string, ParaTranzEntry> Index(IEnumerable<ParaTranzEntry> entries, string label)
    {
        var index = new Dictionary<string, ParaTranzEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Key))
                throw new InvalidDataException($"{label}键不能为空。");
            if (entry.Original == null)
                throw new InvalidDataException($"{label}词条 {entry.Key} 缺少 original。");
            // 简写的 JSON 允许省略空译文及上下文。转成 PO 和分隔表时始终提供字符串。
            var value = entry.Translation == null || entry.Context == null
                ? entry with { Translation = entry.Translation ?? "", Context = entry.Context ?? "" } : entry;
            if (!index.TryAdd(entry.Key, value))
                throw new InvalidDataException($"{label}键重复 {entry.Key}。");
        }
        return index;
    }

    private Dictionary<string, ParaTranzEntry> Bind(IEnumerable<ParaTranzEntry> entries)
    {
        var bound = new Dictionary<string, ParaTranzEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!_source.TryGetValue(entry.Key, out var source))
                throw new InvalidDataException($"当前原文中没有译文键 {entry.Key}。");
            if (!bound.TryAdd(entry.Key, source with { Translation = entry.Translation, Stage = entry.Stage }))
                throw new InvalidDataException($"译文键重复 {entry.Key}。");
        }
        return bound;
    }

    public IReadOnlyList<EraDiagnostic> Validate(IEnumerable<ParaTranzEntry> translations) =>
        LocalizationCodec.ValidateTranslations(Bind(translations).Values.ToArray());

    public void AddLocale(string locale, IEnumerable<ParaTranzEntry> translations)
    {
        string tag = EraResourceResolver.NormalizeLocale(locale) ?? throw new InvalidDataException($"语言标签无效 {locale}。");
        var bound = Bind(translations);
        var issues = LocalizationCodec.ValidateTranslations(bound.Values.ToArray());
        if (issues.Count > 0)
            throw new InvalidDataException($"{tag} " + string.Join(Environment.NewLine, issues.Select(d => $"{d.Code} {d.Message}")));
        if (!_languages.TryAdd(tag, bound)) throw new InvalidDataException($"重复的译文语言 {tag}。");
    }

    public string? Resolve(string key, string locale, string? fallbackLocale = null) =>
        _source.TryGetValue(key, out var entry)
            ? Select(entry, EraResourceResolver.LanguageChain(locale, fallbackLocale)).Translation : null;

    public IReadOnlyList<ParaTranzEntry> ResolveAll(string locale, string? fallbackLocale = null)
    {
        var languages = EraResourceResolver.LanguageChain(locale, fallbackLocale).ToArray();
        return _source.Values.Select(entry => Select(entry, languages)).ToArray();
    }

    private ParaTranzEntry Select(ParaTranzEntry source, IEnumerable<string> languages)
    {
        foreach (string tag in languages)
            if (_languages.TryGetValue(tag, out var pack) && pack.TryGetValue(source.Key, out var entry) &&
                !string.IsNullOrWhiteSpace(entry.Translation)) return entry;
        return source with { Translation = source.Original, Stage = 0 };
    }
}
