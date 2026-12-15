using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoStageTimelineTests
{
    private static ValueTask Done(EraDialogueStep step, CancellationToken ct) => ValueTask.CompletedTask;

    [Fact]
    public async Task ParallelPresentationJoinsBeforeTheNextTextAndCommitsOnlyOnSuccess()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var plan = player.Plan("[@SHOW mei smile left & @VOICE bell]欢迎");
        var cursor = new EraDialogueCursor(plan, "room");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var pending = cursor.PlayNextAsync(async (step, ct) =>
        {
            calls.Add(step.Action!.Directive);
            if (calls.Count == 1) await release.Task.WaitAsync(ct);
        });
        Assert.Equal(["SHOW", "VOICE"], calls);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, cursor.Capture().NextStep);
        release.SetResult();
        Assert.True(await pending);
        Assert.Equal(1, cursor.Capture().NextStep);

        cursor.Restart();
        await Assert.ThrowsAsync<IOException>(() => cursor.PlayNextAsync((step, _) =>
            step.Action?.Directive == "SHOW" ? throw new IOException() : ValueTask.CompletedTask).AsTask());
        Assert.Equal(0, cursor.Capture().NextStep);
        using var cancellation = new CancellationTokenSource();
        var stage = new EraStageTimeline();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stage.PlayAsync(plan, "mei", "smile",
            (_, _) => { cancellation.Cancel(); return ValueTask.CompletedTask; }, cancellation.Token).AsTask());
        Assert.Empty(stage.Current.Actors);
        Assert.False(stage.CanRollback);
    }

    [Fact]
    public async Task RollbackRestoresTheWholeLineWithoutReplayingCallbacksOrCrossingBarriers()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var stage = new EraStageTimeline(capacity: 1);
        await stage.PlayAsync(player.Plan("[@SHOW mei smile left & @VOICE bell]欢迎"), "mei", null, Done);
        var first = stage.Current;
        Assert.Equal("bell", first.Voice);
        Assert.Equal(new EraStageActor("smile", "left", true), first.Actors["mei"]);
        await stage.PlayAsync(player.Plan("请坐"), "mei", "shy", Done);
        Assert.Equal(new EraStageActor("shy", "left", true), stage.Current.Actors["mei"]);
        Assert.True(stage.TryRollback());
        Assert.Same(first, stage.Current);
        Assert.False(stage.TryRollback());
        await stage.PlayAsync(player.Plan("秘密") with { IncludeInBacklog = false }, null, null, Done);
        await stage.PlayAsync(player.Plan("新的一页"), null, null, Done);
        Assert.False(stage.CanRollback);
        await stage.PlayAsync(player.Plan("甲"), null, null, Done);
        await stage.PlayAsync(player.Plan("乙"), null, null, Done);
        Assert.True(stage.TryRollback());
        Assert.Equal("甲", stage.Current.Text);
        Assert.False(stage.TryRollback());
        await stage.PlayAsync(player.Plan("结算"), null, null, Done);
        stage.Seal();
        Assert.False(stage.TryRollback());
    }

    [Fact]
    public async Task InlineClearKeepsTheSamePageInCursorPreviewAndStage()
    {
        const string text = "前页[@CLEAR & @VOICE door]后页";
        using var vm = new EraRuntime();
        var plan = new EraDialoguePlayer(vm.Backend).Plan(text);
        var doc = ErkVisualCodec.FromSource("@KOJO start\n    mei: " + text, "book.erk");
        var snapshot = ErkVisualCodec.BuildStageSnapshot(doc, doc.Sections.Single().Blocks.Single().Id);
        Assert.Equal("door", snapshot.Voice);
        Assert.Equal("后页", snapshot.Text);
        Assert.Equal(snapshot.Text, new EraStageState().Project(plan, "mei").Text);
        var cursor = new EraDialogueCursor(plan, "book");
        while (await cursor.PlayNextAsync(Done)) { }
        Assert.Equal(snapshot.Text, cursor.DisplayedText);
        Assert.Equal("前页后页", plan.VisibleText);
    }

    [Theory]
    [InlineData("@SHOW mei & @HIDE mei")]
    [InlineData("@SHOW mei & @HIDE_ALL")]
    [InlineData("@HIDE_ALL & @SHOW mei")]
    [InlineData("@STOP_VOICE & @VOICE bell")]
    [InlineData("@VOICE bell & @DO x()")]
    [InlineData("@VOICE bell & ")]
    public void ConflictsOrInvalidMembersRejectTheWholeGroup(string commands)
    {
        string tag = $"[{commands}]";
        var (_, diagnostics) = ErkKojoParser.Parse("mei: " + tag, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
        using var vm = new EraRuntime();
        Assert.Equal(tag, new EraDialoguePlayer(vm.Backend).Plan(tag).VisibleText);
    }
}
