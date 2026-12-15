namespace EraScript.Kojo;

public enum EraDialogueStepKind { Text, Voice, Delay, Confirm, Clear, Tag }

/// <summary>Value 为可见的文字片段、配音键或宿主标签内容。Delay 使用 Seconds。</summary>
public sealed record EraDialogueStep(EraDialogueStepKind Kind, string Value = "", double Seconds = 0);

/// <summary>一条完整台词的呈现步骤，脱离 VM 后也能保存、排队或播放。</summary>
public sealed record EraDialoguePlan(string? Id, double Speed, IReadOnlyList<EraDialogueStep> Steps)
{
    /// <summary>合说时按原文顺序列出全部角色。普通发言沿用请求中的 Speaker。</summary>
    public IReadOnlyList<string> SpeakerIds { get; init; } = [];
    public string? DisplayName { get; init; }
    public bool IncludeInBacklog { get; init; } = true;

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
            await present(step, ct);
        }
    }
}
