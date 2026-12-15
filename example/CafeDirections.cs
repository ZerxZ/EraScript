using EraScript.Kojo;

namespace EraScript.Example;

// 示例只记录演出顺序。实际宿主可在相同回调中更新界面。
internal sealed class CafeCaptions(List<string> timeline) : EraCaptionCommands
{
    public override void Title(string text) => timeline.Add($"标题 {text}");
    public override void Caption(string text) => timeline.Add($"字幕 {text}");
    public override void Clear() => timeline.Add("清空对话框");
}

internal sealed class CafeCast(List<string> timeline) : EraCastCommands
{
    public override void Show(string actor, string? expression, string? position) =>
        timeline.Add($"登场 {actor} · {expression ?? "normal"} · {position ?? "center"}");
    public override void Hide(string actor) => timeline.Add($"退场 {actor}");
    public override void HideAll() => timeline.Add("全员退场");
}
