using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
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
        [NotNullWhen(true)] out EraStageBookmark? bookmark)
    {
        bookmark = null;
        if (json is not { Length: > 0 and <= MaxLength } ||
            string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(revision)) return false;
        try
        {
            // 用 JsonDocument 显式区分“旧版存档省略了新增字段”与“显式写入非法 null”，
            // 避免 System.Text.Json 源生成构造器把省略的 init 属性（Camera / Appearance）覆写为 null。
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetInt32(root, "Version", out int version) || version != Format) return false;
            if (!TryGetRequiredString(root, "Scope", out string? savedScope) || savedScope != scope) return false;
            if (!TryGetRequiredString(root, "Revision", out string? savedRevision) || savedRevision != revision) return false;
            if (!TryGetInt32(root, "NextLine", out int nextLine) || nextLine < 0 || nextLine > lineCount) return false;
            if (!root.TryGetProperty("State", out var stateEl) || !TryReadState(stateEl, out var state)) return false;

            bookmark = new EraStageBookmark(savedScope, savedRevision, nextLine, state) { Version = version };
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryReadState(JsonElement element, [NotNullWhen(true)] out EraStageState? state)
    {
        state = null;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (!element.TryGetProperty("Actors", out var actorsEl) || !TryReadActors(actorsEl, out var actors)) return false;
        if (!TryGetRequiredString(element, "Text", out string? text)) return false;
        if (!TryReadCamera(element, out var camera)) return false;
        if (!TryGetOptionalString(element, "Background", out string? background)) return false;
        if (!TryGetOptionalString(element, "Voice", out string? voice)) return false;
        if (!TryGetOptionalString(element, "Bgm", out string? bgm)) return false;

        state = new EraStageState
        {
            Actors = actors,
            Text = text,
            Camera = camera,
            Background = background,
            Voice = voice,
            Bgm = bgm
        };
        return true;
    }

    private static bool TryReadActors(JsonElement element, [NotNullWhen(true)] out ImmutableDictionary<string, EraStageActor>? actors)
    {
        actors = null;
        if (element.ValueKind != JsonValueKind.Object) return false;
        var builder = ImmutableDictionary.CreateBuilder<string, EraStageActor>();
        foreach (var entry in element.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object) return false;
            var obj = entry.Value;

            string expression = "normal";
            if (obj.TryGetProperty("Expression", out var exprEl))
            {
                if (exprEl.ValueKind != JsonValueKind.String) return false;
                expression = exprEl.GetString()!;
            }

            if (!TryGetOptionalString(obj, "Position", out string? position)) return false;

            bool isSpeaking = false;
            if (obj.TryGetProperty("IsSpeaking", out var speakingEl))
            {
                if (speakingEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                isSpeaking = speakingEl.GetBoolean();
            }

            string appearance = "default";
            if (obj.TryGetProperty("Appearance", out var appearanceEl))
            {
                if (appearanceEl.ValueKind != JsonValueKind.String) return false;
                appearance = appearanceEl.GetString()!;
            }
            if (!EraStageCue.IsKey(appearance)) return false;

            builder[entry.Name] = new EraStageActor(expression, position, isSpeaking) { Appearance = appearance };
        }
        actors = builder.ToImmutable();
        return true;
    }

    private static bool TryReadCamera(JsonElement stateEl, [NotNullWhen(true)] out EraStageCamera? camera)
    {
        camera = new EraStageCamera();
        if (!stateEl.TryGetProperty("Camera", out var camEl)) return true;
        if (camEl.ValueKind != JsonValueKind.Object) return false;

        string anchor = "center";
        if (camEl.TryGetProperty("Anchor", out var anchorEl))
        {
            if (anchorEl.ValueKind != JsonValueKind.String) return false;
            anchor = anchorEl.GetString()!;
        }
        if (!EraStageCue.IsKey(anchor)) return false;

        double zoom = 1;
        if (camEl.TryGetProperty("Zoom", out var zoomEl))
        {
            if (zoomEl.ValueKind != JsonValueKind.Number || !zoomEl.TryGetDouble(out zoom)) return false;
        }
        if (!double.IsFinite(zoom) || zoom <= 0) return false;

        camera = new EraStageCamera(anchor, zoom);
        return true;
    }

    private static bool TryGetInt32(JsonElement obj, string name, out int value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static bool TryGetRequiredString(JsonElement obj, string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString();
        return value is not null;
    }

    private static bool TryGetOptionalString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString();
        return true;
    }
}

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(EraStageBookmark))]
internal partial class StageSaveContext : JsonSerializerContext;
