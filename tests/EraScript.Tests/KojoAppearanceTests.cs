using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoAppearanceTests
{
    [Fact]
    public async Task FaceAndLookKeepTheOtherAttributesAcrossBackendsAndSaves()
    {
        const string script = """
            @TALK
            @KOJO dress
                @CALL dress_for("mei", "apron")
                @FACE mei happy
            @FRAGMENT dress_for(actor: string, outfit: string)
                @LOOK {actor} {outfit} 0.4
            """;
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            var events = new List<EraStageCue>();
            new EraSceneCommands(events.Add).InstallToBackend(backend);
            await vm.LoadKojoAsync(script, "dress.erk");
            await vm.InvokeHooksAsync("Talk");
            var player = new EraDialoguePlayer(backend);
            var changes = player.Plan("[@LOOK mei apron 0.4][@FACE mei happy]早。");
            Assert.Equal(events, changes.Steps.SelectMany(step => step.StageActions).Select(a => a.Cue!));
            Assert.Equal(0.18, events[1].Seconds);

            var stage = new EraStageTimeline();
            await stage.PlayAsync(player.Plan("[@SHOW mei normal left]来了。"), null, null, (_, _) => ValueTask.CompletedTask);
            await stage.PlayAsync(changes, "mei", null, (_, _) => ValueTask.CompletedTask);
            var actor = new EraStageActor("happy", "left", true) { Appearance = "apron" };
            Assert.Equal(actor, stage.Current.Actors["mei"]);
            var json = stage.Capture("cafe", "v1", 2).ToJson();
            Assert.True(EraStageBookmark.TryRead(json, "cafe", "v1", 2, out var saved));
            Assert.Equal(actor, saved.State.Actors["mei"]);
            Assert.True(stage.TryRollback());
            Assert.Equal(new EraStageActor("normal", "left"), stage.Current.Actors["mei"]);
            foreach (var cue in events) stage.Commit(cue);
            Assert.Equal(actor with { IsSpeaking = false }, stage.Current.Actors["mei"]);
            var returned = stage.Current.Project(player.Plan("[@HIDE mei][@SHOW mei]回来了。"));
            Assert.Equal(new EraStageActor(), returned.Actors["mei"]);
        }
    }

    [Fact]
    public void ScanResolvesDialogueExpressionsAndKeepsHiddenLooks()
    {
        var doc = ErkVisualCodec.FromSource("""
            @ALIAS 店员 = mei.smile
            @KOJO intro
                @SHOW mei normal left
                @LOOK mei apron
                店员: 早。[@FACE mei happy 0.2 & @CAMERA left]
                @IF false
                    @LOOK mei coat
                    mei.shy: 晚安。
            """, "intro.erk");
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        var keys = ErkVisualCodec.CollectStageResources(doc);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Expression, "smile", "intro.erk", 5), keys);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Expression, "happy", "intro.erk", 5), keys);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Expression, "shy", "intro.erk", 8), keys);
        Assert.Contains(new ErkResourceReference(ErkResourceKind.Appearance, "coat", "intro.erk", 7), keys);
        var stage = ErkVisualCodec.BuildStageSnapshot(doc, doc.Sections.Single().Blocks[2].Id);
        Assert.Equal("happy", stage.Expression);
        var actor = Assert.Single(stage.CharactersOnStage);
        Assert.Equal("apron", actor.Appearance);
        Assert.Equal("left", actor.Position);
        Assert.Equal(0.2, actor.AppearanceSeconds);
    }

    [Theory]
    [InlineData("@LOOK mei apron -2")]
    [InlineData("mei: [@FACE mei smile & @LOOK mei coat]好。")]
    [InlineData("mei: [@HIDE_ALL & @FACE mei smile]好。")]
    [InlineData("mei: [@FACE mei smile NaN]好。")]
    public void RejectsConflictsAndInvalidDurations(string code)
    {
        var (_, errors) = ErkKojoParser.Parse(code, "face.erk");
        Assert.Contains(errors, d => d.Code == "ERA100");
    }
}
