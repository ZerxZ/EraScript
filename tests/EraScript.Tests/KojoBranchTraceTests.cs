using EraScript.Cli;
using EraScript.Visual;
using Xunit;
using static EraScript.Visual.ErkBranchOutcome;

namespace EraScript.Tests;

public sealed class KojoBranchTraceTests
{
    [Fact]
    public void BranchesKeepSourceOrderAndCountRepeatedFragmentCalls()
    {
        const string script = """
            @IMPORT { greet } FROM "./staff.erk"
            @KOJO opening
                @CALL greet(true)
                @CALL greet(false)
                @IF false
                    @IF missing
                        mei: 跳过。
                @ELSEIF true
                    mei: 好。
                @ELSE
                    mei: 跳过。
            """;
        const string fragment = """
            @FRAGMENT greet(vip: bool)
                @IF vip
                    mei: 请上楼。
                @ELSE
                    mei: 请坐。
            """;
        var doc = ErkVisualCodec.FromSource(script, "intro.erk", fragmentResolver: _ => fragment);
        var route = ErkVisualCodec.PreviewRoute(doc);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(6, route.Branches.Count);
        Assert.Equal(1, route.Branches[0].Outcomes[Rejected]);
        Assert.Empty(route.Branches[1].Outcomes);
        Assert.Equal(1, route.Branches[1].Depth);
        Assert.Equal(1, route.Branches[2].Outcomes[Taken]);
        Assert.Equal(1, route.Branches[3].Outcomes[Skipped]);
        var first = route.Branches[4];
        Assert.Equal(("./staff.erk", "greet", 2), (first.FilePath, first.Section, first.Line));
        Assert.Equal(1, first.Outcomes[Taken]);
        Assert.Equal(1, first.Outcomes[Rejected]);
        Assert.Equal(1, route.Branches[5].Outcomes[Skipped]);
        Assert.Equal(1, route.Branches[5].Outcomes[Taken]);
    }

    [Fact]
    public void MenuAndDrawReportOnlyDecisionsTheWalkerActuallyMade()
    {
        var doc = ErkVisualCodec.FromSource("""
            @KOJO opening
                @CHOICE "ship" 乘船 [LOCK: true, REASON: "需要船票"]
                    @RETURN
                @CHOICE "secret" 密道 [WHEN: false, LOCK: unknown]
                    @RETURN
                @CHOICE 步行
                    mei: 出发。
                @RANDOM
                    @CASE 0
                        mei: 甲。
                    @CASE [WHEN: false, WEIGHT: unknown]
                        mei: 乙。
                    @CASE 2
                        mei: 丙。
                    @CASE 1
                        mei: 丁。
            """, "opening.erk");
        var menu = ErkVisualCodec.PreviewRoute(doc);
        Assert.Equal(ErkPreviewStop.Choice, menu.Stop);
        Assert.Equal("需要船票", menu.Branches[0].Reason);
        Assert.Equal(1, menu.Branches[0].Outcomes[Locked]);
        Assert.Equal(1, menu.Branches[1].Outcomes[Hidden]);
        Assert.Equal(1, menu.Branches[2].Outcomes[Available]);
        Assert.Contains("choice_3", menu.Branches[2].Header);
        var route = ErkVisualCodec.PreviewRoute(doc, picks: ["choice_3"], seed: 51);
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(1, route.Branches[2].Outcomes[Taken]);
        Assert.Equal(1, route.Branches[3].Outcomes[InvalidWeight]);
        Assert.Equal(1, route.Branches[4].Outcomes[Rejected]);
        var chosen = Assert.Single(route.Branches.Skip(5), b => b.Outcomes.ContainsKey(Taken));
        Assert.Equal(route.Lines.Last().Text, chosen.FirstLine);
        Assert.Single(route.Branches, b => b.Outcomes.ContainsKey(Missed));
    }

    [Fact]
    public async Task UnknownConditionsStillWriteEscapedReportsAndOutputsCannotCollide()
    {
        var dir = Directory.CreateTempSubdirectory("branches");
        try
        {
            string path = Path.Combine(dir.FullName, "check.erk");
            string output = Path.Combine(dir.FullName, "branches.html");
            await File.WriteAllTextAsync(path, """
                @KOJO start
                    @IF points > 0
                        mei: <script>bad</script>
                    @ELSE
                        mei: 早。
                """);
            async Task<int> Run(params string[] args) =>
                await EraCliRunner.RunAsync(["preview", path, "--branches", output, ..args], TextWriter.Null, TextWriter.Null);
            Assert.Equal(1, await Run());
            var html = await File.ReadAllTextAsync(output);
            Assert.Contains("无法静态判定", html);
            Assert.Contains("未判定", html);
            Assert.DoesNotContain("<script>", html);
            Assert.Contains("&lt;script&gt;", html);
            Assert.NotEqual(0, await Run("--set", "points=1", "--timeline", output));
            Assert.Equal(html, await File.ReadAllTextAsync(output));
            Assert.Equal(0, await Run("--set", "points=1"));
            Assert.Contains("已进入 × 1", await File.ReadAllTextAsync(output));
        }
        finally { dir.Delete(recursive: true); }
    }
}
