using System.Security.Cryptography;

namespace EraScript.Kojo;

/// <summary>NextStep 是下一步，不是上一次已显示的位置。Read 表示此版本曾完整播放。</summary>
public sealed record EraDialogueBookmark(string Key, int NextStep, bool Read);

/// <summary>单句可恢复播放。宿主提供包含场景及台词位置的作用域，只持久化书签，不保存或重跑 VM。</summary>
public sealed class EraDialogueCursor
{
    private readonly EraDialoguePlan _plan;
    private readonly string _key;
    private int _next;
    private bool _busy;

    public bool IsRead { get; private set; }
    public bool IsFinished => _next == _plan.Steps.Count;
    public bool Restored { get; }

    public EraDialogueCursor(EraDialoguePlan plan, string scope, EraDialogueBookmark? saved = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        _plan = plan;
        _key = ContentKey(plan, scope);
        if (saved is null || saved.Key != _key || saved.NextStep < 0 || saved.NextStep > plan.Steps.Count ||
            (saved.NextStep == plan.Steps.Count && !saved.Read)) return;
        _next = saved.NextStep;
        IsRead = saved.Read;
        Restored = true;
    }

    public EraDialogueBookmark Capture() => new(_key, _next, IsRead);

    /// <summary>读档时重建最近一次清屏后的正文，不重放已完成的声音、计时或标签。</summary>
    public string DisplayedText
    {
        get
        {
            var text = new System.Text.StringBuilder();
            foreach (var step in _plan.Steps.Take(_next))
            {
                if (step.ClearsDialogue) text.Clear();
                if (step.Kind == EraDialogueStepKind.Text) text.Append(step.Value);
            }
            return text.ToString();
        }
    }

    public void Restart()
    {
        EnsureIdle();
        _next = 0;
    }

    public bool TrySkipRead()
    {
        EnsureIdle();
        if (!IsRead || IsFinished) return false;
        _next = _plan.Steps.Count;
        return true;
    }

    public async ValueTask<bool> PlayNextAsync(
        Func<EraDialogueStep, CancellationToken, ValueTask> present,
        bool autoPlay = false, CancellationToken ct = default)
    {
        EnsureIdle();
        if (IsFinished) return false;
        ct.ThrowIfCancellationRequested();
        var step = _plan.Steps[_next];
        if (autoPlay && _next == _plan.Steps.Count - 1 && _plan.AutoPlaySeconds is double seconds)
            step = new(EraDialogueStepKind.Delay, Seconds: seconds);

        // 只有呈现成功后才移动游标。取消或异常时仍可从刚才的位置重试。
        _busy = true;
        try
        {
            await step.PresentAsync(present, ct);
            ct.ThrowIfCancellationRequested();
            _next++;
            if (IsFinished) IsRead = true;
            return true;
        }
        finally { _busy = false; }
    }

    private void EnsureIdle()
    {
        if (_busy) throw new InvalidOperationException("请等待当前播放步骤完成。");
    }

    public static string ContentKey(EraDialoguePlan plan, string scope)
    {
        // 按字段写入长度和类型，避免正文含分隔符时发生碰撞。
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(scope);
        writer.Write(plan.Id ?? "");
        writer.Write(plan.DisplayName ?? "");
        writer.Write(plan.Speed);
        writer.Write(plan.HasImplicitConfirmation);
        writer.Write(plan.SpeakerIds.Count);
        foreach (string id in plan.SpeakerIds) writer.Write(id);
        foreach (var step in plan.Steps)
        {
            writer.Write((int)step.Kind);
            writer.Write(step.Value);
            writer.Write(step.Seconds);
            if (step.Kind == EraDialogueStepKind.Parallel) writer.Write(step.ParallelActions.Count);
            foreach (var action in step.StageActions)
            {
                writer.Write(action.Directive);
                writer.Write((int)action.Effect);
                writer.Write(action.Arguments.Count);
                foreach (string arg in action.Arguments) writer.Write(arg);
            }
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
}
