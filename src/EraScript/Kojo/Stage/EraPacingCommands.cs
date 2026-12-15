using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>发出等待提示。宿主可以先构建时间线，在播放时处理时长和输入。</summary>
[EraKojoLibrary(BuiltIn = true)]
public abstract partial class EraPacingCommands
{
    [EraKojoCommand("WAIT", FunctionName = "stage_wait", StageEffect = EraKojoStageEffect.Wait, Detail = "按秒等待",
        Documentation = "`@WAIT 0.5` 向宿主请求停顿半秒。计时由宿主负责。",
        SnippetWithoutAt = "WAIT ${1:0.5}")]
    public abstract ValueTask WaitAsync(double seconds, CancellationToken ct);

    [EraKojoCommand("PAUSE", FunctionName = "stage_pause", StageEffect = EraKojoStageEffect.Pause, Detail = "等待玩家确认后继续",
        SnippetWithoutAt = "PAUSE")]
    public abstract ValueTask PauseAsync(CancellationToken ct);
}
