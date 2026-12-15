using EraScript.Cli;
using EraScript.Kojo;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoResourceTests
{
    [Fact]
    public void LanguageLookupPreservesKeysAndTriesSharedParentsOnlyOnce()
    {
        Assert.Equal(["zh-hans-cn", "zh-hans", "zh", "zh-hant", ""],
            EraResourceResolver.LanguageChain("ZH_Hans_CN", "zh-Hant"));
        Assert.Equal(["en", ""], EraResourceResolver.LanguageChain("../../bad", "en"));
        Assert.Equal([""], EraResourceResolver.LanguageChain("en--US"));
        var visited = new List<string>();
        var resource = EraResourceResolver.Resolve("Scene.Key", "JA_jp", (tag, key) =>
        {
            visited.Add(tag);
            return tag == "en" ? key : null;
        }, "en-GB");
        Assert.Equal("Scene.Key", resource);
        Assert.Equal(["ja-jp", "ja", "en-gb", "en"], visited);
    }

    [Fact]
    public async Task CliChecksEachRequestedLocaleIncludingUnvisitedScenes()
    {
        var root = Directory.CreateTempSubdirectory("erk-locales-");
        try
        {
            string story = Path.Combine(root.FullName, "station.erk");
            string manifest = Path.Combine(root.FullName, "resources.json");
            await File.WriteAllTextAsync(story, """
                @KOJO opening
                    @SCENE home
                    @IF false
                        @SCENE yard
                        @VOICE ticket
                """);
            using var error = new StringWriter();
            async Task<int> Check(string json, params string[] args)
            {
                await File.WriteAllTextAsync(manifest, json);
                return await EraCliRunner.RunAsync(["preview", story, "--resources", manifest, .. args],
                    TextWriter.Null, error);
            }
            const string catalog = """
                {
                  "Background": ["home"],
                  "Locales": {
                    "zh_Hans": { "Voice": ["ticket"], "Background": ["yard"] },
                    "ja": { "Voice": ["ticket"] },
                    "en": { "Background": ["yard"] }
                  }
                }
                """;
            Assert.Equal(0, await Check(catalog, "--locale", "zh-Hans-CN", "--locale", "ja", "--fallback-locale", "en-GB"));
            Assert.Equal(1, await Check(catalog, "--locale", "zh-Hans-CN", "--locale", "ja-JP"));
            Assert.Contains("station.erk:4", error.ToString());
            Assert.Contains("Background yard [ja-jp → ja → 通用]", error.ToString());
            Assert.DoesNotContain("zh-hans", error.ToString());
            Assert.Equal(1, await Check(catalog));
            Assert.Equal(1, await Check(catalog, "--locale", "../bad"));
            Assert.Equal(1, await Check("""{"Locales":{"en_US":{}, "EN-us":{}}}"""));
            Assert.Equal(1, await Check("""{"Locales":{"ja":{"Locales":{}}}}"""));
            Assert.Equal(1, await Check("""{"Locales":{"ja":{"Voice":["a","a"]}}}"""));
        }
        finally { root.Delete(recursive: true); }
    }
}
