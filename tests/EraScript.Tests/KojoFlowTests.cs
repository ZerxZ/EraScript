using EraScript.Cli;
using EraScript.Diagnostics;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoFlowTests
{
    [Fact]
    public void DirectCallsAndJumpsReportTheCycleAtTheClosingEdge()
    {
        const string text = """
            @KOJO opening
                @CALL greet
            @FRAGMENT greet
                mei: 你好
                @JUMP opening
            """;
        var compiled = new EraCompiler().Compile(text, "cycle.erk");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var diagnostic = Assert.Single(compiled.Diagnostics, d => d.Code == "ERA244");
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(5, diagnostic.Span.Line);
        Assert.Contains("opening → greet → opening", diagnostic.Message);
        var doc = ErkVisualCodec.FromSource(text, "cycle.erk");
        Assert.Equal(ErkPreviewStop.Limit, ErkVisualCodec.PreviewRoute(doc).Stop);
    }

    [Theory]
    [InlineData("@LABEL wait\n    @JUMP #wait", "wait → wait")]
    [InlineData("@LABEL a\n    @JUMP #b\n    @LABEL b\n    @JUMP #a", "a → b → a")]
    [InlineData("@LABEL a\n    mei: hi\n    @LABEL b\n    @JUMP #a", "a → b → a")]
    public void DirectLabelCyclesAreCheckedBeforeDispatchIsLowered(string body, string route)
    {
        var result = new EraCompiler().Compile("@KOJO start\n    " + body, "story.erk");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Contains(route, Assert.Single(result.Diagnostics, d => d.Code == "ERA244").Message);
    }

    [Theory]
    [InlineData("@LABEL a\n    @IF again\n        @JUMP #a\n    mei: end")]
    [InlineData("@LABEL a\n    @CHOICE \"again\" 重来\n        @JUMP #a\n    @CHOICE \"stop\" 离开\n        @RETURN")]
    [InlineData("@IF again\n        @JUMP start\n    mei: hi")]
    [InlineData("@IF done\n        @RETURN\n    @JUMP start")]
    [InlineData("@CALL greet\n    @CALL greet\n@FRAGMENT greet\n    mei: hi")]
    [InlineData("@JUMP #finish\n    @LABEL finish\n    mei: hi")]
    [InlineData("@WHILE again\n        @BREAK\n    mei: hi")]
    public void ConditionalExitsAndSharedFragmentsDoNotTriggerFlowWarnings(string body)
    {
        var result = new EraCompiler().Compile("@KOJO start\n    " + body, "story.erk");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "ERA244" or "ERA245");
    }

    [Theory]
    [InlineData("@JUMP #finish\n    mei: never\n    @LABEL finish\n    mei: end", 3)]
    [InlineData("@JUMP finish\n    mei: never\n@KOJO finish\n    mei: end", 3)]
    [InlineData("mei: end\n    @RETURN\n    mei: never\n    mei: also never", 4)]
    [InlineData("@IF true\n        mei: end\n        @RETURN\n    @ELSE\n        @RETURN\n    mei: never", 7)]
    [InlineData("@WHILE true\n        @BREAK\n        mei: never\n    mei: end", 4)]
    public async Task UnreachableDialogueIsReportedOnceAndDoesNotBreakPlayback(string body, int line)
    {
        string text = "@TALK\n@KOJO start\n    " + body;
        var compiled = new EraCompiler().Compile(text, "shop.erk");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        Assert.Equal(line + 1, Assert.Single(compiled.Diagnostics, d => d.Code == "ERA245").Span.Line);
        Assert.Equal("end", Assert.Single(ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(text, "shop.erk")).Lines).Text);
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(text, "shop.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal("end", Assert.Single(vm.SayHistory).Text);
        }
    }

    [Fact]
    public async Task PreviewReportsFlowWarningsWithFileAndLineWithoutFailingACompletedRoute()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(dir.FullName, "chapter.erk");
            await File.WriteAllTextAsync(file, "@KOJO start\n    @RETURN\n    > hidden");
            using var error = new StringWriter();
            Assert.Equal(0, await EraCliRunner.RunAsync(["preview", file], TextWriter.Null, error));
            Assert.Contains("chapter.erk:3 ERA245", error.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }
}
