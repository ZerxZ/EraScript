using System.Buffers;
using System.Text;
using System.Text.Json;

namespace EraScript.Runtime.Abstractions;

/// <summary>宿主存档与静态试走共用的扁平 JSON 格式。保留尚未载入的章节的字段。</summary>
public static class EraStorySnapshot
{
    public static IReadOnlyDictionary<string, object> FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("剧本快照需要 JSON 对象。");
        var snapshot = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.EnumerateObject())
        {
            object? value = item.Value.ValueKind switch
            {
                JsonValueKind.String => item.Value.GetString(),
                JsonValueKind.True or JsonValueKind.False => item.Value.GetBoolean(),
                JsonValueKind.Number when item.Value.TryGetInt64(out long number) => number,
                JsonValueKind.Number => item.Value.GetDouble(),
                _ => null
            };
            if (!snapshot.TryAdd(item.Name, EraStoryState.Scalar(item.Name, value)))
                throw new ArgumentException($"剧本快照有重复的状态 {item.Name}。");
        }
        return snapshot.AsReadOnly();
    }

    public static string ToJson(IReadOnlyDictionary<string, object> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var values = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in snapshot) values.Add(name, EraStoryState.Scalar(name, value));

        // 直接用 Utf8JsonWriter 写入扁平标量，零反射且兼容 NativeAOT / IL Trimming。
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
            {
                switch (value)
                {
                    case bool b: writer.WriteBoolean(name, b); break;
                    case long l: writer.WriteNumber(name, l); break;
                    case double d: writer.WriteNumber(name, d); break;
                    case string s: writer.WriteString(name, s); break;
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
