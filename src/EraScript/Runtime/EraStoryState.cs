namespace EraScript.Runtime.Abstractions;

/// <summary>一个 VM 的剧本进度。快照只包含标量，不保留表句柄或演出对象。宿主在演出之间保存和恢复。</summary>
public sealed class EraStoryState(IEraLuaBackend backend)
{
    private const string Values = "__era_erk_state";
    private const string Defaults = "__era_erk_defaults";

    public IReadOnlyDictionary<string, object> Capture() => ReadTable(Values).AsReadOnly();

    /// <summary>尚未载入的章节可先恢复，首次声明时再次检查值类型。快照中没有的新字段恢复初值。</summary>
    public void Restore(IReadOnlyDictionary<string, object> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var values = ReadTable(Defaults);
        foreach (var (name, value) in snapshot)
        {
            var scalar = Scalar(name, value);
            if (values.TryGetValue(name, out var initial) && !Compatible(initial, scalar))
                throw new ArgumentException($"状态 {name} 的类型与初值不符。", nameof(snapshot));
            values[name] = scalar;
        }

        // 全部校验通过再发布，避免坏存档改写部分进度。
        var table = backend.CreateTable();
        foreach (var (name, value) in values) backend.SetTableField(table, name, value);
        backend.SetGlobal(Values, table);
    }

    public void Reset() => Restore(new Dictionary<string, object>());

    private Dictionary<string, object> ReadTable(string name)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        if (backend.GetGlobal(name) is not { } table) return values;
        foreach (var (key, value) in backend.ReadDictionary(table))
            if (key is string id) values.Add(id, Scalar(id, value));
        return values;
    }

    internal static bool Compatible(object initial, object value) => (initial, value) switch
    {
        (bool, bool) or (string, string) or (long or double, long or double) => true,
        _ => false
    };

    internal static object Scalar(string name, object? value) => value switch
    {
        _ when string.IsNullOrWhiteSpace(name) => throw new ArgumentException("状态名不能为空。"),
        bool or string or long => value,
        int n => (long)n,
        double n when double.IsFinite(n) => n,
        _ => throw new ArgumentException($"状态 {name} 必须是布尔、字符串或有限数字。")
    };
}
