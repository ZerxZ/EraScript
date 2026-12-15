using EraScript.Parsing;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoLabelTests
{
    private const string Source = """
        @ALIAS 店长 = mei.smile

        @FRAGMENT welcome(guest: string)
            店长:
                早安，{guest}。
                .normal: 稍等。
                请坐。
            @JUMP #结束
            mei: 不应出现。
            @LABEL 结束
            店长: 这边请。

        @TALK
        @KOJO opening
            @IF true
                @JUMP #结束
            mei: 跳过。
            @LABEL 结束
            @CALL welcome("小星")
            mei: 再见。
        """;

    [Fact]
    public async Task ForwardJumpsStayLocalAndReturnToCaller()
    {
        string[] expected = ["早安，小星。", "稍等。", "请坐。", "这边请。", "再见。"];
        var doc = ErkVisualCodec.FromSource(Source, "port.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "port.erk");
        Assert.True(copy.Sections[0].IsFragment);
        var route = ErkVisualCodec.PreviewRoute(copy);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(expected, route.Lines.Select(x => x.Text));
        Assert.Equal(["smile", "normal", "smile", "smile", "normal"], route.Lines.Select(x => x.Expression));
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(Source, "port.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(expected, vm.SayHistory.Select(x => x.Text));
            Assert.Equal(route.Lines.Select(x => x.Expression), vm.SayHistory.Select(x => x.Expression));
        }
    }

    [Fact]
    public async Task BackwardJumpLeavesNestedLoopsAndPreservesInitialization()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync("""
                @TALK
                @KOJO visit
                    @DO let counter = 0
                    @LABEL retry
                    @DO counter += 1
                    @WHILE counter < 3
                        @WHILE true
                            @JUMP #retry
                        mei: 落空。
                    @LABEL done
                    mei: 第${counter}次。
                """, "loop.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal("第3次。", Assert.Single(vm.SayHistory).Text);
        }
    }

    [Fact]
    public async Task JumpInsideChoiceSkipsTheRestOfTheCallerSection()
    {
        const string source = """
            @TALK
            @KOJO start
                @CHOICE "go" 出发
                    @JUMP #pier
                @CHOICE "stay" 留下
                    @RETURN
                mei: 错过。
                @LABEL pier
                mei: 靠岸。
            """;
        var route = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(source, "pier.erk"), picks: ["go"]);
        Assert.Equal("靠岸。", Assert.Single(route.Lines).Text);
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            vm.RegisterFunction("ask", (_, _) => ValueTask.FromResult<object?>("go"));
            await vm.LoadKojoAsync(source, "pier.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal("靠岸。", Assert.Single(vm.SayHistory).Text);
        }
    }

    [Fact]
    public void CyclicPreviewStopsAtStepLimit()
    {
        var doc = ErkVisualCodec.FromSource("@KOJO start\n    @LABEL a\n    @JUMP #a", "loop.erk");
        Assert.Equal(ErkPreviewStop.Limit, ErkVisualCodec.PreviewRoute(doc).Stop);
    }

    [Theory]
    [InlineData("@KOJO start\n    @JUMP #unknown")]
    [InlineData("@KOJO start\n    @LABEL a\n    @LABEL a")]
    [InlineData("@KOJO start\n    @IF true\n        @LABEL a")]
    [InlineData("@TALK\n@FRAGMENT unsafe\n    mei: hi")]
    [InlineData("@FRAGMENT unsafe @TALK\n    mei: hi")]
    [InlineData("@KOJO start\n    @CALL #a")]
    public void InvalidTargetsAndHooksProduceDiagnostics(string source)
    {
        var (_, diagnostics) = ErkKojoParser.Parse(source, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }
}
