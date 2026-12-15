namespace EraScript.Kojo;

/// <summary>按整句提交舞台快照。回退只恢复呈现数据，实际重绘和停止音频由宿主完成。</summary>
public sealed class EraStageTimeline
{
    private readonly int _capacity;
    private readonly LinkedList<EraStageState> _history = new();
    private bool _playing;
    // 独立场景指令可以改变当前画面，不能改写上一句的回退目标。
    private EraStageState? _lastLine;
    public EraStageState Current { get; private set; }
    public bool CanRollback => !_playing && _history.Count != 0;

    public EraStageTimeline(int capacity = 64, EraStageState? initial = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        Current = initial ?? new();
        _lastLine = initial;
    }

    /// <summary>独立指令由宿主成功呈现后提交。动作不留在存档中。</summary>
    public void Commit(EraStageCue cue)
    {
        EnsureIdle();
        Current = Current.ApplyCue(cue);
    }

    /// <summary>独立登退场指令与行内动作采用相同的舞台投影。</summary>
    public void CommitAction(EraInlineAction action)
    {
        EnsureIdle();
        Current = Current.Apply(action);
    }

    /// <summary>只保存已提交且允许回看的整句。封存、私密台词及播放中不能存档。</summary>
    public EraStageBookmark Capture(string scope, string revision, int nextLine)
    {
        EnsureIdle();
        if (_lastLine is null) throw new InvalidOperationException("当前位置不允许保存舞台。");
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentOutOfRangeException.ThrowIfNegative(nextLine);
        return new(scope, revision, nextLine, Current);
    }

    public async ValueTask PlayAsync(EraDialoguePlan plan, string? speaker, string? expression,
        Func<EraDialogueStep, CancellationToken, ValueTask> present, CancellationToken ct = default)
    {
        EnsureIdle();
        ct.ThrowIfCancellationRequested();
        var next = Current.Project(plan, speaker, expression);
        _playing = true;
        try
        {
            await plan.PlayAsync(present, ct);
            if (_lastLine is not null && plan.IncludeInBacklog)
            {
                _history.AddLast(_lastLine);
                if (_history.Count > _capacity) _history.RemoveFirst();
            }
            else _history.Clear();
            Current = next;
            _lastLine = plan.IncludeInBacklog ? next : null;
        }
        finally { _playing = false; }
    }

    public bool TryRollback()
    {
        EnsureIdle();
        if (_history.Last is not { } last) return false;
        Current = last.Value;
        _lastLine = Current;
        _history.RemoveLast();
        return true;
    }

    /// <summary>切场景、提交选项或结算前调用，禁止回到已产生游戏副作用的位置。</summary>
    public void Seal()
    {
        EnsureIdle();
        _history.Clear();
        _lastLine = null;
    }

    private void EnsureIdle()
    {
        if (_playing) throw new InvalidOperationException("请等待本句演出完成。");
    }
}
