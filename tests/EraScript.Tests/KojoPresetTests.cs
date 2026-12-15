using EraScript.Kojo;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoPresetTests
{
    private const string Library = """
        @PRESET focus(actor: string, side: string = "left")
            @MOVE {actor} {side} 0.3
            @CAMERA {side} 1.12 0.35
        """;

    [Fact]
    public async Task PlaybackAndRoundTripUseThePresetSignature()
    {
        const string main = """
            @TALK
            @KOJO opening
                @LET guest = "mei"
                @CALL focus(guest)
            """;
        string text = main + "\n" + Library;
        var compiled = new EraCompiler().Compile(text, "scene.erk");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var doc = ErkVisualCodec.FromSource(text, "scene.erk");
        Assert.True(doc.Sections[1].IsPreset);
        var copy = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@PRESET focus", copy);
        var expected = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(copy, "scene.erk"))
            .Timeline.SelectMany(t => t.Step.StageActions).Select(a => a.Cue).ToArray();
        Assert.Equal(2, expected.Length);
        Assert.Equal("mei", expected[0]?.Target);
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            var events = new List<EraStageCue>();
            new EraSceneCommands(events.Add).InstallToBackend(backend);
            await vm.LoadKojoAsync(text, "scene.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(expected, events);
        }
    }

    [Fact]
    public void ImportedPresetsContributeBoundResourceKeysAtTheirDefinition()
    {
        const string story = """
            @IMPORT { focus } FROM "stage.erk"
            @KOJO enter
                @CALL focus(side: "right", actor: "aria")
            """;
        var doc = ErkVisualCodec.FromSource(story, "enter.erk", fragmentResolver: _ => Library);
        var route = ErkVisualCodec.PreviewRoute(doc);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        var references = ErkVisualCodec.CollectStageResources(doc, route);
        Assert.Contains(references, r => r.Kind == ErkResourceKind.Actor && r.Key == "aria" && r.Line == 2);
        Assert.Contains(references, r => r.Kind == ErkResourceKind.Anchor && r.Key == "right" && r.Line == 3);
    }

    [Fact]
    public async Task ComposedPresetsForwardParametersAcrossLibrariesAndMatchTheTimeline()
    {
        const string library = """
            @PRESET greet(guest: string)
                @CALL focus(guest)
                @CALL focus(side: "right", actor: guest)
            """ + "\n" + Library;
        const string story = """
            @IMPORT { greet } FROM "stage.erk"
            @TALK
            @KOJO opening
                @CALL enter("aria")
            @PRESET enter(actor: string)
                @CALL greet(actor)
            """;
        var compiled = new EraCompiler().Compile(story, "enter.erk", fragmentResolver: _ => library);
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var doc = ErkVisualCodec.FromSource(story, "enter.erk", fragmentResolver: _ => library);
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "enter.erk", fragmentResolver: _ => library);
        var route = ErkVisualCodec.PreviewRoute(copy);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        var cues = route.Timeline.SelectMany(t => t.Step.StageActions).Select(a => a.Cue).ToArray();
        Assert.Equal(4, cues.Length);
        Assert.Equal("aria", cues[0]?.Target);
        var references = ErkVisualCodec.CollectStageResources(copy, route);
        Assert.Contains(references, r => r.Kind == ErkResourceKind.Anchor && r.Key == "left");
        Assert.Contains(references, r => r.Kind == ErkResourceKind.Anchor && r.Key == "right");
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.UseModuleResolver(_ => library);
            var events = new List<EraStageCue>();
            new EraSceneCommands(events.Add).InstallToBackend(backend);
            await vm.LoadKojoAsync(story, "enter.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(cues, events);
        }
    }

    [Fact]
    public void ImportedNarrativeCannotBeCalledFromAPreset()
    {
        const string story = """
            @IMPORT { greet } FROM "stage.erk"
            @KOJO opening
                @CALL enter
            @PRESET enter
                @CALL greet
            """;
        var compiled = new EraCompiler().Compile(story, "enter.erk",
            fragmentResolver: _ => "@FRAGMENT greet\n    > 你好");
        Assert.Contains(compiled.Diagnostics, d => d.Code == "ERA242" && d.Span.Line == 5);
    }

    [Theory]
    [InlineData("@PRESET p")]
    [InlineData("@PRESET p\n    @CALL q\n@PRESET q\n    @CALL p")]
    [InlineData("@PRESET p\n    @CALL missing")]
    [InlineData("@PRESET p\n    @CALL q\n@FRAGMENT q\n    > hello")]
    [InlineData("@PRESET p\n    @CALL q(save())\n@PRESET q(x: string)\n    @CLEAR")]
    [InlineData("@PRESET p\n    @CALL q(x)\n@PRESET q(x: string)\n    @CLEAR")]
    [InlineData("@TALK\n@PRESET p\n    @CLEAR")]
    [InlineData("@PRESET p\n    mei: hi")]
    [InlineData("@PRESET p\n    @DO save()")]
    [InlineData("@PRESET p\n    @CALL p")]
    [InlineData("@PRESET p\n    @MOVE {unknown} left")]
    [InlineData("@PRESET p\n    @MOVE(get_actor(), \"left\")")]
    [InlineData("@PRESET p(who: string = lookup())\n    @MOVE {who} left")]
    public void PresetsOnlyAllowDeclarativeStageActions(string source)
    {
        var result = new EraCompiler().Compile(source, "bad.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA242");
    }
}
