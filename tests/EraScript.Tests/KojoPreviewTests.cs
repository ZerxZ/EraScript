using EraScript.Cli;
using EraScript.Runtime;
using EraScript.Kojo;
using Lua;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoPreviewTests
{
    private const string Source = """
        @TEXT title: 乘船
        @KOJO opening
            @CALL greet
            @IF world.flags.vip
                mei: 贵宾席。
            @ELSEIF tickets >= 1
                mei: 甲板。
            @ELSE
                mei: 售票处。
            @CHOICE "hidden" 私人船 [WHEN: world.flags.vip]
                mei: 这边请。
            @CHOICE "ship" {#title} [LOCK: tickets < 1, REASON: "需要船票"]
                @JUMP sail
            @CHOICE 步行
                mei: 走吧。
            mei: 再见。
        @KOJO greet
            mei,lin: 早安。 [AS: 两人]
            @RETURN
        @KOJO sail
            lin: 开船。
        """;

    [Fact]
    public async Task QuotedChoicesWithMetadataHaveTheSameLabelAndIdAtRuntime()
    {
        const string script = """
            @TALK
            @KOJO book
                @CHOICE "等待 [潮汐]" [LOCK: true, REASON: "需要 [船票]"]
                    @RETURN
                @CHOICE "沿岸散步"
                    @RETURN
            """;
        var route = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(script, "book.erk"));
        Assert.Equal("等待 [潮汐]", route.Choices[0].Label);
        Assert.Equal("需要 [船票]", route.Choices[0].Reason);
        Assert.Equal("choice_1", route.Choices[0].Id);
        using var vm = new EraRuntime();
        int prompts = 0;
        vm.RegisterFunction("ask", (ctx, _) =>
        {
            prompts++;
            var menu = EraChoiceMenu.Read(vm.Backend, ctx.GetArgument<LuaTable>(0));
            Assert.Equal(route.Choices, menu.Choices);
            ctx.Return("choice_2");
            return ValueTask.FromResult(1);
        });
        await vm.LoadKojoAsync(script, "book.erk");
        await vm.Hooks.InvokeAsync(vm.State, "Talk");
        Assert.Equal(1, prompts);
    }

    [Fact]
    public void PreviewUsesFirstMatchingBranchAndRuntimeChoiceIds()
    {
        var doc = ErkVisualCodec.FromSource(Source, "port.erk");
        var state = new Dictionary<string, object?> { ["world.flags.vip"] = false, ["tickets"] = 0 };
        var route = ErkVisualCodec.PreviewRoute(doc, values: state);
        Assert.Equal(ErkPreviewStop.Choice, route.Stop);
        Assert.Equal("两人", route.Lines[0].Speaker);
        Assert.Equal(["早安。", "售票处。"], route.Lines.Select(l => l.Text));
        Assert.Equal(["ship", "choice_3"], route.Choices.Select(c => c.Id));
        Assert.Equal("乘船", route.Choices[0].Label);
        Assert.True(route.Choices[0].Locked);
        Assert.Equal("需要船票", route.Choices[0].Reason);
        foreach (string id in new[] { "ship", "hidden" })
            Assert.Equal(ErkPreviewStop.InvalidChoice, ErkVisualCodec.PreviewRoute(doc, values: state, picks: [id]).Stop);
        var walking = ErkVisualCodec.PreviewRoute(doc, values: state, picks: ["choice_3"]);
        Assert.Equal(["早安。", "售票处。", "走吧。", "再见。"], walking.Lines.Select(l => l.Text));
        state["tickets"] = 1;
        var sailing = ErkVisualCodec.PreviewRoute(doc, values: state, picks: ["ship"]);
        Assert.Equal(["早安。", "甲板。", "开船。"], sailing.Lines.Select(l => l.Text));
        Assert.Equal(ErkPreviewStop.End, sailing.Stop);
    }

    [Fact]
    public void UnknownConditionsAndRecursiveCallsStopWithoutFallingIntoElse()
    {
        var route = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(Source, "port.erk"));
        Assert.Equal(ErkPreviewStop.UnknownCondition, route.Stop);
        Assert.Single(route.Lines);
        Assert.Equal("world.flags.vip", route.Detail);
        Assert.Equal(4, route.Line);
        var cycle = ErkVisualCodec.FromSource("@KOJO loop\n    @CALL loop", "call.erk");
        Assert.Equal(ErkPreviewStop.Limit, ErkVisualCodec.PreviewRoute(cycle).Stop);
        var code = ErkVisualCodec.FromSource("@KOJO run\n    @DO update()\n    mei: 不执行", "run.erk");
        Assert.Equal(ErkPreviewStop.Unsupported, ErkVisualCodec.PreviewRoute(code).Stop);
    }

    [Fact]
    public async Task CliPreviewStopsAtUnresolvedStateAndFollowsSuppliedAnswers()
    {
        var directory = Directory.CreateTempSubdirectory("preview");
        try
        {
            string path = Path.Combine(directory.FullName, "port.erk");
            await File.WriteAllTextAsync(path, Source);
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exit = await EraCliRunner.RunAsync(["preview", path, "--set", "world.flags.vip=false",
                "--set", "tickets=1", "--choose", "ship"], output, error);
            Assert.True(exit == 0, error.ToString());
            Assert.Contains("开船。", output.ToString());
            Assert.Equal(1, await EraCliRunner.RunAsync(["preview", path], output, error));
            Assert.Contains("UnknownCondition", error.ToString());
        }
        finally { directory.Delete(recursive: true); }
    }
}
