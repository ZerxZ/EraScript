using System.Collections.Immutable;
using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>同一角色再次登场时，未指定的表情和站位沿用上一次的值。</summary>
public sealed record EraStageActor(string Expression = "normal", string? Position = null, bool IsSpeaking = false)
{
    public string Appearance { get; init; } = "default";

    internal EraStageActor Show(string? expression, string? position) =>
        this with { Expression = expression ?? Expression, Position = position ?? Position };
}

/// <summary>一帧台词与立绘状态。只保留资源键和可见正文，不持有 VM、播放器或宿主对象。</summary>
public sealed record EraStageState
{
    [System.Text.Json.Serialization.JsonRequired]
    public ImmutableDictionary<string, EraStageActor> Actors { get; init; } =
        ImmutableDictionary<string, EraStageActor>.Empty;
    [System.Text.Json.Serialization.JsonRequired]
    public string Text { get; init; } = "";
    public EraStageCamera Camera { get; init; } = new();
    public string? Background { get; init; }
    public string? Voice { get; init; }
    public string? Bgm { get; init; }

    private EraStageState Silence()
    {
        var actors = Actors;
        foreach (var (id, actor) in Actors)
            if (actor.IsSpeaking) actors = actors.SetItem(id, actor with { IsSpeaking = false });
        return this with { Actors = actors, Text = "" };
    }

    public EraStageState ApplyCue(EraStageCue cue) => cue.Effect switch
    {
        EraKojoStageEffect.ChangeScene => this with { Background = cue.Target },
        EraKojoStageEffect.FrameCamera when cue.Camera is { } camera => this with { Camera = camera },
        EraKojoStageEffect.MoveCharacter when Actors.TryGetValue(cue.Target, out var actor) =>
            this with { Actors = Actors.SetItem(cue.Target, actor with { Position = cue.Preset }) },
        EraKojoStageEffect.ChangeExpression when Actors.TryGetValue(cue.Target, out var actor) =>
            this with { Actors = Actors.SetItem(cue.Target, actor with { Expression = cue.Preset }) },
        EraKojoStageEffect.ChangeAppearance when Actors.TryGetValue(cue.Target, out var actor) =>
            this with { Actors = Actors.SetItem(cue.Target, actor with { Appearance = cue.Preset }) },
        _ => this
    };

    public EraStageState Apply(EraInlineAction action)
    {
        if (action.Cue is { } cue) return ApplyCue(cue);
        var args = action.Arguments;
        switch (action.Effect)
        {
            case EraKojoStageEffect.ShowCharacter:
                var actor = Actors.GetValueOrDefault(args[0]) ?? new EraStageActor();
                var visible = actor.Show(args.ElementAtOrDefault(1), args.ElementAtOrDefault(2));
                return this with { Actors = Actors.SetItem(args[0], visible) };
            case EraKojoStageEffect.HideCharacter: return this with { Actors = Actors.Remove(args[0]) };
            case EraKojoStageEffect.HideAll: return this with { Actors = Actors.Clear() };
            case EraKojoStageEffect.ClearDialogue: return Silence();
            case EraKojoStageEffect.Voice: return this with { Voice = args[0] };
            case EraKojoStageEffect.StopVoice: return this with { Voice = null };
            case EraKojoStageEffect.Bgm: return this with { Bgm = args[0] };
            case EraKojoStageEffect.StopBgm: return this with { Bgm = null };
            default: return this;
        }
    }

    public EraStageState Project(EraDialoguePlan plan, string? speaker = null, string? expression = null)
    {
        var next = Silence() with { Voice = plan.VoiceKey };
        IReadOnlyList<string> speakers = plan.SpeakerIds.Count > 0 ? plan.SpeakerIds : speaker is null ? [] : [speaker];
        var actors = next.Actors;
        foreach (var id in speakers)
        {
            var actor = actors.GetValueOrDefault(id) ?? new EraStageActor();
            actors = actors.SetItem(id, actor.Show(expression, null) with { IsSpeaking = true });
        }
        next = next with { Actors = actors };
        var text = new System.Text.StringBuilder();
        foreach (var step in plan.Steps)
        {
            if (step.ClearsDialogue) text.Clear();
            if (step.Kind == EraDialogueStepKind.Clear) next = next.Silence();
            if (step.Kind == EraDialogueStepKind.Text) text.Append(step.Value);
            foreach (var action in step.StageActions) next = next.Apply(action);
        }
        return next with { Text = text.ToString() };
    }
}
