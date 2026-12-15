using EraScript.Kojo;

namespace EraScript.Visual;

/// <summary>同一片段可能被传入不同参数多次调用。按源码位置保留每种判定的次数。</summary>
public enum ErkBranchOutcome { Taken, Rejected, Skipped, Hidden, Locked, Available, Missed, InvalidWeight, Unknown }

public sealed record ErkPreviewBranch(string FilePath, string Section, int Line, int Depth, string Header,
    string? Condition, string? Lock, string? Reason, string? FirstLine, IReadOnlyDictionary<ErkBranchOutcome, int> Outcomes);

/// <summary>试走时只计数，结束后按源码顺序补入未访问的分支。不会再次计算条件或消耗随机数。</summary>
internal sealed class ErkBranchTrace
{
    private readonly Dictionary<ErkVisualBlock, int> _visits = [];
    private readonly Dictionary<(ErkVisualBlock Group, string Id), Dictionary<ErkBranchOutcome, int>> _counts = [];

    internal void Enter(ErkVisualBlock group) => _visits[group] = _visits.GetValueOrDefault(group) + 1;

    internal void Record(ErkVisualBlock group, string id, ErkBranchOutcome outcome)
    {
        if (!_counts.TryGetValue((group, id), out var counts)) _counts[(group, id)] = counts = [];
        counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
    }

    internal static string ChoiceId(ErkChoiceItem choice, int index) =>
        string.IsNullOrEmpty(choice.ChoiceId) ? $"choice_{index}" : choice.ChoiceId;

    internal IReadOnlyList<ErkPreviewBranch> Describe(ErkVisualDocument root)
    {
        var result = new List<ErkPreviewBranch>();
        foreach (var doc in root.Fragments.Values.Prepend(root).Distinct())
            foreach (var section in doc.Sections)
                Visit(doc, section.Name, section.Blocks, 0, result);
        return result.AsReadOnly();
    }

    private void Visit(ErkVisualDocument doc, string section, List<ErkVisualBlock> blocks, int depth,
        List<ErkPreviewBranch> result)
    {
        string Text(string value) => KojoTextTemplate.Preview(value, doc.Texts);
        foreach (var group in blocks)
        {
            if (group.Body != null) Visit(doc, section, group.Body, depth, result);

            void Add(string id, int line, string header, string? condition, string? locked, string? reason,
                List<ErkVisualBlock> body)
            {
                var counts = _counts.GetValueOrDefault((group, id)) ?? [];
                int skipped = _visits.GetValueOrDefault(group) - counts.Values.Sum();
                if (skipped > 0) counts[ErkBranchOutcome.Skipped] = skipped;
                var first = body.FirstOrDefault(b => b.Kind != "comment");
                string? sample = first?.Text is { } text ? Text(text) : first?.Code;
                result.Add(new(doc.FilePath, section, line, depth, header, condition, locked, reason,
                    sample, counts.AsReadOnly()));
                Visit(doc, section, body, depth + 1, result);
            }

            int index = 0;
            foreach (var branch in group.Branches ?? [])
            {
                index++;
                bool pool = group.Kind == "random";
                string header = group.Kind == "while" ? "@WHILE" : pool ? $"@RANDOM #{index}" : branch.Condition == null ? "@ELSE" : index == 1 ? "@IF" : "@ELSEIF";
                Add(branch.Id, branch.Line, header, pool ? branch.CaseHeader : branch.Condition, null, null, branch.Blocks);
            }
            foreach (var item in group.Choices ?? [])
            {
                string key = ChoiceId(item, ++index);
                Add(item.Id, item.Line, $"@CHOICE {key} · {Text(item.Label)}", item.When, item.Lock,
                    item.Reason == null ? null : Text(item.Reason), item.Blocks);
            }
        }
    }
}
