namespace EraScript.Kojo;

public enum EraDialogueStepKind { Text, Voice, Delay, Confirm, Clear, Tag, Stage, Parallel }

/// <summary>Value 为可见的文字片段、配音键或宿主标签内容。Delay 使用 Seconds。</summary>
public sealed record EraDialogueStep(EraDialogueStepKind Kind, string Value = "", double Seconds = 0)
{
    public EraInlineAction? Action { get; init; }
    public IReadOnlyList<EraInlineAction> ParallelActions { get; internal init; } = [];
    public IEnumerable<EraInlineAction> StageActions => Action is { } action ? [action] : ParallelActions;
    public bool ClearsDialogue => Kind == EraDialogueStepKind.Clear ||
        StageActions.Any(a => a.Effect == Attributes.EraKojoStageEffect.ClearDialogue);

    // 并发的只有呈现回调。即使某个回调同步抛错，也要等其他已启动的任务收尾。
    internal ValueTask PresentAsync(Func<EraDialogueStep, CancellationToken, ValueTask> present, CancellationToken ct)
    {
        if (Kind != EraDialogueStepKind.Parallel) return present(this, ct);
        async Task Run(EraInlineAction action)
        {
            ct.ThrowIfCancellationRequested();
            await present(new(EraDialogueStepKind.Stage, action.Code) { Action = action }, ct);
        }
        return new ValueTask(Task.WhenAll(ParallelActions.Select(Run)));
    }
}

/// <summary>一条完整台词的呈现步骤，脱离 VM 后也能保存、排队或播放。</summary>
public sealed record EraDialoguePlan(string? Id, double Speed, IReadOnlyList<EraDialogueStep> Steps)
{
    /// <summary>合说时按原文顺序列出全部角色。普通发言沿用请求中的 Speaker。</summary>
    public IReadOnlyList<string> SpeakerIds { get; init; } = [];
    public string? DisplayName { get; init; }
    public bool IncludeInBacklog { get; init; } = true;

    /// <summary>宿主按此键查找配音。显式 VOICE 优先，否则使用 ID。没有键的台词保持静音。</summary>
    public string? VoiceKey => Steps.FirstOrDefault()?.Kind == EraDialogueStepKind.Voice ? Steps[0].Value : null;

    /// <summary>仅播放器补上的句尾确认可以用阅读计时替代。</summary>
    public bool HasImplicitConfirmation { get; internal init; }

    /// <summary>默认每秒 12 个字符，保留至少一秒阅读时间。显式停顿和自动结束标记不受影响。</summary>
    public double? AutoPlaySeconds => HasImplicitConfirmation
        ? Math.Max(1, VisibleText.Length / (12 * Speed)) : null;


    public string SpeakerName(string primaryName, Func<string, string> resolve) =>
        DisplayName ?? (SpeakerIds.Count == 0 ? primaryName : string.Join("、", SpeakerIds.Select(resolve)));

    /// <summary>用于历史、静态预览和不支持分段的宿主。保留换行与转义后的原文。</summary>
    public string VisibleText => string.Concat(Steps.Where(s => s.Kind == EraDialogueStepKind.Text).Select(s => s.Value));

    public async ValueTask PlayAsync(
        Func<EraDialogueStep, CancellationToken, ValueTask> present, CancellationToken ct = default)
    {
        foreach (var step in Steps)
        {
            ct.ThrowIfCancellationRequested();
            await step.PresentAsync(present, ct);
            ct.ThrowIfCancellationRequested();
        }
    }
}
