using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoRandomPoolTests
{
    private const string Pool = """
        @TALK
        @KOJO welcome
            mei.smile:
                @RANDOM
                    早安。
                    .normal: 晚安。
            @RANDOM
                @CASE [WHEN: false, WEIGHT: 5]
                    mei: 不出现。
                @CASE 0
                    mei: 不出现。
            @RANDOM
                @CASE [WHEN: true, WEIGHT: 2]
                    mei: 茶。
                @CASE
                    mei: 咖啡。
        """;

    [Fact]
    public async Task SeededPreviewMatchesPlaybackIncludingEmptyDraws()
    {
        var doc = ErkVisualCodec.FromSource(Pool, "visit.erk");
        var copy = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "visit.erk");
        foreach (int seed in new[] { 1, 7, 42, 111 })
        {
            var route = ErkVisualCodec.PreviewRoute(copy, seed: seed);
            Assert.Equal(ErkPreviewStop.End, route.Stop);
            Assert.Equal(2, route.Lines.Count);
            Assert.Equal(ErkVisualCodec.PreviewRoute(doc, seed: seed).Lines, route.Lines);
            Assert.All(route.Lines, line => Assert.Equal("mei", line.Speaker));
            foreach (var backend in KojoStageTests.Backends())
            {
                using var vm = new EraEngine(backend);
                vm.UseCoreStd(seed);
                vm.SetCharacter("mei", backend.CreateTable());
                await vm.LoadKojoAsync(Pool, "visit.erk");
                await vm.InvokeHooksAsync("Talk");
                Assert.Equal(route.Lines.Select(x => x.Text), vm.SayHistory.Select(x => x.Text));
            }
        }
    }

    [Fact]
    public async Task ConditionsAndEligibleWeightsRunOnce()
    {
        using var vm = new EraEngine(KojoStageTests.Backends().First());
        vm.UseCoreStd(3);
        vm.SetCharacter("mei", vm.Backend.CreateTable());
        await vm.LoadKojoAsync("""
            function check() {
                mei.favor += 1
                return true
            }
            function weight() {
                mei.favor += 10
                return 1
            }
            @TALK
            @KOJO turn
                @DO mei.favor = 0
                @RANDOM
                    @CASE [WHEN: false, WEIGHT: weight()]
                        mei: 不出现。
                    @CASE [WHEN: check(), WEIGHT: weight()]
                        mei: ${mei.favor}
            """, "weight.erk");
        await vm.InvokeHooksAsync("Talk");
        Assert.Equal("11", Assert.Single(vm.SayHistory).Text);
    }

    [Fact]
    public void PreviewDoesNotGuessUnknownWeightsOrEvaluateDisabledOnes()
    {
        var pool = ErkVisualCodec.FromSource("""
            @KOJO start
                @RANDOM
                    @CASE [WHEN: enabled, WEIGHT: chance]
                        mei: 抽中。
                mei: 结束。
            """, "shop.erk");
        var values = new Dictionary<string, object?>();
        Assert.Equal(ErkPreviewStop.UnknownCondition, ErkVisualCodec.PreviewRoute(pool, values: values).Stop);
        values["enabled"] = true;
        Assert.Equal(ErkPreviewStop.Unsupported, ErkVisualCodec.PreviewRoute(pool, values: values).Stop);
        values["enabled"] = false;
        Assert.Equal("结束。", Assert.Single(ErkVisualCodec.PreviewRoute(pool, values: values).Lines).Text);
    }

    [Theory]
    [InlineData("@RANDOM")]
    [InlineData("@RANDOM\n        @CASE [BAD: true]\n            mei: hi")]
    [InlineData("@RANDOM\n        @CASE\n            mei: hi\n        mei: hi")]
    [InlineData("@RANDOM\n        @DO run()")]
    public void MalformedPoolsAreRejected(string pool)
    {
        var (_, diagnostics) = ErkKojoParser.Parse("@KOJO start\n    " + pool, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }
}
