using EraScript.Kojo;

namespace EraScript.Tests;

internal sealed class RecordingCast(List<string> events) : EraCastCommands
{
    public override void Show(string actor, string? expression, string? position) =>
        events.Add($"{actor}:{expression}:{position}");
    public override void Hide(string actor) => events.Add("hide " + actor);
    public override void HideAll() => events.Add("hide all");
}

internal sealed class RecordingCaptions(List<string> events) : EraCaptionCommands
{
    public override void Title(string text) => events.Add(text);
    public override void Caption(string text) => events.Add(text);
    public override void Clear() => events.Add("clear");
}
