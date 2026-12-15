using EraScript.Cli;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoBlockingTests
{
    [Fact]
    public async Task ReusableShotsAreIdenticalAcrossBackendsAndInlinePlans()
    {
        const string script = """
            @TALK
            @KOJO opening
                @CALL focus("mei", side: "right")
                @CAMERA center
            @FRAGMENT focus(actor: string, side: string, zoom: string = "1.25")
                @MOVE {actor} {side} 0.4
                @CAMERA {side} {zoom} 0.3
            """;
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            var events = new List<EraStageCue>();
            new EraSceneCommands(events.Add).InstallToBackend(backend);
            await vm.LoadKojoAsync(script, "focus.erk");
            await vm.InvokeHooksAsync("Talk");
            var player = new EraDialoguePlayer(backend);
            const string text = "[@MOVE mei right 0.4 & @CAMERA right 1.25 0.3]好。";
            var plan = player.Plan(text);
            Assert.Equal(events.Take(2), plan.Steps.First().StageActions.Select(action => action.Cue));
            Assert.Equal(new EraStageCamera(), events[2].Camera);
            var stage = new EraStageTimeline();
            await stage.PlayAsync(player.Plan("[@SHOW mei smile left & @SHOW jo calm center]早。"),
                null, null, (_, _) => ValueTask.CompletedTask);
            await stage.PlayAsync(plan, "mei", null, (_, _) => ValueTask.CompletedTask);
            Assert.Equal("right", stage.Current.Actors["mei"].Position);
            Assert.Equal("smile", stage.Current.Actors["mei"].Expression);
            Assert.Equal("center", stage.Current.Actors["jo"].Position);
            Assert.Equal(new EraStageCamera("right", 1.25), stage.Current.Camera);
            var json = stage.Capture("opening", "r1", 2).ToJson();
            Assert.True(EraStageBookmark.TryRead(json, "opening", "r1", 2, out var saved));
            Assert.Equal(stage.Current.Camera, saved.State.Camera);
            Assert.Equal("right", saved.State.Actors["mei"].Position);
            Assert.True(stage.TryRollback());
            Assert.Equal(new EraStageCamera(), stage.Current.Camera);
            Assert.Equal("left", stage.Current.Actors["mei"].Position);
            foreach (var cue in events) stage.Commit(cue);
            Assert.Equal("right", stage.Current.Actors["mei"].Position);
            Assert.Equal(new EraStageCamera(), stage.Current.Camera);
        }
    }

    [Theory]
    [InlineData("@CAMERA left 0")]
    [InlineData("@CAMERA center NaN")]
    [InlineData("@MOVE mei right -1")]
    [InlineData("mei: [@CAMERA left & @CAMERA right]你好")]
    [InlineData("mei: [@MOVE mei left & @ANIMATE mei nod]你好")]
    [InlineData("mei: [@MOVE mei left & @HIDE_ALL]你好")]
    public void InvalidShotsAreRejected(string line)
    {
        var (_, diagnostics) = ErkKojoParser.Parse(line, "shot.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }

    [Fact]
    public void StaticShotsIncludeUnselectedBranchesAndResolvedFragmentArguments()
    {
        const string script = """
            @IMPORT { focus } FROM "./focus.erk"
            @ALIAS 店主 = mei.smile
            @KOJO start
                @SHOW mei smile left
                @CALL focus("mei", "right")
                店主: [@MOVE mei center 0.4 & @CAMERA center 1.15 0.2]你好。 [VOICE: hello]
                @IF false
                    @SCENE missing fade
                    jo: [@ANIMATE jo nod]等等。
                @CHOICE 离开
                    @BGM "road"
            """;
        const string preset = "@FRAGMENT focus(actor: string, side: string)\n    @MOVE {actor} {side}\n    @CAMERA {side} 1.1";
        var doc = ErkVisualCodec.FromSource(script, "start.erk", fragmentResolver: _ => preset);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        var route = ErkVisualCodec.PreviewRoute(doc);
        var refs = ErkVisualCodec.CollectStageResources(doc, route);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Position, "right", "./focus.erk", 2), refs);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Anchor, "right", "./focus.erk", 3), refs);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Background, "missing", "start.erk", 8), refs);
        Assert.Contains(refs, r => r is { Kind: ErkResourceKind.Motion, Key: "nod" });
        Assert.Contains(refs, r => r is { Kind: ErkResourceKind.Music, Key: "road" });
        Assert.Contains(refs, r => r is { Kind: ErkResourceKind.Voice, Key: "hello" });
        Assert.DoesNotContain(refs, r => r.Key.Contains('{') || r.Key == "店主");
        Assert.Equal(0.4, route.Timeline.Single(t => t.Step.Kind == EraDialogueStepKind.Parallel).Duration);
        var stage = ErkVisualCodec.BuildStageSnapshot(doc, doc.Sections.Single().Blocks[2].Id);
        Assert.Equal("center", Assert.Single(stage.CharactersOnStage).Position);
        Assert.Equal(1.15, stage.CameraZoom);
        Assert.Equal(0.2, stage.CameraSeconds);
    }

    [Fact]
    public async Task ResourceManifestChecksOnlyDeclaredGroupsWithoutStartingLua()
    {
        var dir = Directory.CreateTempSubdirectory("resources");
        try
        {
            string path = Path.Combine(dir.FullName, "test.erk");
            string manifest = Path.Combine(dir.FullName, "resources.json");
            await File.WriteAllTextAsync(path, "@KOJO start\n    mei: 好。 [ID: optional]\n    @IF false\n        @SCENE yard fade");
            using var error = new StringWriter();
            async Task<int> Check(string json)
            {
                await File.WriteAllTextAsync(manifest, json);
                return await EraCliRunner.RunAsync(["preview", path, "--resources", manifest], TextWriter.Null, error);
            }
            Assert.Equal(0, await Check("""{"Background":["yard"],"Voice":[]}"""));
            Assert.Equal(1, await Check("""{"Background":[]}"""));
            Assert.Contains("test.erk:4", error.ToString());
            Assert.Contains("Background yard", error.ToString());
            Assert.Equal(1, await Check("""{"Backgrund":[]}"""));
            Assert.Equal(1, await Check("""{"999":[]}"""));
            Assert.Equal(1, await Check("""{"Actor":["mei","mei"]}"""));
        }
        finally { dir.Delete(recursive: true); }
    }
}
