using EraScript.Runtime.Abstractions;

namespace EraScript.Kojo;

/// <summary>宿主按玩家偏好设置的事件开关。未标记事件始终允许，有多个标签时需要全部开启。</summary>
public sealed class EraEventFilter
{
    internal const string QueryName = "tags_enabled";
    private readonly Dictionary<string, bool> _overrides = new(StringComparer.OrdinalIgnoreCase);

    public bool EnabledByDefault { get; set; } = true;

    public void SetEnabled(string tag, bool enabled) => _overrides[Key(tag)] = enabled;
    public bool IsEnabled(string tag) => _overrides.GetValueOrDefault(Key(tag), EnabledByDefault);

    public void Reset()
    {
        _overrides.Clear();
        EnabledByDefault = true;
    }

    public bool Allows(IReadOnlyList<string> tags)
    {
        foreach (var tag in tags)
            if (!IsEnabled(tag)) return false;
        return true;
    }

    // @CALL、@JUMP 和宿主直接持有的函数句柄也会进入此检查，不能绕过分发器。
    public void Install(IEraLuaBackend backend)
    {
        backend.RegisterFunction("__era_tags_enabled", Check);
        backend.RegisterFunction(QueryName, Check);
    }

    private ValueTask<object?> Check(object?[] args, CancellationToken _) =>
        ValueTask.FromResult<object?>(args.Length > 0 &&
            args.All(arg => arg is string tag && !string.IsNullOrWhiteSpace(tag) && IsEnabled(tag)));

    private static string Key(string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        return tag.Trim();
    }
}
