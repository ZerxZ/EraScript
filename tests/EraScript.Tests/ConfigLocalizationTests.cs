using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Localization;
using Xunit;

namespace EraScript.Tests;

[EraConfig("notice")]
public sealed partial class LocalizedNotice
{
    [EraConfigKey] public string Key { get; set; } = "";
    [EraConfigField(Localized = false)] public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    [EraConfigField(Localized = true, Aliases = new[] { "copy" })] public string Body { get; set; } = "";
    [EraConfigField(Localized = true)] public List<string> Lines { get; set; } = [];
    [EraConfigField(Localized = true)] public Dictionary<string, string> Captions { get; set; } = [];
    public string Image { get; set; } = "";
}

public sealed class ConfigLocalizationTests
{
    private static EraCompileResult Compile()
    {
        var compiler = new EraCompiler();
        LocalizedNotice.RegisterToCatalog(compiler.Catalog);
        var result = compiler.Compile("""
            notice("harbor")
                set_name("internal")
                set_title("通知")
                set_copy("您好，{name}")
                set_lines(["一", "二"])
                set_captions({ dawn: "早上", night: "夜晚" })
                set_image("harbor.png")
            """, "data/port.erc", strictFileSeparation: true);
        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        return result;
    }

    [Fact]
    public void ExplicitModeSkipsConventionalNamesAndUnmarkedResources()
    {
        var original = Assert.IsType<ConfigDecl>(Assert.Single(Compile().Ast!.Declarations));
        var keys = new List<string>();
        var mapped = EraConfigLocalization.Map(original, LocalizedNotice.ConfigDescriptor, (field, _) =>
        {
            keys.Add(field);
            return null;
        }, includeConventions: false);
        Assert.Same(original, mapped);
        Assert.Equal(["body", "lines.1", "lines.2", "captions.dawn", "captions.night"], keys);
    }

    [Fact]
    public void GeneratedFlagsControlExtractionWithCanonicalKeys()
    {
        var result = Compile();
        Assert.Equal(["notice.harbor.title", "notice.harbor.body", "notice.harbor.lines.1",
            "notice.harbor.lines.2", "notice.harbor.captions.dawn", "notice.harbor.captions.night"],
            result.ParaTranzEntries.Select(entry => entry.Key));
        Assert.Equal("您好，{name}", result.ParaTranzEntries[1].Original);
        Assert.Null(LocalizedNotice.ConfigDescriptor.Fields["title"].Localized);
        Assert.False(LocalizedNotice.ConfigDescriptor.Fields["name"].Localized);
    }

    [Fact]
    public void TranslationPreservesSourceAndOnlyReplacesSelectedLiterals()
    {
        var result = Compile();
        var original = Assert.IsType<ConfigDecl>(Assert.Single(result.Ast!.Declarations));
        var schema = LocalizedNotice.ConfigDescriptor;
        Assert.Same(original, EraConfigLocalization.Map(original, schema, (_, _) => null));
        var translated = EraConfigLocalization.Map(original, schema, (field, _) => field switch
        {
            "lines.2" => "Two",
            "captions.dawn" => "Morning",
            "body" => "Hello, {name}",
            "image" or "name" => throw new InvalidOperationException(),
            _ => null
        });
        var notice = LocalizedNotice.FromConfigDecl(translated, null);
        Assert.Equal("internal", notice.Name);
        Assert.Equal("harbor.png", notice.Image);
        Assert.Equal("Hello, {name}", notice.Body);
        Assert.Equal(["一", "Two"], notice.Lines);
        Assert.Equal("Morning", notice.Captions["dawn"]);
        Assert.Equal("夜晚", notice.Captions["night"]);
        Assert.Equal("二", LocalizedNotice.FromConfigDecl(original, null).Lines[1]);
        Assert.Equal(original.Entries.Select(e => e.Span), translated.Entries.Select(e => e.Span));
    }
}
