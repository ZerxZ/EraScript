using EraScript.Ast;
using EraScript.Kojo;
using EraScript.Packaging;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoFileTagTests
{
    private const string Chapter = """
        // 整章偏好

        @FILE_TAGS("NTR", "ntr")
        @STATE visits = 0
        @EVENT("visit", ONCE: true)
        @KOJO opening
            @SET visits = visits + 1
            mei: 进门。
        @TAGS("日常", "ntr")
        @TALK
        @KOJO second
            @CALL greeting
        @KOJO greeting
            mei: 你好。
        """;

    [Fact]
    public async Task FileAndSectionTagsComposeAndCanChangeBetweenEvents()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            vm.EventFilter.SetEnabled("ntr", false);
            var (result, _) = await vm.LoadKojoAsync(Chapter, "chapter.erk");
            Assert.Equal(["NTR"], result.Ast!.KojoFileTags);
            Assert.Equal(["NTR", "日常"], result.Ast.KojoEventTags);
            Assert.Equal(["NTR", "日常"], Assert.Single(vm.GetHooks("Talk")).Tags);
            Assert.Equal(["NTR"], result.Ast.Declarations.OfType<FunctionDecl>().Last().EventTags);
            Assert.Equal(0, await vm.InvokeEventAsync("visit"));
            Assert.Equal(0, await vm.InvokeHooksAsync("Talk"));
            Assert.Empty(vm.SayHistory);
            Assert.Equal(0, Convert.ToInt32(vm.StoryState.Capture()["visits"]));
            vm.EventFilter.SetEnabled("NTR", true);
            vm.EventFilter.SetEnabled("日常", false);
            Assert.Equal(1, await vm.InvokeEventAsync("visit"));
            Assert.Equal(0, await vm.InvokeEventAsync("visit"));
            Assert.Equal(0, await vm.InvokeHooksAsync("Talk"));
            vm.EventFilter.Reset();
            Assert.Equal(1, await vm.InvokeHooksAsync("Talk"));
            Assert.Equal(["进门。", "你好。"], vm.SayHistory.Select(s => s.Text));
        }
    }

    [Fact]
    public async Task DisabledOpeningSkipsImplicitMenuAndSideEffectsButKeepsHooks()
    {
        const string story = """
            @FILE_TAGS("NTR")
            @CHOICE "enter" 进入
                mei: 选项。
            @DO unexpected()
            mei: 开场。
            @EVENT("visit")
            @KOJO opening
                mei: 访问。
            """;
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            vm.EventFilter.SetEnabled("ntr", false);
            await vm.LoadKojoAsync(story, "start.erk");
            Assert.Empty(vm.SayHistory);
            Assert.Equal(0, await vm.InvokeEventAsync("visit"));
            vm.EventFilter.Reset();
            Assert.Equal(1, await vm.InvokeEventAsync("visit"));
            Assert.Equal("访问。", Assert.Single(vm.SayHistory).Text);
        }
    }

    [Fact]
    public void PreviewAndRoundTripPreserveTheHeaderAndLocalRestrictions()
    {
        var doc = ErkVisualCodec.FromSource(Chapter, "visit.erk");
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        var source = ErkVisualCodec.ToSource(doc);
        Assert.True(source.IndexOf("@FILE_TAGS", StringComparison.Ordinal) < source.IndexOf("@STATE", StringComparison.Ordinal));
        var copy = ErkVisualCodec.FromSource(source, "visit.erk");
        Assert.Equal(["NTR"], copy.FileTags);
        var filter = new EraEventFilter();
        filter.SetEnabled("ntr", false);
        foreach (var section in copy.Sections)
            Assert.Equal(ErkPreviewStop.Filtered, ErkVisualCodec.PreviewRoute(copy, section.Name, eventFilter: filter).Stop);
        filter.SetEnabled("ntr", true);
        filter.SetEnabled("日常", false);
        Assert.Equal(ErkPreviewStop.End, ErkVisualCodec.PreviewRoute(copy, "opening", eventFilter: filter).Stop);
        Assert.Equal(ErkPreviewStop.Filtered, ErkVisualCodec.PreviewRoute(copy, "second", eventFilter: filter).Stop);
    }

    [Fact]
    public async Task StaticTextAndBundleEntriesKeepFilePreferencesWithoutRemovingTranslations()
    {
        const string text = "@FILE_TAGS(\"NTR\", \"日常\")\n@TEXT letter: 收到来信。";
        var build = await EraWorkspace.Create("preference")
            .AddBuildString("mei.erc", "chara(\"mei\")\n    set_expressions(normal)")
            .AddBuildString("letter.erk", text)
            .AddBuildString("chapter.erk", Chapter)
            .AddBuildString("public.erk", "@TEXT home: 首页")
            .BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        var bytes = EraBundle.FromBuildResult(build).ToBytes();
        Assert.Equal(4, bytes[4]);
        var bundle = EraBundle.FromBytes(bytes);
        var source = build.Units.Single(u => u.VirtualPath == "letter.erk").CompileResult;
        var entry = bundle.Entries.Single(u => u.VirtualPath == "letter.erk");
        Assert.Equal(["NTR", "日常"], entry.KojoFileTags);
        Assert.Equal(source.KojoFileTags, entry.KojoFileTags);
        Assert.Single(source.KojoTexts);
        Assert.Single(entry.KojoTexts);
        using var vm = new EraRuntime();
        vm.EventFilter.SetEnabled("ntr", false);
        Assert.Empty(source.GetVisibleKojoTexts(vm.EventFilter));
        Assert.Empty(entry.GetVisibleKojoTexts(vm.EventFilter));
        Assert.Equal("首页", Assert.Single(bundle.Entries.SelectMany(e => e.GetVisibleKojoTexts(vm.EventFilter))).Text);
        await vm.LoadBundleAsync(bundle);
        Assert.Equal(0, await vm.InvokeEventAsync("visit"));
        vm.EventFilter.Reset();
        Assert.Equal(1, await vm.InvokeEventAsync("visit"));
        Assert.Equal("收到来信。", Assert.Single(entry.GetVisibleKojoTexts(vm.EventFilter)).Text);
        Assert.Single(source.GetVisibleKojoTexts(vm.EventFilter));
    }

    [Fact]
    public async Task ImportedFragmentsUseTheirOwnFileTagsAndDoNotRestrictTheCaller()
    {
        const string library = "@FILE_TAGS(\"NTR\")\n@FRAGMENT secret\n    mei: 秘密。";
        const string story = """
            @IMPORT { secret } FROM "extra.erk"
            @TALK
            @KOJO main
                @CALL secret
                mei: 回家。
            """;
        using var vm = new EraRuntime().UseModuleResolver(_ => library);
        vm.SetCharacter("mei", new Lua.LuaTable());
        vm.EventFilter.SetEnabled("ntr", false);
        await vm.LoadKojoAsync(story, "visit.erk");
        var doc = ErkVisualCodec.FromSource(story, "visit.erk", fragmentResolver: _ => library);
        Assert.Equal("回家。", Assert.Single(ErkVisualCodec.PreviewRoute(doc, eventFilter: vm.EventFilter).Lines).Text);
        await vm.Hooks.InvokeAsync(vm.State, "Talk");
        Assert.Equal("回家。", Assert.Single(vm.SayHistory).Text);
        vm.EventFilter.Reset();
        await vm.Hooks.InvokeAsync(vm.State, "Talk");
        Assert.Equal(["回家。", "秘密。", "回家。"], vm.SayHistory.Select(s => s.Text));
    }

    [Theory]
    [InlineData("@FILE_TAGS()")]
    [InlineData("@FILE_TAGS(\"  \")")]
    [InlineData("@FILE_TAGS(flag)")]
    [InlineData("@FILE_TAGS(\"a\")\n@FILE_TAGS(\"b\")")]
    [InlineData("@STATE seen = false\n@FILE_TAGS(\"NTR\")")]
    [InlineData("@KOJO start\n    @FILE_TAGS(\"NTR\")")]
    [InlineData("@FILE_TAGS(\"a\") @EVENT(\"visit\")")]
    public void RejectsEmptyDynamicRepeatedAndMisplacedFileTags(string header)
    {
        var (_, diagnostics) = ErkKojoParser.Parse(header + "\n@KOJO main\n    你好。", "invalid.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }
}
