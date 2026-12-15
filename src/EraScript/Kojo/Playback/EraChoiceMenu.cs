using EraScript.Runtime.Abstractions;

namespace EraScript.Kojo;

public sealed record EraChoice(string Id, string Label, bool Locked, string? Reason);

/// <summary>在 ask 回调内复制标准字段。自定义字段仍可从原始参数表读取。</summary>
public sealed class EraChoiceMenu
{
    private EraChoiceMenu(List<EraChoice> visible) => Choices = visible.AsReadOnly();

    public IReadOnlyList<EraChoice> Choices { get; }
    public EraChoice? Selected(string? id) => Choices.FirstOrDefault(c => !c.Locked && c.Id == id);

    public static EraChoiceMenu Read(IEraLuaBackend backend, object options)
    {
        var visible = new List<EraChoice>();
        foreach (var item in backend.ReadArray(options))
        {
            if (item is null) continue;
            object? Field(string key) => backend.GetTableField(item, key);
            if (Field("when") is false) continue;
            if (Field("id") is not string id || Field("label") is not string label)
                throw new ArgumentException("选项需要字符串 id 和 label。", nameof(options));
            visible.Add(new(id, label, Field("lock") is true, Field("reason") as string));
        }
        return new(visible);
    }
}
