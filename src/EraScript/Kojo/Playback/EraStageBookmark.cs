using System.Text.Json;
using System.Text.Json.Serialization;

namespace EraScript.Kojo;

/// <summary>宿主的路线版本覆盖剧本、片段、选项及本地化。恢复时重新绘制舞台，不重放已完成的指令。</summary>
public sealed record EraStageBookmark(string Scope, string Revision, int NextLine, EraStageState State)
{
    private const int Format = 1;
    private const int MaxLength = 1024 * 1024;

    [JsonRequired]
    public int Version { get; init; } = Format;

    public string ToJson()
    {
        string json = JsonSerializer.Serialize(this, StageSaveContext.Default.EraStageBookmark);
        if (json.Length > MaxLength) throw new InvalidOperationException("舞台存档过大。");
        return json;
    }

    public static bool TryRead(string? json, string scope, string revision, int lineCount,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out EraStageBookmark? bookmark)
    {
        bookmark = null;
        if (json is not { Length: > 0 and <= MaxLength } ||
            string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(revision)) return false;
        try
        {
            var save = JsonSerializer.Deserialize(json, StageSaveContext.Default.EraStageBookmark);
            if (save is not { Version: Format, State: { Actors: not null, Text: not null } } ||
                save.Scope != scope || save.Revision != revision || save.NextLine < 0 || save.NextLine > lineCount ||
                save.State.Camera is not { Zoom: > 0 } camera || !double.IsFinite(camera.Zoom) ||
                !EraStageCue.IsKey(camera.Anchor) ||
                save.State.Actors.Any(a => string.IsNullOrWhiteSpace(a.Key) || a.Value?.Expression is null ||
                    !EraStageCue.IsKey(a.Value.Appearance)))
                return false;
            bookmark = save;
            return true;
        }
        catch (JsonException) { return false; }
    }
}

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(EraStageBookmark))]
internal partial class StageSaveContext : JsonSerializerContext;
