using EraScript.Formatting;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Workspace;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoTextTests
{
    private const string Source = """
        @TEXT greeting
            欢迎回来，{name}。
        @EVENT("visit")
        @KOJO hello
            mei.normal: 门开了。
        @TEXT letter.note
            时间：下午三点。
            > @朋友，记得来。
            >
            > // 落款
        """;

    [Fact]
    public void ReadsTextWithoutExecutingOrInterpolatingAndExtractsOneEntryPerKey()
    {
        var compiled = new EraCompiler().Compile(Source, "kojo/mei/shop.erk", strictFileSeparation: true);
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var entries = compiled.KojoTexts.ToDictionary(t => t.Key);
        Assert.Equal("欢迎回来，{name}。", entries["greeting"].Text);
        var note = entries["letter.note"];
        Assert.Equal("时间：下午三点。\n@朋友，记得来。\n\n// 落款", note.Text);
        Assert.Equal(6, note.Span.Line);
        Assert.DoesNotContain("欢迎回来", compiled.LuaCode);
        Assert.DoesNotContain("落款", compiled.LuaCode);
        var translation = Assert.Single(compiled.ParaTranzEntries, e => e.Key == "kojo.mei.shop.text.letter.note");
        Assert.Equal(note.Text, translation.Original);
        Assert.Contains("shop.erk:6", translation.Context);
        Assert.Equal(3, compiled.ParaTranzEntries.Count);
    }

    [Fact]
    public async Task OnlyTheEventAddsDialogueToHistory()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new Lua.LuaTable());
        var (result, _) = await vm.ExecuteAsync(Source, "scene.erk", strictFileSeparation: true);
        Assert.Equal(2, result.KojoTexts.Count());
        Assert.Empty(vm.SayHistory);
        var hook = Assert.Single(vm.Hooks.GetHooks("Event"));
        await vm.CallAsync(hook.Handler, fallbackSourceFile: "scene.erk");
        Assert.Equal("门开了。", Assert.Single(vm.SayHistory).Text);
    }

    [Fact]
    public void PureTextNeedsNoFunctionAndUnindentedScenesStopAtTheNextText()
    {
        var compiler = new EraCompiler();
        var result = compiler.Compile("@TEXT label\n    ${never_called()}", "title.erk");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal("${never_called()}", Assert.Single(result.KojoTexts).Text);
        Assert.DoesNotContain("never_called", result.LuaCode);
        var mixed = compiler.Compile("@KOJO intro\n> 开始\n@TEXT title\n    星光", "intro.erk");
        Assert.True(mixed.Success);
        Assert.Equal("星光", Assert.Single(mixed.KojoTexts).Text);
    }

    [Fact]
    public void LayoutAndVisualRoundTripPreserveStaticTextOutsideTheFlowGraph()
    {
        var doc = ErkVisualCodec.FromSource(EraFormatter.Format(Source, "scene.erk", 2), "scene.erk");
        Assert.Single(doc.Sections);
        Assert.Equal(2, doc.Texts.Count);
        var again = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "scene.erk");
        Assert.Equal(doc.Texts, again.Texts);
        Assert.Single(again.Sections);
        Assert.Equal(doc.ParaTranzCount, again.ParaTranzCount);
    }

    [Fact]
    public async Task BundlePreservesTextAndStillReadsOriginalPackages()
    {
        var workspace = EraWorkspace.Create("post");
        workspace.AddBuildString("scripts/start.ers", "return 1");
        var legacy = EraBundle.FromBuildResult(await workspace.BuildAsync()).ToBytes();
        Assert.Equal(1, legacy[4]);
        Assert.Empty(Assert.Single(EraBundle.FromBytes(legacy).Entries).KojoTexts);

        workspace.AddBuildString("kojo/mei/post.erk", "@TEXT note\n    一\n    二");
        var bytes = EraBundle.FromBuildResult(await workspace.BuildAsync()).ToBytes();
        Assert.Equal(2, bytes[4]);
        var package = EraBundle.FromBytes(bytes);
        var note = Assert.Single(package.Entries.SelectMany(entry => entry.KojoTexts));
        Assert.Equal("note", note.Key);
        Assert.Equal("一\n二", note.Text);
        Assert.Equal(1, note.Span.Line);
        Assert.EndsWith("post.erk", note.Span.FilePath);
        Assert.Equal(bytes, package.ToBytes());
    }

    [Theory]
    [InlineData("@TEXT\n    x", 1)]
    [InlineData("@TEXT wrong..key\n    x", 1)]
    [InlineData("@TEXT a\n    // only a comment", 1)]
    [InlineData("@TEXT a\n    x\n@TEXT a\n    y", 3)]
    [InlineData("@TEXT a\n    @DO run()", 2)]
    [InlineData("@KOJO scene\n    @TEXT nested\n        x", 2)]
    public void InvalidBlocksReportTheOffendingLine(string source, int line)
    {
        var result = new EraCompiler().Compile(source, "bad.erk");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Span.Line == line);
    }
}
