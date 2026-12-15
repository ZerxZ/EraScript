using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>控制角色的出入场和站位。名称由宿主自己的角色与立绘目录解析。</summary>
[EraKojoLibrary(BuiltIn = true)]
public abstract partial class EraCastCommands
{
    [EraKojoCommand("SHOW", AllowInline = true, FunctionName = "stage_show", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.ShowCharacter, Detail = "显示角色，可指定表情和站位",
        Documentation = "`@SHOW aria smile left` 让角色登场。省略表情或站位时由宿主决定。",
        SnippetWithoutAt = "SHOW ${1:aria} ${2:smile} ${3:left}")]
    public abstract void Show(string actor, string? expression = null, string? position = null);

    [EraKojoCommand("HIDE", AllowInline = true, FunctionName = "stage_hide", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.HideCharacter, Detail = "让一位角色退场",
        SnippetWithoutAt = "HIDE ${1:aria}")]
    public abstract void Hide(string actor);

    [EraKojoCommand("HIDE_ALL", AllowInline = true, FunctionName = "stage_hide_all", StageEffect = EraKojoStageEffect.HideAll,
        Detail = "让所有角色退场，保留背景", SnippetWithoutAt = "HIDE_ALL")]
    public abstract void HideAll();
}
