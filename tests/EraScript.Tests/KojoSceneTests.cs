using EraScript.Attributes;
using EraScript.Cli;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoSceneTests
{
    [Fact]
    public async Task GeneratedDirectionsUseTheSameDefaultsAsInlineActions()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            var events = new List<EraStageCue>();
            new EraSceneCommands(events.Add).InstallToBackend(backend);
            await vm.LoadKojoAsync("""
                @TALK
                @KOJO opening
                    @SCENE harbor
                    @CALL arrive("mei")
                @FRAGMENT arrive(who: string)
                    @ANIMATE {who} nod
                """, "opening.erk");
            await vm.InvokeHooksAsync("Talk");
            var plan = new EraDialoguePlayer(backend).Plan("[@SCENE harbor & @ANIMATE mei nod]早");
            Assert.Equal(events, plan.Steps.First().StageActions.Select(action => action.Cue));
            Assert.Equal(new EraStageCue(EraKojoStageEffect.ChangeScene, "harbor", "cut", 0), events[0]);
            Assert.Equal(new EraStageCue(EraKojoStageEffect.AnimateCharacter, "mei", "nod", 0.3), events[1]);
        }
    }

    [Theory]
    [InlineData("@ANIMATE mei nod -1")]
    [InlineData("@SCENE dock cut 1")]
    [InlineData("@SCENE dock fade NaN")]
    [InlineData("mei: [@ANIMATE mei nod 1e5]")]
    [InlineData("mei: [@ANIMATE mei nod & @HIDE mei]")]
    [InlineData("mei: [@SCENE park & @SCENE shop]")]
    public void InvalidCommandsHaveSourceDiagnostics(string text)
    {
        var (_, errors) = ErkKojoParser.Parse(text, "bad.erk");
        Assert.Contains(errors, d => d.Code == "ERA100");
    }

    [Fact]
    public async Task RestoreChecksTheRouteAndDoesNotSaveUndoHistoryOrTransientEffects()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var stage = new EraStageTimeline();
        stage.Commit(new(EraKojoStageEffect.ChangeScene, "shop", "cut", 0));
        await stage.PlayAsync(player.Plan("第一句"), "mei", "smile", (_, _) => ValueTask.CompletedTask);
        stage.Commit(new(EraKojoStageEffect.ChangeScene, "street", "cut", 0));
        Assert.Equal("street", stage.Current.Background);
        await stage.PlayAsync(player.Plan("[@SCENE dock fade & @ANIMATE mei nod]你好"), "mei", null,
            (_, _) =>
            {
                Assert.Throws<InvalidOperationException>(() => stage.Capture("a", "1", 1));
                return ValueTask.CompletedTask;
            });
        string json = stage.Capture("a", "1", 2).ToJson();
        Assert.DoesNotContain("nod", json);
        Assert.True(EraStageBookmark.TryRead(json, "a", "1", 2, out var saved));
        var resumed = new EraStageTimeline(initial: saved.State);
        Assert.False(resumed.CanRollback);
        Assert.Equal(2, saved.NextLine);
        Assert.Equal("dock", resumed.Current.Background);
        Assert.Equal("你好", resumed.Current.Text);
        Assert.Equal("smile", resumed.Current.Actors["mei"].Expression);
        Assert.False(EraStageBookmark.TryRead(json, "b", "1", 2, out _));
        Assert.False(EraStageBookmark.TryRead(json, "a", "2", 2, out _));
        Assert.False(EraStageBookmark.TryRead(json, "a", "1", 1, out _));
        Assert.False(EraStageBookmark.TryRead(json[..^1], "a", "1", 2, out _));
        Assert.False(EraStageBookmark.TryRead(json.Replace("\"Actors\":", "\"Missing\":"), "a", "1", 2, out _));
        Assert.False(EraStageBookmark.TryRead(json.Replace("\"Text\":", "\"Missing\":"), "a", "1", 2, out _));
        Assert.False(EraStageBookmark.TryRead(json.Replace("\"Version\":1", "\"Version\":0"), "a", "1", 2, out _));
        Assert.True(stage.TryRollback());
        Assert.Equal("shop", stage.Current.Background);
        stage.Seal();
        Assert.Throws<InvalidOperationException>(() => stage.Capture("a", "1", 1));
        await stage.PlayAsync(player.Plan("秘密") with { IncludeInBacklog = false }, null, null, (_, _) => ValueTask.CompletedTask);
        Assert.Throws<InvalidOperationException>(() => stage.Capture("a", "1", 2));
    }

    [Fact]
    public async Task TimelineFollowsSelectedRouteKeepsSourceLocationsAndEscapesHtml()
    {
        const string source = """
            @IMPORT { enter } FROM "./enter.erk"
            @KOJO opening
                @CALL enter("shop")
                @WAIT 0.5
                @CHOICE "ship" 乘船
                    mei: [@SCENE dock fade 0.8 & @ANIMATE mei nod 0.4]<script>alert(1)</script> [AUTO: true]
                @CHOICE "foot" 步行
                    mei: 另一条路
            """;
        const string library = "@FRAGMENT enter(place: string)\n    @SCENE {place} fade 0.2";
        var doc = ErkVisualCodec.FromSource(source, "book.erk", fragmentResolver: _ => library);
        var route = ErkVisualCodec.PreviewRoute(doc, picks: ["ship"]);
        Assert.Equal([0.2, 0.5, 0.8, 0], route.Timeline.Select(item => item.Duration));
        Assert.EndsWith("enter.erk", route.Timeline[0].FilePath);
        Assert.Equal("shop", route.Timeline[0].Step.Action!.Cue!.Target);
        Assert.Equal(6, route.Timeline[2].Line);
        var snapshot = ErkVisualCodec.BuildStageSnapshot(doc, doc.Sections.Single().Blocks.Last().Choices![0].Blocks[0].Id);
        Assert.Equal("dock", snapshot.Background);
        Assert.Equal(0.8, snapshot.TransitionSeconds);
        Assert.Equal("nod", Assert.Single(snapshot.CharactersOnStage).Motion);

        var dir = Directory.CreateTempSubdirectory("timeline");
        try
        {
            string path = Path.Combine(dir.FullName, "book.erk");
            string output = Path.Combine(dir.FullName, "report.html");
            await File.WriteAllTextAsync(path, source);
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "enter.erk"), library);
            using var error = new StringWriter();
            int exit = await EraCliRunner.RunAsync(["preview", path, "--choose", "ship", "--timeline", output], TextWriter.Null, error);
            Assert.True(exit == 0, error.ToString());
            string html = await File.ReadAllTextAsync(output);
            Assert.Contains("1.5 s", html);
            Assert.Contains("&lt;script&gt;", html);
            Assert.DoesNotContain("<script>", html);
            Assert.DoesNotContain("另一条路", html);
            Assert.Equal(1, await EraCliRunner.RunAsync(["preview", path, "--timeline", path], TextWriter.Null, error));
            Assert.Equal(source, await File.ReadAllTextAsync(path));
        }
        finally { dir.Delete(recursive: true); }
    }
}
