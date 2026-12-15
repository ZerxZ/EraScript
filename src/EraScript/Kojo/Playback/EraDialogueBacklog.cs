namespace EraScript.Kojo;

public enum EraBacklogKind { Dialogue, Narration, Choice }

/// <summary>已呈现内容的快照。Id 是台词 ID 或选项 ID，Voice 是候选资源键。</summary>
public sealed record EraBacklogEntry(
    EraBacklogKind Kind, string Text, string? Speaker = null, string? Expression = null,
    string? Id = null, string? Voice = null);

/// <summary>每个阅读会话独立持有。宿主在展示完成后记录，不保留 Lua 表，也不重跑剧情。</summary>
public sealed class EraDialogueBacklog
{
    private readonly Queue<EraBacklogEntry> _entries = new();

    public EraDialogueBacklog(int capacity = 200)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        Capacity = capacity;
    }

    public int Capacity { get; }
    public int Count => _entries.Count;
    public IReadOnlyList<EraBacklogEntry> Snapshot() => _entries.ToArray();
    public void Clear() => _entries.Clear();

    public void RecordLine(EraDialoguePlan plan, string speaker, string expression, string? displayedText = null)
    {
        if (!plan.IncludeInBacklog) return;
        string? voice = plan.Steps.FirstOrDefault(s => s.Kind == EraDialogueStepKind.Voice)?.Value;
        Append(new(EraBacklogKind.Dialogue, displayedText ?? plan.VisibleText,
            plan.DisplayName ?? speaker, expression, plan.Id, voice));
    }

    public void RecordNarration(string displayedText) => Append(new(EraBacklogKind.Narration, displayedText));

    public bool RecordChoice(EraChoiceMenu menu, string? selectedId)
    {
        if (menu.Selected(selectedId) is not { } choice) return false;
        Append(new(EraBacklogKind.Choice, choice.Label, Id: choice.Id));
        return true;
    }

    private void Append(EraBacklogEntry entry)
    {
        if (_entries.Count == Capacity) _entries.Dequeue();
        _entries.Enqueue(entry);
    }
}
