using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoInlineActionTests
{
    private const string Source = """
        @TALK
        @KOJO opening
            @CALL summon(clip: "bell")
        @FRAGMENT summon(clip: string)
            mei: 先听。[-][@VOICE {clip}][@SHOW lin smile left]有人来了。 [ID: arrival]
        """;

    [Fact]
    public async Task InlineCommandsAreTimedDataAndLeaveOneTranslationAndOneUtterance()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var player = new EraDialoguePlayer(backend);
            EraDialoguePlan? plan = null;
            vm.UseSayHandler((req, _) =>
            {
                plan = player.Plan(req.Text, req.Options);
                return ValueTask.CompletedTask;
            });
            var (script, _) = await vm.LoadKojoAsync(Source, "arrival.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Single(vm.SayHistory);
            Assert.Contains("[@VOICE {clip}]", Assert.Single(script.ParaTranzEntries).Original);
            Assert.NotNull(plan);
            Assert.Equal("先听。有人来了。", plan.VisibleText);
            Assert.Equal("arrival", plan.VoiceKey);
            Assert.Equal(["Voice", "Text", "Confirm", "Stage", "Stage", "Text", "Confirm"], plan.Steps.Select(s => s.Kind.ToString()));
            Assert.Equal(EraKojoStageEffect.Voice, plan.Steps[3].Action?.Effect);
            Assert.Equal(["lin", "smile", "left"], plan.Steps[4].Action!.Arguments);
            Assert.Equal("[@SHOW mei]", player.Plan(@"\[@SHOW mei]").VisibleText);
        }
    }

    [Fact]
    public void PreviewShowsVisibleWordsAndProjectsOnlyRegisteredEffects()
    {
        var doc = ErkVisualCodec.FromSource(Source, "arrival.erk");
        var line = Assert.Single(ErkVisualCodec.PreviewRoute(doc).Lines);
        Assert.Equal("先听。[-]有人来了。", line.Text);
        Assert.Equal(["VOICE", "SHOW"], line.Actions.Select(a => a.Directive));
        Assert.Equal("bell", line.Actions[0].Arguments.Single());
        var literal = ErkVisualCodec.FromSource("@KOJO start\n    mei: 请听。[@VOICE bell][@SHOW lin smile left]", "arrival.erk");
        var state = ErkVisualCodec.BuildStageSnapshot(literal, literal.Sections.Single().Blocks.Single().Id);
        Assert.Equal("bell", state.Voice);
        Assert.Equal("left", Assert.Single(state.CharactersOnStage, c => c.Key == "lin").Position);
    }

    [Theory]
    [InlineData("[@DO world.money += 1]")]
    [InlineData("[@SHOW]")]
    [InlineData("[@HIDE actor extra]")]
    [InlineData("[@VOICE get_clip()]")]
    [InlineData("[@VOICE(unknown())]")]
    [InlineData("[@STOP_VOICE x]")]
    [InlineData("[@VOICE unfinished")]
    public void InvalidCommandsFailDuringAuthoring(string tag)
    {
        var (_, diagnostics) = ErkKojoParser.Parse("mei: hello" + tag, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }
}
