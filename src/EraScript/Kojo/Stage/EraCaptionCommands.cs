using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>章节标题、过场字幕与对话框。标题和字幕各自提取为一条翻译。</summary>
[EraKojoLibrary(BuiltIn = true)]
public abstract partial class EraCaptionCommands
{
    [EraKojoCommand("TITLE", FunctionName = "stage_title", ArgumentStyle = EraKojoArgumentStyle.Text,
        Localized = true, StageEffect = EraKojoStageEffect.Title, Detail = "显示章节标题",
        Documentation = "`@TITLE 第一幕 雨夜` 直接读取整行标题。支持命名占位符。",
        SnippetWithoutAt = "TITLE ${1:第一幕}")]
    public abstract void Title(string text);

    [EraKojoCommand("CAPTION", FunctionName = "stage_caption", ArgumentStyle = EraKojoArgumentStyle.Text,
        Localized = true, StageEffect = EraKojoStageEffect.Caption, Detail = "显示过场字幕",
        Documentation = "`@CAPTION 三天后，旧车站。` 直接读取整行字幕。支持命名占位符。",
        SnippetWithoutAt = "CAPTION ${1:三天后}")]
    public abstract void Caption(string text);

    [EraKojoCommand("CLEAR", AllowInline = true, FunctionName = "stage_clear", StageEffect = EraKojoStageEffect.ClearDialogue,
        Detail = "清空当前对话框，保留角色、历史和背景", SnippetWithoutAt = "CLEAR")]
    public abstract void Clear();
}
