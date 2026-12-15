using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>剧本中的行内命令只携带数据。宿主可以按演出语义选择支持的效果。</summary>
public sealed record EraInlineAction(string Directive, EraKojoStageEffect Effect, IReadOnlyList<string> Arguments)
{
    public EraStageCue? Cue => EraStageCue.Parse(Effect, Arguments.ElementAtOrDefault(0),
        Arguments.ElementAtOrDefault(1), Arguments.ElementAtOrDefault(2));

    private static EraInlineAction? Read(EraKojoCatalog rules, string body, IReadOnlySet<string>? parameters = null)
    {
        if (!rules.TryMatchActionDirective(body, out var command, out var rest, out bool call) ||
            call || !command.SupportsInline) return null;
        if (command.ArgumentStyle != EraKojoArgumentStyle.Names && rest.Length != 0) return null;
        var args = command.ReadLiteralArguments(rest);
        if (!command.AcceptsCount(args.Length) || args.Any(arg => !IsName(arg, parameters)) ||
            !EraStageCue.ValidTemplate(command.StageEffect, args)) return null;
        return new(command.DirectiveName!, command.StageEffect, Array.AsReadOnly(args));
    }

    internal string Code => Arguments.Count == 0 ? $"@{Directive}" : $"@{Directive} {string.Join(" ", Arguments)}";

    // 先验证整组，再向宿主交付。翻译或插值导致组内冲突时，也不能只执行其中一半。
    internal static IReadOnlyList<EraInlineAction>? ReadGroup(EraKojoCatalog rules, string body,
        IReadOnlySet<string>? parameters = null)
    {
        if (!body.Contains('&')) return Read(rules, body, parameters) is { } one ? [one] : null;
        var actions = new List<EraInlineAction>();
        var actors = new HashSet<string>(StringComparer.Ordinal);
        var channels = new HashSet<EraKojoStageEffect>();
        foreach (string part in body.Split('&', StringSplitOptions.TrimEntries))
        {
            if (!part.StartsWith('@') || Read(rules, part, parameters) is not { } action) return null;
            switch (action.Effect)
            {
                case EraKojoStageEffect.ShowCharacter or EraKojoStageEffect.HideCharacter
                    or EraKojoStageEffect.AnimateCharacter or EraKojoStageEffect.MoveCharacter
                    or EraKojoStageEffect.ChangeExpression or EraKojoStageEffect.ChangeAppearance:
                    if (channels.Contains(EraKojoStageEffect.HideAll) || action.Arguments.Count == 0 ||
                        !actors.Add(action.Arguments[0])) return null;
                    break;
                case EraKojoStageEffect.HideAll when actors.Count != 0:
                case EraKojoStageEffect.None:
                    return null;
                default:
                    var channel = action.Effect switch
                    {
                        EraKojoStageEffect.StopVoice => EraKojoStageEffect.Voice,
                        EraKojoStageEffect.StopBgm => EraKojoStageEffect.Bgm,
                        _ => action.Effect
                    };
                    if (!channels.Add(channel)) return null;
                    break;
            }
            actions.Add(action);
        }
        return actions.AsReadOnly();
    }

    private static bool IsName(string arg, IReadOnlySet<string>? parameters)
    {
        if (parameters is not null && arg.StartsWith('{') && arg.EndsWith('}'))
            return parameters.Contains(arg[1..^1]);
        return EraStageCue.IsKey(arg);
    }

    // 检查源码或投影静态预览时，复用与播放器相同的字面量白名单。
    internal static string Project(string text, EraKojoCatalog rules, Action<string, EraInlineAction>? record = null,
        Action<int, string>? error = null, IReadOnlySet<string>? parameters = null, bool afterClearOnly = false)
    {
        if (!text.Contains("[@", StringComparison.Ordinal)) return text;
        var visible = new System.Text.StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '[' or ']')
            {
                visible.Append(text[++i]);
                continue;
            }
            if (text[i] != '[' || i + 1 >= text.Length || text[i + 1] != '@')
            {
                visible.Append(text[i]);
                continue;
            }
            int close = text.IndexOf(']', i + 2);
            if (close < 0)
            {
                error?.Invoke(i, "行内演出缺少右方括号。");
                visible.Append(text[i..]);
                break;
            }
            string body = text[(i + 1)..close];
            if (ReadGroup(rules, body, parameters) is { } actions)
            {
                if (afterClearOnly && actions.Any(a => a.Effect == EraKojoStageEffect.ClearDialogue)) visible.Clear();
                foreach (var action in actions) record?.Invoke(actions.Count == 1 ? body : action.Code, action);
            }
            else
            {
                error?.Invoke(i, $"无效的行内演出 [{body}]。仅允许已启用的字面量命令，并行命令不能同时修改同一角色或通道。");
                visible.Append(text[i..(close + 1)]);
            }
            i = close;
        }
        return visible.ToString();
    }
}
