using EraScript.Kojo;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoScenarioTests
{
    [Fact]
    public async Task HiddenMenusNeedNoHostAndExplicitScriptCallsStillReceiveTheirRawTable()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync("""
                @CHOICE "hidden" 未开放 [WHEN: false]
                    mei: 不能触发
                mei: 继续。
                """, "closed.erk");
            Assert.Equal("继续。", Assert.Single(vm.SayHistory).Text);
            int rawCount = 0;
            vm.RegisterFunction("ask", (args, _) =>
            {
                rawCount = backend.ReadArray(args[0]!).Count;
                return ValueTask.FromResult<object?>(null);
            });
            await vm.LoadKojoAsync("""
                @DO ask([{id: "raw", label: "原样", when: false}])
                """, "raw.erk");
            Assert.Equal(1, rawCount);
        }
    }

    [Fact]
    public void PreviewHighlightsBothActorsAndRoundTripsChorusOptions()
    {
        var doc = ErkVisualCodec.FromSource("""
            @KOJO opening
                mei, lin.smile:
                    早上好！ [AS: "梅与林", LOG: false]
                    走吧。
            """, "train.erk");
        var snap = ErkVisualCodec.BuildStageSnapshot(doc, null);
        Assert.Equal("梅与林", snap.SpeakerName);
        Assert.Equal(["lin", "mei"], snap.CharactersOnStage.Where(c => c.IsSpeaking).Select(c => c.Key).Order());
        string restored = ErkVisualCodec.ToSource(doc);
        Assert.Contains("mei,lin.smile:", restored);
        Assert.Contains("LOG: false", restored);
        Assert.True(new EraCompiler().Compile(restored, "train.erk").Success);
    }

    [Fact]
    public async Task ForwardCallsReturnToTheirCallerAndJumpsFinishTheSection()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync("""
                @CALL greet("早上好")
                @TALK
                @KOJO opening
                    @CALL greet("再会")
                    mei: 继续。
                    @JUMP finish
                @KOJO greet(words: string)
                    mei: ${words}！
                    @RETURN false
                @KOJO finish
                    mei: 到站了。
                """, "train.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(["早上好！", "再会！", "继续。", "到站了。"], vm.SayHistory.Select(r => r.Text));
        }
    }

    [Fact]
    public async Task MenusFilterOnceAndRejectHiddenLockedOrUnknownSelections()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var log = new EraDialogueBacklog();
            var selections = new Queue<string?>(["hidden", "locked", "unknown", null, "walk"]);
            int checks = 0;
            vm.RegisterFunction("available", (_, _) => ValueTask.FromResult<object?>(++checks > 0));
            vm.RegisterFunction("ask", (args, _) =>
            {
                var menu = EraChoiceMenu.Read(backend, args[0]!);
                Assert.Equal(["locked", "walk"], menu.Choices.Select(c => c.Id));
                Assert.Equal("缺票", menu.Choices[0].Reason);
                // 宿主收到的是展示用的表。即使移除锁定标志，也不能改变分支资格。
                backend.SetTableField(backend.ReadArray(args[0]!)[0]!, "lock", false);
                string? selection = selections.Dequeue();
                Assert.Equal(selection == "walk", log.RecordChoice(menu, selection));
                return ValueTask.FromResult<object?>(selection);
            });
            await vm.LoadKojoAsync("""
                @TALK
                @KOJO start
                    @CHOICE "hidden" 飞 [WHEN: false]
                        mei: 隐藏
                    @CHOICE "locked" 乘车 [LOCK: true, REASON: "缺票"]
                        mei: 锁定
                    @CHOICE "walk" 步行 [WHEN: available()]
                        @CHOICE "empty" 没有可用选项 [LOCK: true]
                            mei: 不可进入
                        mei: 走吧
                """, "travel.erk");
            for (int i = 0; i < 5; i++) await vm.InvokeHooksAsync("Talk");
            Assert.Equal(5, checks);
            Assert.Empty(selections);
            Assert.Equal("走吧", Assert.Single(vm.SayHistory).Text);
            Assert.Equal(new EraBacklogEntry(EraBacklogKind.Choice, "步行", Id: "walk"), Assert.Single(log.Snapshot()));
        }
    }

    [Fact]
    public async Task ChorusRetainsOneLineAndOptionalBacklogPerUtterance()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            foreach (string actor in new[] { "mei", "lin" }) vm.SetCharacter(actor, backend.CreateTable());
            var log = new EraDialogueBacklog(2);
            var player = new EraDialoguePlayer(backend);
            var (script, _) = await vm.LoadKojoAsync("""
                mei， lin.smile:
                    欢迎[WAIT 0.1]回来！ [ID: greeting, AS: 两人]
                    .normal: 提示。 [LOG: false]
                """, "harbor.erk");
            Assert.Equal(2, script.ParaTranzEntries.Count);
            Assert.All(script.ParaTranzEntries, entry => Assert.Contains("speaker: mei,lin |", entry.Context));
            Assert.Equal(2, vm.SayHistory.Count);
            foreach (var line in vm.SayHistory)
            {
                var plan = player.Plan(line.Text, line.Options);
                Assert.Equal(["mei", "lin"], plan.SpeakerIds);
                string name = plan.SpeakerName("梅", id => id == "mei" ? "梅" : "林");
                Assert.Equal(plan.Id is null ? "梅、林" : "两人", name);
                log.RecordLine(plan, name, line.Expression);
            }
            var snapshot = log.Snapshot();
            Assert.Equal(new EraBacklogEntry(EraBacklogKind.Dialogue, "欢迎回来！", "两人", "smile",
                "greeting", "greeting"), Assert.Single(snapshot));
            log.RecordNarration("夜幕降临");
            log.RecordNarration("雨停了");
            Assert.Equal(["夜幕降临", "雨停了"], log.Snapshot().Select(r => r.Text));
            log.Clear();
            Assert.Empty(log.Snapshot());
            Assert.Single(snapshot);
        }
    }

    [Fact]
    public void RepeatedSpeakersAreDiagnosed()
    {
        var result = new EraCompiler().Compile("mei,mei: 测试", "stage.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100");
    }
}
