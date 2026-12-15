using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>运行时和静态路线共用的台词解析器。只读取标量字段。</summary>
internal sealed class EraDialoguePlanner
{
    private readonly EraKojoCatalog _rules;
    private readonly (Regex Pattern, EraKojoPacingEffect Effect)[] _tags;

    internal EraDialoguePlanner(EraKojoCatalog rules)
    {
        _rules = rules;
        _tags = _rules.PacingTags.Select(tag =>
            (new Regex(@"\A(?:" + tag.RegexPattern + @")\z",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)), tag.Effect)).ToArray();
    }

    internal EraDialoguePlan Plan(string text, Func<string, object?> field)
    {
        string? id = field("id") as string;
        string? voice = field("voice") as string ?? id;
        double speed = field("speed") switch { double n => n, long n => n, int n => n, _ => 1d };
        var steps = new List<EraDialogueStep>();
        if (!string.IsNullOrEmpty(voice)) steps.Add(new(EraDialogueStepKind.Voice, voice));
        bool autoAdvance = AppendText(text, steps) || field("auto") is true;
        bool implicitConfirm = !autoAdvance && steps.LastOrDefault()?.Kind != EraDialogueStepKind.Confirm;
        if (implicitConfirm)
            steps.Add(new(EraDialogueStepKind.Confirm));
        return new(id, double.IsFinite(speed) && speed > 0 ? speed : 1, steps.ToArray())
        {
            HasImplicitConfirmation = implicitConfirm,
            SpeakerIds = field(KojoSpeakerGroup.Field) is string names ? Array.AsReadOnly(names.Split(',')) : [],
            DisplayName = field("display_name") as string,
            IncludeInBacklog = field("log") is not false
        };
    }

    private bool AppendText(string text, List<EraDialogueStep> steps)
    {
        bool autoAdvance = false;
        var visible = new StringBuilder();
        void Flush()
        {
            if (visible.Length == 0) return;
            steps.Add(new(EraDialogueStepKind.Text, visible.ToString()));
            visible.Clear();
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '[' or ']')
            {
                visible.Append(text[++i]);
                continue;
            }

            if (text[i] != '[')
            {
                visible.Append(text[i]);
                continue;
            }

            int close = text.IndexOf(']', i + 1);
            if (close < 0)
            {
                visible.Append(text, i, text.Length - i);
                break;
            }

            string body = text[(i + 1)..close];
            if (body.StartsWith('@') && EraInlineAction.ReadGroup(_rules, body) is { } actions)
            {
                Flush();
                steps.Add(actions.Count == 1
                    ? new EraDialogueStep(EraDialogueStepKind.Stage, body) { Action = actions[0] }
                    : new EraDialogueStep(EraDialogueStepKind.Parallel, body) { ParallelActions = actions });
                i = close;
                continue;
            }
            var effect = MatchTag(body);
            i = close;
            if (effect == EraKojoPacingEffect.AutoAdvance)
            {
                // 不撤销显式确认。忽略标记后的行尾空白，避免它另起一段。
                if (!text.AsSpan(close + 1).IsWhiteSpace()) continue;
                autoAdvance = true;
                break;
            }
            if (effect == EraKojoPacingEffect.LineBreak) visible.Append('\n');
            else if (ToStep(effect, body) is { } step)
            {
                if (step is { Kind: EraDialogueStepKind.Delay, Seconds: 0 }) continue;
                Flush();
                steps.Add(step);
                if (step.Kind == EraDialogueStepKind.Confirm && text.AsSpan(close + 1).IsWhiteSpace())
                    break;
            }
            else visible.Append('[').Append(body).Append(']');
        }

        Flush();
        return autoAdvance;
    }

    private EraKojoPacingEffect? MatchTag(string body)
    {
        foreach (var tag in _tags)
            if (tag.Pattern.IsMatch(body)) return tag.Effect;
        return null;
    }

    private static EraDialogueStep? ToStep(EraKojoPacingEffect? effect, string body) => effect switch
    {
        EraKojoPacingEffect.Host => new(EraDialogueStepKind.Tag, body),
        EraKojoPacingEffect.Beat => new(EraDialogueStepKind.Delay, Seconds: 0.25),
        EraKojoPacingEffect.Confirm => new(EraDialogueStepKind.Confirm),
        EraKojoPacingEffect.Clear => new(EraDialogueStepKind.Clear),
        EraKojoPacingEffect.Delay when TrySeconds(body, out double seconds) =>
            new(EraDialogueStepKind.Delay, Seconds: seconds),
        _ => null,
    };

    private static bool TrySeconds(string body, out double seconds)
    {
        int start = body.Length;
        while (start > 0 && (char.IsAsciiDigit(body[start - 1]) || body[start - 1] == '.')) start--;
        return double.TryParse(body.AsSpan(start), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out seconds) && double.IsFinite(seconds);
    }
}
