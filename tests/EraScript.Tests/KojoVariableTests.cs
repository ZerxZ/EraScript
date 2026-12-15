using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoVariableTests
{
    [Fact]
    public async Task LocalsShadowOnlyInsideTheirBlockAndCallsDoNotCaptureTheCaller()
    {
        const string source = """
            @TALK
            @KOJO opening
                @LET cups = 1
                @LET guest = "月"
                @IF cups == 1
                    @SET cups = cups + 1
                    @LET guest = "星"
                    mei: {guest} {cups}
                    @CALL visit(guest)
                mei:
                    @LET guest = "店长"
                    {guest} {cups}
                @JUMP #finish
                @LABEL finish
                mei: {guest} {cups}
            @FRAGMENT visit(person: string)
                @LET cups = 3
                mei: {person} {cups}
            """;
        string[] expected = ["星 2", "星 3", "店长 2", "月 2"];
        var result = new EraCompiler().Compile(source, "shop.erk");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var doc = ErkVisualCodec.FromSource(source, "shop.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "shop.erk");
        var route = ErkVisualCodec.PreviewRoute(copy);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(expected, route.Lines.Select(x => x.Text));
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(source, "shop.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(expected, vm.SayHistory.Select(x => x.Text));
        }
    }

    [Theory]
    [InlineData("@SET unknown = 2")]
    [InlineData("@SET guest = 1")]
    [InlineData("@LET guest = 1")]
    [InlineData("@LET a = 1\n    @LET a = 2")]
    [InlineData("@LET a = later\n    @LET later = 1")]
    [InlineData("@IF true\n        @LET b = true\n    @IF b\n        > 过期")]
    [InlineData("@LABEL start\n    @LET x = 1")]
    [InlineData("@LET count")]
    public void InvalidBindingsAreDiagnosed(string body)
    {
        var result = new EraCompiler().Compile("@KOJO start(guest: string)\n    " + body, "shop.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA240");
    }

    [Theory]
    [InlineData("@IF 1", 2)]
    [InlineData("@IF", 2)]
    [InlineData("@IF:", 2)]
    [InlineData("@IF (n = 1) == 1", 2)]
    [InlineData("@IF false\n        > no\n    @ELSEIF \"text\"", 4)]
    [InlineData("@IF ok = true", 2)]
    [InlineData("@WHILE !2", 2)]
    [InlineData("@LET count = 1\n    @IF true && count", 3)]
    [InlineData("@RANDOM\n        @CASE [WHEN: 1]", 3)]
    [InlineData("@MATCH n\n        @CASE 2 WHEN 1", 3)]
    [InlineData("@CHOICE \"fly\" 飞 [WHEN: true && 2]", 2)]
    [InlineData("@CHOICE \"fly\" 飞 [LOCK: !1]", 2)]
    public void NonBooleanConditionsPointToTheirSourceLine(string code, int line)
    {
        var result = new EraCompiler().Compile($"@KOJO start\n    {code}\n            > hello", "shop.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA241" && d.Span.Line == line);
    }

    [Fact]
    public async Task EachIterationHasFreshLocalsAndThePreviewRemainsBounded()
    {
        const string text = """
            @TALK
            @KOJO opening
                @LET n = 0
                @WHILE n < 5
                    @SET n = n + 1
                    @LET value = n + 1
                    @IF n == 1
                        @CONTINUE
                    mei: {value}
                    @IF n == 3
                        @BREAK
                mei: {n}
            """;
        var doc = ErkVisualCodec.FromSource(text, "loop.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "loop.erk");
        string[] expected = ["3", "4", "3"];
        var route = ErkVisualCodec.PreviewRoute(copy);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(expected, route.Lines.Select(x => x.Text));
        Assert.Equal(ErkPreviewStop.Limit, ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(
            "@KOJO opening\n    @WHILE true\n        @CONTINUE", "loop.erk")).Stop);
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(text, "loop.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(expected, vm.SayHistory.Select(x => x.Text));
        }
    }

    [Fact]
    public void UnknownHostValuesStayDynamicAndPreviewNeverExecutesCode()
    {
        const string text = "@KOJO start\n    @IF can_visit\n        @LET fee = calculate()\n        > {fee}";
        Assert.True(new EraCompiler().Compile(text, "shop.erk").Success);
        var doc = ErkVisualCodec.FromSource(text, "shop.erk");
        Assert.Equal(ErkPreviewStop.UnknownCondition, ErkVisualCodec.PreviewRoute(doc).Stop);
        Assert.Equal(ErkPreviewStop.Unsupported, ErkVisualCodec.PreviewRoute(doc,
            values: new Dictionary<string, object?> { ["can_visit"] = true }).Stop);
    }
}
