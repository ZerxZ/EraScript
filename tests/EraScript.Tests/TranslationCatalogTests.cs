using EraScript.Cli;
using EraScript.Localization;
using Xunit;

namespace EraScript.Tests;

public sealed class TranslationCatalogTests
{
    private static readonly ParaTranzEntry[] Source =
    [
        new("welcome", "你好，{guest}", "", "shop.erk:2"),
        new("bell", "风铃[PAUSE]", "", "shop.erk:3"),
        new("bye", "再会", "", "shop.erk:4")
    ];

    [Fact]
    public void ResolvesPerKeyAndRejectsBrokenPacksBeforeRegistration()
    {
        var catalog = new EraTranslationCatalog(Source);
        catalog.AddLocale("zh_Hant", [Source[0] with { Translation = "您好，{guest}" }]);
        catalog.AddLocale("zh-Hant-HK", [Source[0] with { Translation = " " }]);
        var bad = Assert.Throws<InvalidDataException>(() =>
            catalog.AddLocale("en", [Source[1] with { Original = "bell", Translation = "Bell" }]));
        Assert.Contains("ERA303", bad.Message);
        catalog.AddLocale("en", [Source[1] with { Translation = "Bell[PAUSE]", Stage = 2 }]);
        Assert.Equal("您好，{guest}", catalog.Resolve("welcome", "zh-Hant-HK", "en"));
        Assert.Null(catalog.Resolve("absent", "en"));
        var result = catalog.ResolveAll("zh-Hant-HK", "en-GB");
        Assert.Equal(["您好，{guest}", "Bell[PAUSE]", "再会"], result.Select(e => e.Translation));
        Assert.Equal(2, result[1].Stage);
        Assert.Equal(Source[1].Context, result[1].Context);
        Assert.Throws<InvalidDataException>(() => catalog.AddLocale("zh-hant", []));
        Assert.Throws<InvalidDataException>(() => catalog.AddLocale("ja", [Source[1], Source[1]]));
        Assert.Throws<InvalidDataException>(() => catalog.AddLocale("ja", [Source[1] with { Key = "other" }]));
    }

    [Fact]
    public async Task CliChecksTranslationsAgainstCurrentSourceAndExportsOneLocale()
    {
        var folder = Directory.CreateTempSubdirectory("era-packs-");
        try
        {
            string FileAt(string name) => Path.Combine(folder.FullName, name);
            string source = FileAt("original.json"), french = FileAt("fr.csv"), english = FileAt("en.po");
            string output = FileAt("resolved.json");
            File.WriteAllText(source, ParaTranzExtractor.ToJson(Source));
            File.WriteAllText(french, LocalizationCodec.ToCsv([Source[0] with { Original = "Old", Translation = "Bonjour" }]));
            File.WriteAllText(english, LocalizationCodec.ToPo([Source[1] with { Translation = "Bell[PAUSE]" }], "en"));
            using var errors = new StringWriter();
            Task<int> Resolve(string destination) => EraCliRunner.RunAsync(["i18n", "resolve", source,
                "--locale", "fr_CA", "--fallback-locale", "en", "--pack", $"fr={french}",
                "--pack", $"en={english}", "--out", destination], TextWriter.Null, errors);
            Assert.Equal(1, await EraCliRunner.RunAsync(["i18n", "validate", french, source], TextWriter.Null, errors));
            Assert.Contains("ERA302", errors.ToString());
            Assert.Equal(1, await Resolve(output));
            Assert.False(File.Exists(output));
            File.WriteAllText(french, LocalizationCodec.ToCsv([Source[0] with { Translation = "Bonjour {guest}" }]));
            Assert.Equal(1, await Resolve(source));
            Assert.Equal(0, await Resolve(output));
            var entries = ParaTranzExtractor.FromJson(File.ReadAllText(output));
            Assert.Equal(["Bonjour {guest}", "Bell[PAUSE]", "再会"], entries.Select(e => e.Translation));
        }
        finally { folder.Delete(recursive: true); }
    }
}
