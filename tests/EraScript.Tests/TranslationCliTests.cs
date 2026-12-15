using System.Text.Json;
using EraScript.Cli;
using EraScript.Localization;
using Xunit;

namespace EraScript.Tests;

public sealed class TranslationCliTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("era-i18n-");
    private string FileAt(string name) => Path.Combine(_root.FullName, name);
    private string Source => FileAt("original.json");
    private string Pack => FileAt("en.json");

    public TranslationCliTests()
    {
        File.WriteAllText(Source, """
            [
              {"key":"shop","original":"小店","context":"cafe.erk:5"},
              {"key":"name","original":"{name}，早安！"},
              {"key":"menu","original":"菜单"}
            ]
            """);
        File.WriteAllText(Pack, """
            [{"key":"shop","original":"小店","translation":"Shop","stage":2}]
            """);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private async Task<(int Exit, string Output, string Error)> Run(string command, params string[] options)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await EraCliRunner.RunAsync(["i18n", command, Source, Pack, ..options], output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task BuildFromOutsideTheProjectResolvesIncludesAndProducesACheckableSourceTable()
    {
        string project = FileAt("nested");
        string output = FileAt("dist");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "build.ers"), """
            set_project("samples")
            includes("translations.ers")
            """);
        File.WriteAllText(Path.Combine(project, "translations.ers"), """
            target("cafe")
                set_outdir(OUTPUT_DIR, true)
                add_files("labels.erk")
                add_i18n("json")
            target_end()
            """);
        File.WriteAllText(Path.Combine(project, "labels.erk"), "@TEXT shop: 小店");
        using var errors = new StringWriter();
        var result = await EraCliRunner.RunAsync(["build", project, "--out", output], TextWriter.Null, errors);
        Assert.True(result == 0, errors.ToString());
        string source = Path.Combine(output, "cafe.paratranz.json");
        var entry = Assert.Single(ParaTranzExtractor.FromJson(File.ReadAllText(source)));
        Assert.Equal("labels.text.shop", entry.Key);
        File.WriteAllText(Pack, ParaTranzExtractor.ToJson([entry with { Translation = "Shop" }]));
        Assert.Equal(0, await EraCliRunner.RunAsync(["i18n", "check", source, Pack], TextWriter.Null, errors));
    }

    [Fact]
    public async Task DiffListsGapsWhileStatusReportsCoverageAndCheckControlsExitCode()
    {
        var status = await Run("status", "--json");
        Assert.Equal(0, status.Exit);
        using var document = JsonDocument.Parse(status.Output);
        var summary = document.RootElement.GetProperty("summary");
        Assert.Equal(33.33m, summary.GetProperty("coveragePercent").GetDecimal());
        Assert.Equal(2, summary.GetProperty("added").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("items").GetArrayLength());
        var diff = await Run("diff");
        Assert.Equal(0, diff.Exit);
        Assert.Contains("[added] name", diff.Output);
        Assert.Contains("[added] menu", diff.Output);
        Assert.DoesNotContain("shop", diff.Output);
        var strict = await Run("check", "--json");
        Assert.Equal(1, strict.Exit);
        using var failure = JsonDocument.Parse(strict.Output);
        Assert.False(failure.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(2, failure.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await Run("check", "--allow-missing")).Exit);
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Fact]
    public async Task SyncPreservesReviewMaterialOutsideTheActivePack()
    {
        File.WriteAllText(Pack, """
            [
              {"key":"shop","original":"老店","translation":"Old Shop","stage":3,"context":"old.erk:2"},
              {"key":"name","original":"{name}，早安！","translation":"Hello"},
              {"key":"gone","original":"夜色","translation":"Night"}
            ]
            """);
        var old = File.ReadAllText(Pack);
        var source = File.ReadAllText(Source);
        var failed = await Run("check", "--allow-missing");
        Assert.Equal(1, failed.Exit);
        Assert.Contains("[changed] shop", failed.Output);
        Assert.Contains("ERA302", failed.Output);
        Assert.Contains("[removed] gone", failed.Output);
        var destination = FileAt("build/en.json");
        var review = FileAt("review/en.json");
        var sync = await Run("sync", "--out", destination, "--review", review, "--json");
        Assert.True(sync.Exit == 0, sync.Error);
        var table = ParaTranzExtractor.FromJson(File.ReadAllText(destination));
        Assert.Equal(["shop", "name", "menu"], table.Select(e => e.Key));
        Assert.All(table, e => Assert.Empty(e.Translation));
        using var report = JsonDocument.Parse(File.ReadAllText(review));
        var rows = report.RootElement.GetProperty("items");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal("小店", rows[0].GetProperty("source").GetProperty("original").GetString());
        var previous = rows[0].GetProperty("previous");
        Assert.Equal("Old Shop", previous.GetProperty("translation").GetString());
        Assert.Equal("old.erk:2", previous.GetProperty("context").GetString());
        Assert.Equal(3, previous.GetProperty("stage").GetInt32());
        Assert.Equal("ERA302", rows[1].GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Equal("removed", rows[2].GetProperty("state").GetString());
        Assert.Equal(old, File.ReadAllText(Pack));
        Assert.Equal(source, File.ReadAllText(Source));
    }

    [Theory]
    [InlineData("json", LocalizationFormat.ParaTranzJson)]
    [InlineData("csv", LocalizationFormat.Csv)]
    [InlineData("tsv", LocalizationFormat.Tsv)]
    [InlineData("po", LocalizationFormat.GettextPo)]
    [InlineData("godot.csv", LocalizationFormat.GodotCsv)]
    public async Task NewlySynchronizedTablesAreReadableAndReadyForPartialChecks(string extension, LocalizationFormat format)
    {
        string path = FileAt("new." + extension);
        var sync = await Run("sync", "--out", path, "--locale", "ja", "--source-locale", "zh");
        Assert.True(sync.Exit == 0, sync.Error);
        string text = File.ReadAllText(path);
        var entries = LocalizationCodec.Deserialize(text, format);
        Assert.Equal("Shop", entries[0].Translation);
        Assert.Equal("", entries[1].Translation);
        if (format == LocalizationFormat.GodotCsv) Assert.StartsWith("keys,zh,ja", text);
        else Assert.Equal(2, entries[0].Stage);
        Assert.Equal(0, await EraCliRunner.RunAsync(["i18n", "check", Source, path, "--allow-missing"],
            TextWriter.Null, TextWriter.Null));
    }

    [Fact]
    public async Task CompletePackPassesAndContextChangesDoNotInvalidateTranslations()
    {
        File.WriteAllText(Pack, """
            [
              {"key":"shop","original":"小店","translation":"Shop","context":"an old context"},
              {"key":"menu","original":"菜单","translation":"Menu"},
              {"key":"name","original":"{name}，早安！","translation":"Good morning, {name}."}
            ]
            """);
        Assert.Equal(0, (await Run("check")).Exit);
        var sync = await Run("sync", "--out", FileAt("latest.tsv"));
        Assert.True(sync.Exit == 0, sync.Error);
        var table = LocalizationCodec.FromTsv(File.ReadAllText(FileAt("latest.tsv")));
        Assert.Equal(["shop", "name", "menu"], table.Select(row => row.Key));
        Assert.Equal("cafe.erk:5", table[0].Context);
        Assert.Equal("Shop", table[0].Translation);
    }

    [Theory]
    [InlineData("json", "null")]
    [InlineData("po", "msgid \"not finished\"")]
    [InlineData("po", "msgid \"title\"\nmsgstr \"unterminated")]
    [InlineData("po", "# a comment without records")]
    [InlineData("csv", "missing header")]
    [InlineData("csv", "key,original,translation\na,text,\"unfinished")]
    [InlineData("tsv", "key\toriginal\ttranslation\na\ttext")]
    [InlineData("tsv", "key\toriginal\ttranslation\tstage\na\ttext\ta\tbad")]
    [InlineData("godot.csv", "keys,zh,en,ja\na,hi,Hello,こんにちは")]
    public async Task MalformedTableCannotEraseExistingWork(string extension, string content)
    {
        string input = FileAt("bad." + extension);
        string destination = FileAt("out.json");
        File.WriteAllText(input, content);
        File.WriteAllText(destination, "keep");
        using var errors = new StringWriter();
        Assert.Equal(1, await EraCliRunner.RunAsync(["i18n", "sync", input, Pack, "--out", destination],
            TextWriter.Null, errors));
        Assert.Contains(input, errors.ToString());
        Assert.Equal("keep", File.ReadAllText(destination));
    }

    [Fact]
    public async Task ReorderedColumnsDoNotTurnStageIntoContext()
    {
        var entries = LocalizationCodec.Deserialize("stage,translation,original,key\n3,Shop,小店,shop\n",
            LocalizationFormat.Csv, strict: true);
        var item = Assert.Single(entries);
        Assert.Equal(new ParaTranzEntry("shop", "小店", "Shop", "", 3), item);
        File.WriteAllBytes(Pack, [0xff, 0xf0, 0xf1]);
        var failure = await Run("check", "--allow-missing");
        Assert.Equal(1, failure.Exit);
        Assert.Contains(Pack, failure.Error);
    }

    [Fact]
    public async Task ArgumentsAndBadInputFailWithoutReplacingFiles()
    {
        string other = FileAt("new.json");
        File.WriteAllText(other, "keep");
        var original = File.ReadAllText(Source);
        var translated = File.ReadAllText(Pack);
        Assert.Equal(1, (await Run("sync")).Exit);
        Assert.Equal(1, (await Run("sync", "--out", FileAt("./original.json"))).Exit);
        Assert.Equal(1, (await Run("sync", "--out", other, "--review", Pack)).Exit);
        Assert.Equal(1, (await Run("sync", "--out", other, "--review", other)).Exit);
        Assert.Equal(1, (await Run("sync", "--out", other, "--out", Pack)).Exit);
        Assert.Equal(1, (await Run("sync", "--out", other, "--locale", "../bad")).Exit);
        Assert.Equal(1, (await Run("diff", "--allow-missing")).Exit);
        Assert.Equal(1, (await Run("status", "--json", "--json")).Exit);
        Assert.Equal(1, (await Run("check", "--out", other)).Exit);
        Assert.Equal(original, File.ReadAllText(Source));
        Assert.Equal(translated, File.ReadAllText(Pack));
        File.WriteAllText(Pack, """[{"key":"x","original":"a"},{"key":"x","original":"b"}]""");
        Assert.Equal(1, (await Run("sync", "--out", other)).Exit);
        Assert.Equal("keep", File.ReadAllText(other));
    }
}
