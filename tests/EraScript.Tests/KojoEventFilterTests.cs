using EraScript.Ast;
using EraScript.Cli;
using EraScript.Kojo;
using EraScript.Packaging;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoEventFilterTests
{
    private const string Visit = """
        @TAGS("日常", " NTR ", "ntr")
        @EVENT("visit", PRIORITY: 100, ONCE: true)
        @KOJO special
            mei: 特别事件。
        @EVENT("visit", PRIORITY: 50)
        @TAGS("纯爱")
        @KOJO date
            mei: 一起散步。
        @EVENT("visit")
        @KOJO normal
            mei: 普通问候。
        """;

    [Fact]
    public async Task TagsDescribeOneSectionWithoutRegisteringAnExtraHook()
    {
        const string story = """
            @TAGS("纯爱","NTL","后宫")
            @KOJO secret
                mei: 有标签。
            @EVENT("visit", TAGS: ["日常", "营业"])
            @TAGS("早晨", "日常")
            @KOJO main
                @CALL secret
                mei: 结束。
            """;
        var doc = ErkVisualCodec.FromSource(story, "visit.erk");
        Assert.Equal(["纯爱", "NTL", "后宫"], doc.Sections[0].EventTags);
        Assert.Equal(["日常", "营业", "早晨"], doc.Sections[1].EventTags);
        var source = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@TAGS(\"纯爱\", \"NTL\", \"后宫\")", source);
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new Lua.LuaTable());
        var (result, _) = await vm.LoadKojoAsync(source, "visit.erk");
        Assert.Empty(result.Ast!.Declarations.OfType<FunctionDecl>().First().Attributes);
        Assert.Empty(vm.Hooks.GetHooks("TAGS"));
        Assert.Equal(["日常", "营业", "早晨"], Assert.Single(vm.Hooks.GetHooks("Event")).Tags);
        vm.EventFilter.SetEnabled("ntl", false);
        Assert.Equal(1, await vm.InvokeEventAsync("visit"));
        Assert.Equal("结束。", Assert.Single(vm.SayHistory).Text);
        vm.EventFilter.SetEnabled("早晨", false);
        Assert.Equal(0, await vm.InvokeEventAsync("visit"));
    }

    [Theory]
    [InlineData("@TAGS()\n@KOJO start\n    开始。")]
    [InlineData("@TAGS(\" \")\n@KOJO start\n    开始。")]
    [InlineData("@TAGS(\"a\", flag)\n@KOJO start\n    开始。")]
    [InlineData("@TAGS(NAME: \"a\")\n@KOJO start\n    开始。")]
    [InlineData("@TAGS(\"a\")")]
    [InlineData("@TAGS(\"a\")\nfunction helper() { return 1 }")]
    [InlineData("@KOJO start\n    @TAGS(\"a\")\n    开始。")]
    [InlineData("@TAGS(\"a\")\n@FRAGMENT helper\n    开始。")]
    public void TagsDirectiveRequiresATopLevelSectionAndNonemptyStrings(string source)
    {
        var (_, diagnostics) = ErkKojoParser.Parse(source, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }

    [Fact]
    public void SettingsCanDiscoverAllTagsWithoutRunningTheStory()
    {
        var (ast, diagnostics) = ErkKojoParser.Parse("""
            @EVENT("visit", TAGS: "日常")
            @KOJO welcome
                @CHOICE "walk" 散步 [TAGS: "纯爱"]
                    @RANDOM
                        @CASE [TAGS: ["NTR", "ntr", "日常"]]
                            mei: 你好。
            """, "settings.erk");
        Assert.Empty(diagnostics);
        Assert.Equal(["NTR", "日常", "纯爱"], ast!.KojoEventTags);
    }

    [Fact]
    public void GeneratorReadsNormalizedTagsAndKeepsPositionalParameters()
    {
        var (ast, diagnostics) = ErkKojoParser.Parse(Visit, "visit.erk");
        Assert.Empty(diagnostics);
        var hooks = ast!.Declarations.OfType<FunctionDecl>()
            .Select(fn => EraEventHook.FromAttribute(fn.Attributes.Single())).ToArray();
        Assert.Equal("visit", hooks[0].EventId);
        Assert.Equal(["日常", "NTR"], hooks[0].Tags);
        Assert.Equal(["纯爱"], hooks[1].Tags);
        Assert.Empty(hooks[2].Tags);
    }

    [Theory]
    [InlineData("\" \"")]
    [InlineData("[]")]
    [InlineData("[\"a\", 1]")]
    [InlineData("flag")]
    [InlineData("\"a\", TAGS: \"b\"")]
    public void RejectsInvalidTags(string tags)
    {
        var (_, diagnostics) = ErkKojoParser.Parse($"@EVENT(TAGS: {tags})\n@KOJO start\n    开始。", "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100" && d.Message.Contains("TAGS"));
    }

    [Fact]
    public async Task DisabledHooksDoNotConsumeOnceAndReenableWithoutReloadOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(Visit, "visit.erk");
            var special = vm.GetHooks("Event").First();
            Assert.Equal(["日常", "NTR"], special.Tags);
            vm.EventFilter.SetEnabled("ntr", false);
            Assert.Equal(2, vm.GetEligibleHooks("Event").Count);
            Assert.Equal(1, await vm.InvokeHooksAsync("Event", stopOnHandled: true));
            Assert.False(special.HasFired);
            vm.EventFilter.SetEnabled(" Ntr ", true);
            Assert.Equal(1, await vm.InvokeHooksAsync("Event", stopOnHandled: true));
            Assert.True(special.HasFired);
            Assert.DoesNotContain(special, vm.GetEligibleHooks("Event"));
            vm.EventFilter.EnabledByDefault = false;
            Assert.Equal(1, await vm.InvokeHooksAsync("Event"));
            vm.EventFilter.Reset();
            Assert.Equal(1, await vm.InvokeHooksAsync("Event", stopOnHandled: true));
            Assert.Equal(["一起散步。", "特别事件。", "普通问候。", "一起散步。"], vm.SayHistory.Select(s => s.Text));
        }
    }

    [Fact]
    public async Task NamedEventsOnlyFallBackWithinTheirOwnId()
    {
        const string source = Visit + "\n@EVENT(EVENT_ID: \"shop\", PRIORITY: 200)\n@KOJO shop\n    mei: 商店。";
        using var runtime = new EraRuntime();
        runtime.SetCharacter("mei", new Lua.LuaTable());
        await runtime.LoadKojoAsync(source, "visit.erk");
        runtime.EventFilter.SetEnabled("ntr", false);
        Assert.Equal(0, await runtime.InvokeEventAsync("missing"));
        Assert.Equal(1, await runtime.InvokeEventAsync("visit"));
        Assert.Equal(1, await runtime.InvokeEventAsync("shop"));
        Assert.Equal(["一起散步。", "商店。"], runtime.SayHistory.Select(s => s.Text));
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(source, "visit.erk");
            vm.EventFilter.SetEnabled("ntr", false);
            Assert.Equal(0, await vm.InvokeEventAsync("missing"));
            Assert.Equal(1, await vm.InvokeEventAsync("visit"));
            Assert.Equal(1, await vm.InvokeEventAsync("shop"));
            Assert.Equal(["一起散步。", "商店。"], vm.SayHistory.Select(s => s.Text));
        }
    }

    [Fact]
    public async Task FilteringPrecedesPredicatesAndProtectsDirectCalls()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new Lua.LuaTable());
        await vm.LoadKojoAsync(Visit, "visit.erk");
        vm.EventFilter.SetEnabled("日常", false);
        var special = vm.Hooks.GetHooks("Event").First();
        Assert.DoesNotContain(special, vm.Hooks.GetEligibleHooks("Event"));
        Assert.False(Assert.Single(await vm.CallAsync(special.Handler)).Read<bool>());
        Assert.Empty(vm.SayHistory);
        int checks = 0;
        Assert.Equal(1, await vm.Hooks.InvokeAsync(vm.State, "Event",
            predicate: _ => { checks++; return true; }, stopOnHandled: true));
        Assert.Equal(1, checks);
        Assert.Equal("一起散步。", Assert.Single(vm.SayHistory).Text);
        Assert.False(special.HasFired);
    }

    [Fact]
    public async Task EveryEntryToTheSameSectionIsCoveredEvenInABundle()
    {
        const string story = """
            @STATE seen = false
            @TAGS("日常")
            @TALK
            @EVENT("extra", TAGS: "NTR")
            @KOJO extra
                @SET seen = true
                mei: 隐藏事件。
            @DAILY
            @KOJO main
                @CALL extra
                mei: 继续。
                @JUMP extra
            """;
        var build = await EraWorkspace.Create("filtered")
            .AddBuildString("mei.erc", "chara(\"mei\")\n    set_expressions(normal)")
            .AddBuildString("scene.erk", story).BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        var bundle = EraBundle.FromBytes(EraBundle.FromBuildResult(build).ToBytes());
        using var vm = new EraRuntime();
        vm.EventFilter.SetEnabled("NTR", false);
        await vm.LoadBundleAsync(bundle);
        Assert.Equal(0, await vm.Hooks.InvokeAsync(vm.State, "Talk"));
        Assert.Equal(0, await vm.Hooks.InvokeAsync(vm.State, "Event"));
        var main = Assert.Single(vm.Hooks.GetHooks("Daily"));
        Assert.False(Assert.Single(await vm.CallAsync(main.Handler)).Read<bool>());
        Assert.Equal("继续。", Assert.Single(vm.SayHistory).Text);
        Assert.Equal(false, vm.StoryState.Capture()["seen"]);
        var doc = ErkVisualCodec.FromSource(story, "scene.erk");
        var route = ErkVisualCodec.PreviewRoute(doc, "main", eventFilter: vm.EventFilter);
        Assert.Equal("继续。", Assert.Single(route.Lines).Text);
        Assert.Equal(false, route.StoryState["seen"]);
    }

    [Fact]
    public async Task FilteredCasesSkipConditionWeightAndRandomDraw()
    {
        const string story = """
            function check() {
                mei.favor += 1
                return true
            }
            function weight() {
                mei.favor += 10
                return 1
            }
            @TALK
            @KOJO play
                @DO mei.favor = 0
                @RANDOM
                    @CASE [TAGS: ["日常", "NTR"], WHEN: check(), WEIGHT: weight()]
                        mei: 隐藏事件。
                mei: ${mei.favor}
                @RANDOM
                    mei: 甲
                    mei: 乙
            """;
        const string preview = """
            @TALK
            @KOJO play
                @RANDOM
                    @CASE [TAGS: "NTR", WHEN: unknown, WEIGHT: missing]
                        mei: 隐藏事件。
                @RANDOM
                    mei: 甲
                    mei: 乙
            """;
        var doc = ErkVisualCodec.FromSource(preview, "pool.erk");
        Assert.Equal(ErkPreviewStop.UnknownCondition, ErkVisualCodec.PreviewRoute(doc).Stop);
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.UseCoreStd(1);
            vm.SetCharacter("mei", backend.CreateTable());
            vm.EventFilter.SetEnabled("NTR", false);
            await vm.LoadKojoAsync(story, "pool.erk");
            await vm.InvokeHooksAsync("Talk");
            var route = ErkVisualCodec.PreviewRoute(doc, seed: 1, eventFilter: vm.EventFilter);
            Assert.Equal(ErkPreviewStop.End, route.Stop);
            Assert.Equal(["0", Assert.Single(route.Lines).Text], vm.SayHistory.Select(s => s.Text));
            vm.EventFilter.SetEnabled("NTR", true);
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal("隐藏事件。", vm.SayHistory[2].Text);
            Assert.Equal("11", vm.SayHistory[3].Text);
        }
    }

    [Fact]
    public async Task DisabledOptionsAreHiddenBeforeEvaluationAndCannotBeSelected()
    {
        const string menu = """
            @TALK
            @KOJO choose
                @CHOICE "extra" 隐藏路线 [TAGS: ["日常", "NTR"], WHEN: check(), LOCK: check()]
                    mei: 不应播放。
                @CHOICE "date" 一起散步 [TAGS: "纯爱"]
                    mei: 公园。
                mei: 回家。
            """;
        var doc = ErkVisualCodec.FromSource(menu, "menu.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "menu.erk");
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            vm.EventFilter.SetEnabled("ntr", false);
            await vm.LoadKojoAsync(menu, "menu.erk");
            int calls = 0;
            vm.RegisterFunction("ask", (args, _) =>
            {
                calls++;
                var option = Assert.Single(backend.ReadArray(args[0]!));
                Assert.Equal("date", backend.ReadDictionary(option!)["id"]);
                return ValueTask.FromResult<object?>("extra");
            });
            await vm.InvokeHooksAsync("Talk");
            var route = ErkVisualCodec.PreviewRoute(copy, eventFilter: vm.EventFilter);
            Assert.Equal(ErkPreviewStop.Choice, route.Stop);
            Assert.Equal("date", Assert.Single(route.Choices).Id);
            vm.EventFilter.SetEnabled("纯爱", false);
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(1, calls);
            Assert.Equal(["回家。", "回家。"], vm.SayHistory.Select(s => s.Text));
            route = ErkVisualCodec.PreviewRoute(copy, eventFilter: vm.EventFilter);
            Assert.Equal(ErkPreviewStop.End, route.Stop);
            Assert.Equal("回家。", Assert.Single(route.Lines).Text);
        }
    }

    [Fact]
    public async Task PreviewExplainsSkippedSectionsAndLeavesSnapshotsAlone()
    {
        var doc = ErkVisualCodec.FromSource(Visit, "visit.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "visit.erk");
        var filter = new EraEventFilter { EnabledByDefault = false };
        filter.SetEnabled("纯爱", true);
        Assert.Equal(ErkPreviewStop.Filtered, ErkVisualCodec.PreviewRoute(copy, eventFilter: filter).Stop);
        Assert.Equal("一起散步。", Assert.Single(ErkVisualCodec.PreviewRoute(copy, "date", eventFilter: filter).Lines).Text);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "visit.erk");
            var snapshot = Path.Combine(dir.FullName, "after.json");
            await File.WriteAllTextAsync(file, Visit);
            var log = new StringWriter();
            Task<int> Preview(params string[] args) => EraCliRunner.RunAsync(["preview", file, .. args], log, log);
            Assert.Equal(0, await Preview("--disable-tag", "ntr", "--state-out", snapshot));
            Assert.Contains("已跳过 special", log.ToString());
            Assert.DoesNotContain("特别事件。", log.ToString());
            Assert.False(File.Exists(snapshot));
            Assert.Equal(0, await Preview("--only-tag", "NTR", "--only-tag", "日常"));
            Assert.Contains("特别事件。", log.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }
}
