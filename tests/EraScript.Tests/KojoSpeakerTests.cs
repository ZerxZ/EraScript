using EraScript.Formatting;
using EraScript.Runtime;
using EraScript.Visual;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoSpeakerTests
{
    private const string Scene = """
        @TALK
        @KOJO opening
            mei.smile：
                终于等到你了。
                时间：明早九点。
                @IF true
                    .happy: 太好了！
                > 门开了。
                // 旁白和空行不改变说话人。

                我们走吧。
            雨停了。
            joe:
                好。
            .smile: 再见。
        """;

    [Fact]
    public async Task EachLineIsSpokenSeparatelyAndTheBlockCannotChangeSelfOrNarration()
    {
        using var vm = new EraRuntime();
        var mei = new LuaTable();
        var joe = new LuaTable();
        var self = new LuaTable();
        vm.SetCharacter("mei", mei);
        vm.SetCharacter("joe", joe);
        vm.SetCharacter("self", self);
        var narration = new List<string>();
        vm.RegisterFunction("nar", (ctx, _) =>
        {
            narration.Add(ctx.GetArgument<string>(0));
            return ValueTask.FromResult(0);
        });

        var (result, _) = await vm.LoadKojoAsync(Scene, "port.erk");
        Assert.Equal(1, await vm.Hooks.InvokeAsync(vm.State, "Talk", stopOnHandled: true));
        Assert.Equal(["终于等到你了。", "时间：明早九点。", "太好了！", "我们走吧。", "好。", "再见。"],
            vm.SayHistory.Select(line => line.Text));
        Assert.Equal(["smile", "smile", "happy", "smile", "normal", "smile"],
            vm.SayHistory.Select(line => line.Expression));
        Assert.Equal([mei, mei, mei, mei, joe, self], vm.SayHistory.Select(line => line.Speaker.Read<LuaTable>()));
        Assert.Equal(["门开了。", "雨停了。"], narration);
        Assert.Equal(8, result.ParaTranzEntries.Count);
        Assert.Contains(result.ParaTranzEntries, e => e.Original == "时间：明早九点。" && e.Context.Contains("speaker: mei"));
    }

    [Fact]
    public async Task NestedExpressionsRestoreTheOuterExpressionAndKeepInterpolation()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new LuaTable());
        new RecordingCaptions([]).InstallToBackend(vm.Backend);
        await vm.LoadKojoAsync("""
            mei:
                .smile:
                    还有${1 + 1}天。
                    下一班车。
                到了。
                @CAPTION 下一站
                再会！
            """, "train.erk");
        Assert.Equal(["smile", "smile", "normal", "normal"], vm.SayHistory.Select(line => line.Expression));
        Assert.StartsWith("还有2", vm.SayHistory[0].Text);
    }

    [Fact]
    public void FormattingVisualEditingAndPreviewKeepTheSpeakerScope()
    {
        string formatted = EraFormatter.Format(Scene, "port.erk");
        var doc = ErkVisualCodec.FromSource(formatted, "port.erk");
        var blocks = Assert.Single(doc.Sections).Blocks;
        var voice = blocks[0];
        Assert.Equal("speaker", voice.Kind);
        Assert.Equal("mei", voice.Speaker);
        var first = ErkVisualCodec.BuildStageSnapshot(doc, null);
        Assert.Equal("终于等到你了。", first.Text);
        Assert.Equal("smile", first.Expression);
        var branch = Assert.Single(voice.Body![2].Branches!);
        var reply = ErkVisualCodec.BuildStageSnapshot(doc, Assert.Single(branch.Blocks).Id);
        Assert.Equal("mei", reply.SpeakerKey);
        Assert.Equal("happy", reply.Expression);
        Assert.Equal("门开了。", ErkVisualCodec.BuildStageSnapshot(doc, voice.Body[3].Id).Text);
        Assert.True(ErkVisualCodec.BuildStageSnapshot(doc, blocks[1].Id).IsNarration);
        var graph = ErkVisualCodec.BuildFlowGraph(doc);
        Assert.Equal(4, graph.Nodes.Count(node => node.Kind == "dialogue" && node.Speaker == "mei"));
        var exported = ErkVisualCodec.ToSource(doc).ReplaceLineEndings("\n");
        Assert.Contains("mei.smile:\n        终于等到你了。\n        时间：明早九点。", exported);
        Assert.Contains(".happy: 太好了！", exported);
        Assert.True(new EraCompiler().Compile(exported, "port.erk").Success);
    }

    [Fact]
    public async Task ChoiceBodiesAndEarlyReturnsUseTheEnclosingSpeaker()
    {
        using var vm = new EraRuntime();
        var actor = new LuaTable();
        vm.SetCharacter("mei", actor);
        vm.RegisterFunction("ask", (ctx, _) =>
        {
            ctx.Return("leave");
            return ValueTask.FromResult(1);
        });
        await vm.LoadKojoAsync("""
            @TALK
            @KOJO choice
                mei.smile:
                    @CHOICE "stay" 留下
                        请坐。
                    @CHOICE "leave" 离开
                        路上小心。
                        @RETURN
                mei: 还需要什么？
            """, "shop.erk");
        Assert.Equal(1, await vm.Hooks.InvokeAsync(vm.State, "Talk", stopOnHandled: true));
        var last = Assert.Single(vm.SayHistory);
        Assert.Same(actor, last.Speaker.Read<LuaTable>());
        Assert.Equal("smile", last.Expression);
        Assert.Equal("路上小心。", last.Text);
    }

    [Theory]
    [InlineData("@KOJO visit\n    mei.smile:\n    joe: 你好。", "ERA100", 2)]
    [InlineData("@KOJO visit\n    mei:\n        .smiel: 早。", "ERA206", 3)]
    public void DiagnosticsPointAtTheOriginalSource(string source, string code, int line)
    {
        var result = new EraCompiler().Compile(source, "kojo/mei/visit.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == code && d.Span.Line == line);
    }
}
