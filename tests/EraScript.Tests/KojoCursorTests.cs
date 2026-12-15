using System.Text.Json;
using EraScript.Kojo;
using EraScript.Runtime;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoCursorTests
{
    [Fact]
    public async Task ResumeUsesCompletedStepsWithoutReplayingTheVoiceOrClearedText()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var plan = player.Plan("早[clear]晚[-]安", new Lua.LuaTable { ["voice"] = "room/start" });
        var cursor = new EraDialogueCursor(plan, "room:1");
        Assert.False(cursor.TrySkipRead());
        var presented = new List<EraDialogueStep>();
        ValueTask Show(EraDialogueStep step, CancellationToken _)
        {
            presented.Add(step);
            return ValueTask.CompletedTask;
        }
        for (int i = 0; i < 4; i++) Assert.True(await cursor.PlayNextAsync(Show));
        Assert.Equal(EraDialogueStepKind.Voice, presented[0].Kind);
        string json = JsonSerializer.Serialize(cursor.Capture());
        var saved = JsonSerializer.Deserialize<EraDialogueBookmark>(json)!;
        var restored = new EraDialogueCursor(plan, "room:1", saved);
        Assert.True(restored.Restored);
        Assert.Equal("晚", restored.DisplayedText);
        presented.Clear();
        while (await restored.PlayNextAsync(Show, autoPlay: true)) { }
        Assert.Equal([new EraDialogueStep(EraDialogueStepKind.Confirm),
            new EraDialogueStep(EraDialogueStepKind.Text, "安"),
            new EraDialogueStep(EraDialogueStepKind.Delay, Seconds: 1)], presented);
        Assert.True(restored.IsRead);
        var repeat = new EraDialogueCursor(plan, "room:1", restored.Capture());
        repeat.Restart();
        Assert.True(repeat.TrySkipRead());
        Assert.True(repeat.IsFinished);
        Assert.False(new EraDialogueCursor(plan, "room:2", saved).Restored);
        Assert.False(new EraDialogueCursor(player.Plan("早安"), "room:1", saved).Restored);
        Assert.False(new EraDialogueCursor(plan, "room:1", saved with { NextStep = 99 }).Restored);
    }

    [Fact]
    public async Task AutoPlayPreservesExplicitWaitsAndOnlyCommitsSuccessfulSteps()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        Assert.Null(player.Plan("等等[PAUSE]").AutoPlaySeconds);
        Assert.Null(player.Plan("等等[>]").AutoPlaySeconds);
        Assert.Equal(2, player.Plan(new string('星', 24)).AutoPlaySeconds);
        var cursor = new EraDialogueCursor(player.Plan("等等[WAIT 0.3]好"), "test");
        var before = cursor.Capture();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cursor.PlayNextAsync((_, _) =>
            throw new OperationCanceledException()).AsTask());
        Assert.Equal(before, cursor.Capture());
        var steps = new List<EraDialogueStep>();
        while (await cursor.PlayNextAsync((step, _) =>
        {
            Assert.Throws<InvalidOperationException>(cursor.Restart);
            steps.Add(step);
            return ValueTask.CompletedTask;
        }, autoPlay: true)) { }
        Assert.Equal([0.3, 1.0], steps.Where(s => s.Kind == EraDialogueStepKind.Delay).Select(s => s.Seconds));
    }
}
