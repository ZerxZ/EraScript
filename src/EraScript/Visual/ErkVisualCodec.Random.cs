using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Parsing;

namespace EraScript.Visual;

public static partial class ErkVisualCodec
{
    private static ErkVisualBlock ParseRandom(List<ErkKojoParser.SourceLine> lines, ref int idx,
        EraKojoCatalog rules, Func<string, string> nextId, bool inSpeakerBlock)
    {
        var start = lines[idx++];
        var pool = new ErkVisualBlock { Id = nextId("random"), Kind = "random", Line = start.LineNumber, Branches = [] };
        while (idx < lines.Count)
        {
            var line = lines[idx];
            if (string.IsNullOrWhiteSpace(line.Trimmed)) { idx++; continue; }
            if (line.Indent <= start.Indent) break;
            if (line.Trimmed.StartsWith("//", StringComparison.Ordinal)) { idx++; continue; }
            var item = new ErkConditionBranch { Id = nextId("case"), Line = line.LineNumber };
            if (ErkKojoParser.TryStripCaseLine(rules, line.Trimmed, out var header))
            {
                idx++;
                item.CaseHeader = header;
                item.Blocks = ParseBlockList(lines, ref idx, line.Indent + 1, rules, nextId, inSpeakerBlock);
            }
            else item.Blocks = [ParseLine(lines, ref idx, rules, nextId, inSpeakerBlock)];
            pool.Branches.Add(item);
        }
        return pool;
    }

    private sealed partial class RouteWalker
    {
        private readonly Random _random;

        private ErkConditionBranch? Draw(ErkVisualBlock pool)
        {
            Trace.Enter(pool);
            int total = 0;
            var ranges = new List<(int End, ErkConditionBranch Item)>();
            foreach (var item in pool.Branches ?? [])
            {
                var errors = new List<EraDiagnostic>();
                var (weight, when, tags) = ErkKojoParser.ReadRandomCase(_rules, item.CaseHeader ?? "",
                    new SourceSpan(_doc.FilePath, item.Line, 1, 1), errors);
                if (errors.Count != 0)
                {
                    Unsupported(pool);
                    Trace.Record(pool, item.Id, ErkBranchOutcome.Unknown);
                    break;
                }
                if (!_eventFilter.Allows(tags))
                {
                    Trace.Record(pool, item.Id, ErkBranchOutcome.Rejected);
                    continue;
                }
                if (when is not null)
                {
                    if (!_constants.TryEvaluate(when, out var value) || value is not bool enabled)
                    {
                        _stop = new(_lines, [], ErkPreviewStop.UnknownCondition, item.Line, item.CaseHeader);
                        Trace.Record(pool, item.Id, ErkBranchOutcome.Unknown);
                        break;
                    }
                    if (!enabled)
                    {
                        Trace.Record(pool, item.Id, ErkBranchOutcome.Rejected);
                        continue;
                    }
                }
                object? amount = 1L;
                if (weight is not null && (!_constants.TryEvaluate(weight, out amount) || amount is not (long or double)))
                {
                    _stop = new(_lines, [], ErkPreviewStop.Unsupported, item.Line, item.CaseHeader);
                    Trace.Record(pool, item.Id, ErkBranchOutcome.Unknown);
                    break;
                }
                double number = Convert.ToDouble(amount);
                if (number <= 0 || number > int.MaxValue - total || number != Math.Truncate(number))
                {
                    Trace.Record(pool, item.Id, ErkBranchOutcome.InvalidWeight);
                    continue;
                }
                total += (int)number;
                ranges.Add((total, item));
            }
            ErkConditionBranch? selected = null;
            if (total > 0 && _stop is null)
            {
                int roll = _random.Next(total);
                selected = ranges.First(range => roll < range.End).Item;
            }
            foreach (var (_, item) in ranges)
                Trace.Record(pool, item.Id, selected is null ? ErkBranchOutcome.Available :
                    selected == item ? ErkBranchOutcome.Taken : ErkBranchOutcome.Missed);
            return selected;
        }
    }
}
