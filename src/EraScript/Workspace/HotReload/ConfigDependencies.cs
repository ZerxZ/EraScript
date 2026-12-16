using EraScript.Ast;
using EraScript.Semantics;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.HotReload;

/// <summary>关联隐式可见的配置符号。读取整个注册表或将它传给函数时，所有提供该表的文件都影响其类型。</summary>
internal sealed class ConfigDependencies
{
    private readonly Dictionary<string, HashSet<string>> _globals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _talents = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ConfigDecl entity, string? registry)
    {
        string path = entity.Span.FilePath;
        if (registry is not null) AddGlobal(registry, path);
        switch (entity.Kind.ToLowerInvariant())
        {
            case "chara" when entity.Key is not null: AddGlobal(entity.Key, path); break;
            case "talent": _talents.Add(path); break;
            case "flag": _flags.Add(path); break;
        }
    }

    private void AddGlobal(string name, string path)
    {
        if (!_globals.TryGetValue(name, out var sources))
            _globals[name] = sources = new(StringComparer.OrdinalIgnoreCase);
        sources.Add(path);
    }

    public void Link(string consumer, CatalogReads reads, InvalidationGraph changes)
    {
        changes.ClearObservedInputs(consumer);
        foreach (string name in reads.Globals)
            if (_globals.TryGetValue(name, out var sources)) LinkSources(sources);
        if (reads.UsesFlags) LinkSources(_flags);
        if (reads.UsesTalents) LinkSources(_talents);

        void LinkSources(IEnumerable<string> paths)
        {
            foreach (string path in paths)
                if (!path.Equals(consumer, StringComparison.OrdinalIgnoreCase))
                    changes.AddObservedInput(consumer, path);
        }
    }
}
