using EraScript.Formatting;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoManagedTextTests
{
    private const string Letter = """
        @TEXT
            letter.title: 回信
            letter.ship：搭船去接你
        @TALK
        @KOJO harbor
            mei.smile:
                「{#letter.ship}」写了${1 + 1}遍。[>] [ID: ship]
                {#postscript}
        @TEXT postscript: {name}，明天见。
        """;

    [Fact]
    public async Task UIAndSpeechUseTheSameTextOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var (script, _) = await vm.LoadKojoAsync(Letter, "harbor.erk");
            Assert.True(script.Success, string.Join("\n", script.Diagnostics));
            Assert.Equal(["letter.title", "letter.ship", "postscript"], script.KojoTexts.Select(t => t.Key));
            Assert.DoesNotContain("回信", script.LuaCode);
            Assert.Equal("搭船去接你", script.KojoTexts.ElementAt(1).Text);
            Assert.Empty(vm.SayHistory);
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(["「搭船去接你」写了2遍。[>]", "{name}，明天见。"], vm.SayHistory.Select(s => s.Text));
            Assert.Single(script.ParaTranzEntries, entry => entry.Original == "搭船去接你");
            Assert.Contains(script.ParaTranzEntries, entry => entry.Original.Contains("「{#letter.ship}」"));
        }
    }

    [Fact]
    public async Task ReferencesAreLiteralAndDoNotRescanInsertedText()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new LuaTable());
        await vm.LoadKojoAsync("""
            @TEXT note
                > @DO error()
                "${never_called()}" {#unbound}
            mei: {#note}，\{#example}。
            """, "note.erk");
        Assert.Equal("@DO error()\n\"${never_called()}\" {#unbound}，{#example}。", Assert.Single(vm.SayHistory).Text);
    }

    [Fact]
    public void TextEditsLeaveTheTemplateAndTranslationKeyIntact()
    {
        const string scene = """
            @TEXT
                车站.时间：明早 8:30
                notice: // 不是注释
            @TALK
            @KOJO departure
                > 列车在{#车站.时间}出发。
            """;
        var compiler = new EraCompiler();
        var original = compiler.Compile(scene, "train.erk");
        var revised = compiler.Compile(scene.Replace("8:30", "9:00"), "train.erk");
        Assert.True(original.Success);
        Assert.True(revised.Success);
        Assert.Equal("// 不是注释", original.KojoTexts.Single(t => t.Key == "notice").Text);
        var entry = Assert.Single(original.ParaTranzEntries, e => e.Original.Contains("{#车站.时间}"));
        Assert.Contains(revised.ParaTranzEntries, e => e.Key == entry.Key && e.Original == entry.Original);
        Assert.Contains("列车在明早 8:30出发。", original.LuaCode);
        Assert.Contains("列车在明早 9:00出发。", revised.LuaCode);
    }

    [Fact]
    public async Task ChoicesUseStaticLabelsAndReasons()
    {
        using var vm = new EraRuntime();
        vm.RegisterFunction("ask", (ctx, _) =>
        {
            var choice = ctx.GetArgument<LuaTable>(0)[1].Read<LuaTable>();
            Assert.Equal("坐船", choice["label"].Read<string>());
            Assert.Equal("还缺一张票", choice["reason"].Read<string>());
            ctx.Return("walk");
            return ValueTask.FromResult(1);
        });
        var (script, _) = await vm.LoadKojoAsync("""
            @TEXT short: 坐船
            @TEXT reason: 缺一张票
            @CHOICE "ship" {#short} [LOCK: true, REASON: "还{#reason}"]
                @RETURN
            @CHOICE "walk" 步行
                @RETURN
            """, "choice.erk");
        Assert.Equal(2, script.Ast!.KojoTextReferences.Count);
        Assert.Contains(script.ParaTranzEntries, entry => entry.Original == "{#short}");
    }

    [Fact]
    public async Task FormattingPreviewAndBundlesPreserveKeysAndFileBoundaries()
    {
        string formatted = EraFormatter.Format(Letter, "harbor.erk", 2);
        var doc = ErkVisualCodec.FromSource(formatted, "harbor.erk");
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        Assert.Equal("「搭船去接你」写了${1 + 1}遍。[>]", ErkVisualCodec.BuildStageSnapshot(doc, null).Text);
        var exported = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@TEXT\n    letter.title: 回信\n    letter.ship: 搭船去接你", exported.ReplaceLineEndings("\n"));
        Assert.Contains("{#letter.ship}", exported);
        var workspace = EraWorkspace.Create("letters");
        workspace.AddBuildString("kojo/mei/harbor.erk", exported);
        workspace.AddBuildString("kojo/mei/elsewhere.erk", Letter.Replace("搭船去接你", "在店里等你"));
        var result = await workspace.BuildAsync();
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var entries = EraBundle.FromBytes(EraBundle.FromBuildResult(result).ToBytes()).Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal(3, entry.KojoTexts.Count));
        Assert.Equal(2, entries.Select(e => e.KojoTexts.Single(t => t.Key == "letter.ship").Text).Distinct().Count());
    }

    [Theory]
    [InlineData("@TEXT\n    bad.key: ", 2)]
    [InlineData("@TEXT\n    a: 原文\n    a: 重复", 3)]
    [InlineData("@TEXT a: 一行\n    二行", 2)]
    [InlineData("@TEXT a: 一行\n@TEXT\n    a: 重复", 3)]
    [InlineData("@TEXT\n    a: 一行\n        b: 嵌套", 3)]
    [InlineData("mei: {#bad..key}", 1)]
    [InlineData("mei: {#unfinished", 1)]
    [InlineData("@TEXT Ship: 船\nmei: {#ship}", 2)]
    [InlineData("@TEXT a: 空\n@CHOICE {#b}", 2)]
    public void InvalidDeclarationsAndReferencesPointToTheirOwnLine(string source, int line)
    {
        var result = new EraCompiler().Compile(source, "bad.erk");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Span.Line == line);
    }
}
