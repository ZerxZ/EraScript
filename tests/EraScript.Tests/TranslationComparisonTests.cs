using EraScript.Localization;
using Xunit;

namespace EraScript.Tests;

public sealed class TranslationComparisonTests
{
    private static readonly ParaTranzEntry[] Source =
    [
        new("a", "今天", "", "today.erk:2"),
        new("A", "明天", "原文文件里的示例译文", "today.erk:3", 3),
        new("guest", "欢迎，{name}", "", "today.erk:4"),
        new("wait", "稍等[PAUSE]", "", "today.erk:5"),
        new("new", "晚安", "", "today.erk:6")
    ];

    [Fact]
    public void ComparesByOrdinalKeyAndKeepsOnlyReadyTranslationsInSourceOrder()
    {
        ParaTranzEntry[] old =
        [
            new("gone", "删除", "Removed", "old.erk", 2),
            new("A", "明天", "  ", "", 2),
            new("guest", "再见，{name}", "Bye, {name}", "old.erk", 4),
            new("wait", "稍等[PAUSE]", "Wait.", "", 1),
            new("a", "今天", "Today", "old.erk", 2)
        ];
        var catalog = new EraTranslationCatalog(Source);
        var comparison = catalog.Compare(old);
        Assert.Equal(new TranslationSummary(1, 1, 1, 1, 1, 1), comparison.Summary);
        Assert.Equal(20m, comparison.Summary.CoveragePercent);
        Assert.Equal(2, comparison.Summary.Missing);
        Assert.False(comparison.Summary.Passes(allowMissing: true));
        Assert.Equal([TranslationState.Ready, TranslationState.Untranslated, TranslationState.Changed,
            TranslationState.Invalid, TranslationState.Added, TranslationState.Removed],
            comparison.Items.Select(row => row.State));
        Assert.Equal(["guest", "wait", "gone"], comparison.Items.Where(row => row.NeedsReview).Select(row => row.Key));
        Assert.Equal(old[2], comparison.Items[2].Previous);
        Assert.Equal("ERA303", Assert.Single(comparison.Items[3].Diagnostics).Code);
        Assert.Null(comparison.Items[^1].Source);

        var synced = comparison.Synchronize();
        Assert.Equal(Source.Select(e => e.Key), synced.Select(e => e.Key));
        Assert.Equal(Source[0] with { Translation = "Today", Stage = 2 }, synced[0]);
        Assert.All(synced.Skip(1), entry =>
        {
            Assert.Equal("", entry.Translation);
            Assert.Equal(0, entry.Stage);
        });
        Assert.Equal("原文文件里的示例译文", Source[1].Translation);
        Assert.Equal("Bye, {name}", old[2].Translation);
        Assert.Equal(synced, catalog.Compare(synced).Synchronize());
        catalog.AddLocale("en", synced);
        Assert.Equal("欢迎，{name}", catalog.Resolve("guest", "en"));
        Assert.Equal("Today", catalog.Resolve("a", "en"));
    }

    [Fact]
    public void StaleOriginalAndBrokenPlaceholdersCountOnceWithBothDiagnostics()
    {
        var comparison = new EraTranslationCatalog([Source[2]]).Compare([
            Source[2] with { Original = "旧", Translation = "Hello[PAUSE]" }
        ]);
        var item = Assert.Single(comparison.Items);
        Assert.Equal(TranslationState.Changed, item.State);
        Assert.Equal(["ERA302", "ERA303"], item.Diagnostics.Select(d => d.Code));
        Assert.Equal(1, comparison.Summary.Total);
        Assert.Equal(0, comparison.Summary.Invalid);
        Assert.Equal(0m, comparison.Summary.CoveragePercent);
    }

    [Fact]
    public void EmptyAndPartialPacksAreDistinctFromRemovedOrInvalidEntries()
    {
        var catalog = new EraTranslationCatalog([]);
        var empty = catalog.Compare([]);
        Assert.Equal(100m, empty.Summary.CoveragePercent);
        Assert.True(empty.Summary.Passes());
        Assert.False(catalog.Compare(Source).Summary.Passes(allowMissing: true));
        var pending = new EraTranslationCatalog(Source).Compare([Source[0]]);
        Assert.False(pending.Summary.Passes());
        Assert.True(pending.Summary.Passes(allowMissing: true));
        Assert.Equal(Source.Length, pending.Summary.Missing);
    }

    [Fact]
    public void RejectsDuplicateAndInvalidKeysEvenForRemovedEntries()
    {
        var catalog = new EraTranslationCatalog([]);
        Assert.Throws<InvalidDataException>(() => catalog.Compare([Source[0], Source[0]]));
        Assert.Throws<InvalidDataException>(() => catalog.Compare([Source[0] with { Key = " " }]));
        Assert.Throws<InvalidDataException>(() => new EraTranslationCatalog([Source[1], Source[1]]));
        Assert.Throws<InvalidDataException>(() => new EraTranslationCatalog([Source[0] with { Original = null! }]));
        Assert.Throws<InvalidDataException>(() => catalog.Compare([null!]));
    }
}
