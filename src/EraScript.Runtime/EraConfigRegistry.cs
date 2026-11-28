using Lua;

namespace EraScript.Runtime;

/// <summary>
/// 由声明式配置块（<c>chara</c>/<c>item</c>/<c>talent</c>/<c>location</c>/<c>event</c>/<c>command</c>）注册的配置条目。
/// </summary>
public sealed record EraConfigEntry(string Kind, string? Key, LuaTable Data);

/// <summary>
/// 声明式配置注册表（替代传统 Era CSV）。
/// </summary>
public sealed class EraConfigRegistry
{
    private readonly List<EraConfigEntry> _entries = [];

    public IReadOnlyList<EraConfigEntry> All => _entries;

    public void Register(string kind, string? key, LuaTable data)
    {
        _entries.Add(new EraConfigEntry(kind, key, data));
    }

    public EraConfigEntry? Find(string kind, string key) =>
        _entries.LastOrDefault(e =>
            string.Equals(e.Kind, kind, StringComparison.Ordinal) &&
            string.Equals(e.Key, key, StringComparison.Ordinal));

    public IReadOnlyList<EraConfigEntry> GetByKind(string kind) =>
        _entries.Where(e => string.Equals(e.Kind, kind, StringComparison.Ordinal)).ToList();

    public void Clear() => _entries.Clear();
}
