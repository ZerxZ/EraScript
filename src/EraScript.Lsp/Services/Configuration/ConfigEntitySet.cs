using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>按首次声明顺序枚举，重名项取最后一份声明。仅修改值时共享键的位置，旧查询仍持有原来的值。</summary>
internal sealed class ConfigEntitySet : IReadOnlyDictionary<string, ErcEntityInfo>
{
    private readonly Dictionary<string, int> _positions;
    private ImmutableList<ErcEntityInfo> _values;

    internal ConfigEntitySet()
    {
        _positions = new(StringComparer.Ordinal);
        _values = [];
    }

    private ConfigEntitySet(Dictionary<string, int> positions, ImmutableList<ErcEntityInfo> values)
    {
        _positions = positions;
        _values = values;
    }

    // 仅全量索引构建阶段允许增加键。发布后通过 Replace 产生新的快照。
    internal void Add(ErcEntityInfo info)
    {
        if (_positions.TryAdd(info.Key, _values.Count)) _values = _values.Add(info);
        else _values = _values.SetItem(_positions[info.Key], info);
    }

    internal ConfigEntitySet Replace(ErcEntityInfo original, ErcEntityInfo edited)
    {
        int position = _positions[original.Key];
        if (!ReferenceEquals(_values[position], original)) return this;
        return new(_positions, _values.SetItem(position, edited));
    }

    public int Count => _values.Count;
    public IEnumerable<string> Keys => _positions.Keys;
    public IEnumerable<ErcEntityInfo> Values => _values;
    public ErcEntityInfo this[string key] => _values[_positions[key]];
    public bool ContainsKey(string key) => _positions.ContainsKey(key);

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out ErcEntityInfo value)
    {
        bool found = _positions.TryGetValue(key, out int index);
        value = found ? _values[index] : null;
        return found;
    }

    public IEnumerator<KeyValuePair<string, ErcEntityInfo>> GetEnumerator()
    {
        foreach (var info in _values) yield return new(info.Key, info);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
