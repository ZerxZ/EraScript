using EraScript.Ast;
using EraScript.Lexing;

namespace EraScript.Lsp.Services;

/// <summary>仅保存名称与文件的双向关系。作用域、导入目标和最终编辑范围由对应语言的查询负责。</summary>
internal sealed class LspReferenceIndex
{
    private readonly Dictionary<string, HashSet<string>> _pathsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _namesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private bool _discover = true;

    internal bool IsCurrent => !_discover && _dirty.Count == 0;
    internal bool NeedsDiscovery => _discover;

    internal void Invalidate(string path, bool membershipMayChange)
    {
        _dirty.Add(path);
        _discover |= membershipMayChange;
    }

    // 创建、关闭和磁盘通知需要重新确认目录边界。普通输入只处理当前缓冲区。
    internal string[] Pending(HashSet<string>? discovered)
    {
        if (discovered is null) return _dirty.ToArray();
        var changes = new HashSet<string>(_dirty, StringComparer.OrdinalIgnoreCase);
        foreach (var path in discovered)
            if (!_namesByPath.ContainsKey(path)) changes.Add(path);
        foreach (var path in _namesByPath.Keys)
            if (!discovered.Contains(path)) changes.Add(path);
        return changes.ToArray();
    }

    internal void Apply(Dictionary<string, HashSet<string>?> changes)
    {
        foreach (var (path, names) in changes)
        {
            if (_namesByPath.Remove(path, out var previous))
            {
                foreach (var name in previous)
                {
                    var paths = _pathsByName[name];
                    paths.Remove(path);
                    if (paths.Count == 0) _pathsByName.Remove(name);
                }
            }

            if (names is null) continue;
            _namesByPath[path] = names;
            foreach (var name in names)
            {
                if (!_pathsByName.TryGetValue(name, out var paths))
                    _pathsByName[name] = paths = new(StringComparer.OrdinalIgnoreCase);
                paths.Add(path);
            }
        }
        _dirty.Clear();
        _discover = false;
    }

    internal string[] Candidates(string name, string? replacement)
    {
        IEnumerable<string> paths = ForName(name);
        if (replacement is not null)
            paths = paths.Union(ForName(replacement), StringComparer.OrdinalIgnoreCase);
        return paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private IEnumerable<string> ForName(string name)
    {
        // 带标点的配置键可能跨越多个口上词，保守地交回原来的精确查找。
        if (!name.All(IsWordCharacter)) return _namesByPath.Keys;
        return _pathsByName.TryGetValue(name, out var paths) ? paths : [];
    }

    internal static bool IsWordCharacter(char c) => c == '_' || char.IsLetterOrDigit(c);

    internal static HashSet<string> CollectNames(string path, string text, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var kind = EraFileKindExtensions.FromFilePath(path);
        if (kind is EraFileKind.Script or EraFileKind.Config)
        {
            // 与最终匹配使用同一词法器，保留转义字符串和规范化标识符的语义。
            var (tokens, _) = EraLexer.Tokenize(text, path);
            foreach (var token in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (token.Kind == EraTokenKind.Identifier ||
                    kind == EraFileKind.Config && token.Kind == EraTokenKind.StringLiteral)
                    names.Add(token.Text);
            }
            return names;
        }

        for (int i = 0; i < text.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsWordCharacter(text[i])) continue;
            int start = i;
            while (i + 1 < text.Length && IsWordCharacter(text[i + 1])) i++;
            names.Add(text[start..(i + 1)]);
        }
        return names;
    }
}
