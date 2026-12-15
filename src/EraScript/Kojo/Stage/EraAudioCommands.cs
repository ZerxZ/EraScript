using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>按资源 ID 控制语音和音乐。资源加载及播放由宿主完成。</summary>
[EraKojoLibrary(BuiltIn = true)]
public abstract partial class EraAudioCommands
{
    [EraKojoCommand("VOICE", AllowInline = true, FunctionName = "stage_voice", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.Voice, Detail = "播放指定语音片段",
        SnippetWithoutAt = "VOICE ${1:welcome_01}")]
    public abstract void Voice(string clip);

    [EraKojoCommand("STOP_VOICE", AllowInline = true, FunctionName = "stage_stop_voice", StageEffect = EraKojoStageEffect.StopVoice,
        Detail = "停止当前语音", SnippetWithoutAt = "STOP_VOICE")]
    public abstract void StopVoice();

    [EraKojoCommand("STOP_BGM", AllowInline = true, FunctionName = "stage_stop_bgm", StageEffect = EraKojoStageEffect.StopBgm,
        Detail = "停止背景音乐", SnippetWithoutAt = "STOP_BGM")]
    public abstract void StopBgm();
}
