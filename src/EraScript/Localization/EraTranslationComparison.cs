using EraScript.Diagnostics;

namespace EraScript.Localization;

/// <summary>每个键只计入一种状态。原文已变时，另附针对新原文的占位符和标签诊断。</summary>
public enum TranslationState { Ready, Added, Untranslated, Changed, Invalid, Removed }

public sealed record TranslationChange(
    string Key,
    TranslationState State,
    ParaTranzEntry? Source,
    ParaTranzEntry? Previous,
    IReadOnlyList<EraDiagnostic> Diagnostics)
{
    public bool NeedsReview => State is TranslationState.Changed or TranslationState.Invalid or TranslationState.Removed;
}

public sealed record TranslationSummary(int Ready, int Added, int Untranslated, int Changed, int Invalid, int Removed)
{
    public int Missing => Added + Untranslated;
    public int Total => Ready + Missing + Changed + Invalid;
    public decimal CoveragePercent => Total == 0 ? 100m : Math.Round(100m * Ready / Total, 2);

    public bool Passes(bool allowMissing = false) =>
        Changed == 0 && Invalid == 0 && Removed == 0 && (allowMissing || Missing == 0);
}

/// <summary>比较、检查和同步共用同一份快照。仅原文一致且校验通过的译文可进入新表。</summary>
public sealed class EraTranslationComparison
{
    public IReadOnlyList<TranslationChange> Items { get; }
    public TranslationSummary Summary { get; }

    internal EraTranslationComparison(IEnumerable<ParaTranzEntry> source, Dictionary<string, ParaTranzEntry> previous)
    {
        var items = new List<TranslationChange>();
        foreach (var current in source)
        {
            previous.Remove(current.Key, out var old);
            items.Add(CompareEntry(current, old));
        }
        foreach (var old in previous.Values)
            items.Add(new(old.Key, TranslationState.Removed, null, old, []));

        Items = items.AsReadOnly();
        var counts = items.CountBy(item => item.State).ToDictionary();
        Summary = new(
            counts.GetValueOrDefault(TranslationState.Ready),
            counts.GetValueOrDefault(TranslationState.Added),
            counts.GetValueOrDefault(TranslationState.Untranslated),
            counts.GetValueOrDefault(TranslationState.Changed),
            counts.GetValueOrDefault(TranslationState.Invalid),
            counts.GetValueOrDefault(TranslationState.Removed));
    }

    private static TranslationChange CompareEntry(ParaTranzEntry current, ParaTranzEntry? old)
    {
        if (old == null) return new(current.Key, TranslationState.Added, current, null, []);

        var candidate = current with { Translation = old.Translation };
        var diagnostics = LocalizationCodec.ValidateTranslations([candidate]);
        var state = old.Original != current.Original ? TranslationState.Changed
            : string.IsNullOrWhiteSpace(old.Translation) ? TranslationState.Untranslated
            : diagnostics.Count > 0 ? TranslationState.Invalid
            : TranslationState.Ready;
        return new(current.Key, state, current, old, diagnostics);
    }

    /// <summary>保留当前原文的顺序与上下文。旧译文可从 Items 的 Previous 取回，未经复核不参与运行时回退。</summary>
    public IReadOnlyList<ParaTranzEntry> Synchronize()
    {
        var entries = new List<ParaTranzEntry>(Summary.Total);
        foreach (var item in Items)
        {
            if (item.Source is not { } source) continue;
            entries.Add(item.State == TranslationState.Ready && item.Previous is { } ready
                ? source with { Translation = ready.Translation, Stage = ready.Stage }
                : source with { Translation = "", Stage = 0 });
        }
        return entries;
    }
}
