using EraScript.Cli;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoStoryStateTests
{
    internal const string First = """
        @STATE visits = 0
        @STATE newGuest = true
        @STATE place = "门口"
        @TALK
        @KOJO opening
            @CALL enter
            mei: {place} 第{visits}次
        @FRAGMENT enter
            @SET visits = visits + 1
            @SET place = "店内"
            @SET newGuest = false
        """;

    internal const string Later = """
        @STATE visits = 0
        @STATE newGuest = true
        @EVENT
        @KOJO next
            @IF newGuest
                mei: 初次见面
            @ELSE
                @SET visits = visits + 1
                mei: 欢迎回来，第{visits}次
        """;

    [Fact]
    public async Task ChaptersShareOnlyDeclaredProgressAndCanResumeOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            Assert.Empty(vm.StoryState.Capture());
            await vm.LoadKojoAsync(First, "start.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal("店内 第1次", Assert.Single(vm.SayHistory).Text);
            var saved = vm.StoryState.Capture();
            Assert.Equal(false, saved["newGuest"]);
            Assert.Equal("店内", saved["place"]);
            await vm.LoadKojoAsync(Later, "later.erk");
            await vm.InvokeHooksAsync("Event");
            Assert.Equal("欢迎回来，第2次", vm.SayHistory[^1].Text);
            vm.StoryState.Reset();
            await vm.InvokeHooksAsync("Event");
            Assert.Equal("初次见面", vm.SayHistory[^1].Text);
            vm.StoryState.Restore(saved);
            Assert.Throws<ArgumentException>(() => vm.StoryState.Restore(new Dictionary<string, object>
                { ["visits"] = 99, ["newGuest"] = "bad" }));
            await vm.InvokeHooksAsync("Event");
            Assert.Equal("欢迎回来，第2次", vm.SayHistory[^1].Text);
        }
    }

    [Fact]
    public async Task DynamicWritesCannotReplaceProgressWithAnotherType()
    {
        const string story = """
            @STATE title = "guest"
            @TALK
            @KOJO opening(value)
                @SET title = value
            """;
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            await vm.LoadKojoAsync(story, "start.erk");
            await vm.InvokeHooksAsync("Talk", ["regular"]);
            Assert.Equal("regular", vm.StoryState.Capture()["title"]);
            var error = await Record.ExceptionAsync(async () => await vm.InvokeHooksAsync("Talk", [false]));
            Assert.NotNull(error);
            Assert.Equal("regular", vm.StoryState.Capture()["title"]);
        }
    }

    [Fact]
    public async Task APreviewSnapshotCanSeedAnotherChapterAndANewRuntime()
    {
        var doc = ErkVisualCodec.FromSource(First, "start.erk");
        var copy = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@STATE visits = 0", copy);
        var first = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(copy, "start.erk"));
        Assert.Equal("店内 第1次", Assert.Single(first.Lines).Text);
        var second = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(Later, "later.erk"), storyState: first.StoryState);
        Assert.Equal("欢迎回来，第2次", Assert.Single(second.Lines).Text);
        Assert.Equal(1L, first.StoryState["visits"]);
        Assert.Equal("店内", second.StoryState["place"]);
        using var vm = new EraRuntime();
        vm.StoryState.Restore(first.StoryState);
        await vm.LoadKojoAsync(Later, "later.erk");
        Assert.Equal(false, vm.StoryState.Capture()["newGuest"]);
    }

    [Theory]
    [InlineData("@STATE x = random()")]
    [InlineData("@STATE x = null")]
    [InlineData("@STATE x = 1\n@STATE x = 1")]
    [InlineData("@KOJO start\n    @STATE x = 2")]
    [InlineData("@STATE x = 1\n@KOJO start(x: int)\n    > hi")]
    [InlineData("@STATE x = 1\n@KOJO start\n    @LET x = 0")]
    [InlineData("@STATE x = 1\n@KOJO start\n    @SET x = false")]
    public void InvalidStateIsDiagnosed(string source)
    {
        var result = new EraCompiler().Compile(source, "bad.erk");
        Assert.False(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public async Task PreviewCommandPublishesOnlyCompletedChapters()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string first = Path.Combine(dir.FullName, "first.erk"), later = Path.Combine(dir.FullName, "later.erk");
            string saved = Path.Combine(dir.FullName, "first.json"), output = Path.Combine(dir.FullName, "second.json");
            await File.WriteAllTextAsync(first, First);
            await File.WriteAllTextAsync(later, Later);
            using var log = new StringWriter();
            Task<int> Preview(params string[] args) => EraCliRunner.RunAsync(["preview", .. args], log, log);
            Assert.Equal(0, await Preview(first, "--state-out", saved));
            var original = await File.ReadAllTextAsync(saved);
            Assert.Equal(0, await Preview(later, "--state-in", saved, "--state-out", output));
            var second = EraStorySnapshot.FromJson(await File.ReadAllTextAsync(output));
            Assert.Equal(2L, second["visits"]);
            Assert.Equal("店内", second["place"]);
            Assert.Equal(0, await Preview(later, "--state-in", saved, "--set", "visits=9", "--state-out", output));
            Assert.Equal(10L, EraStorySnapshot.FromJson(await File.ReadAllTextAsync(output))["visits"]);
            Assert.NotEqual(0, await Preview(later, "--state-in", saved, "--state-out", saved));
            await File.WriteAllTextAsync(later, "@KOJO wait\n    @CHOICE \"go\" 继续\n        > 你好");
            Assert.Equal(0, await Preview(later, "--state-out", saved));
            Assert.Contains("未写入", log.ToString());
            await File.WriteAllTextAsync(output, """{"bad":null}""");
            Assert.NotEqual(0, await Preview(later, "--state-in", output, "--state-out", saved));
            Assert.Equal(original, await File.ReadAllTextAsync(saved));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"v\":1,\"v\":2}")]
    [InlineData("{\"v\":{}}")]
    [InlineData("{\"v\":1e999}")]
    public void SnapshotsRequireUniqueScalarValues(string json) =>
        Assert.Throws<ArgumentException>(() => EraStorySnapshot.FromJson(json));

    [Fact]
    public async Task ConflictingDefaultsAreRejectedAcrossTheWorkspace()
    {
        var build = await EraWorkspace.Create("story")
            .AddBuildString("a.erk", First)
            .AddBuildString("b.erk", Later.Replace("visits = 0", "visits = 1")).BuildAsync();
        Assert.Contains("visits", Assert.Single(build.Diagnostics, d => d.Code == "ERA243").Message);
    }
}
