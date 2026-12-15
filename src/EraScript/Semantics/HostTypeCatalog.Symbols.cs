using EraScript.Ast;

namespace EraScript.Semantics;

public sealed partial class HostTypeCatalog
{
    // 宿主注册跨构建保留。项目视图只包含最近一次索引中的声明和当前宿主注册。
    private readonly CatalogSymbols _host = new();
    private CatalogSymbols? _project;
    private CatalogSymbols Symbols => _project ?? _host;

    private void SetGlobal(string name, EraType type)
    {
        _host.Globals[name] = type;
        if (_project is not null) _project.Globals[name] = type;
    }

    /// <summary>配置能写入的符号集合。复制可变容器，保留已有类型对象及递归类型之间的引用。</summary>
    private sealed class CatalogSymbols
    {
        public Dictionary<string, EraType> Globals { get; }
        public HashSet<string> TalentKeys { get; }
        public Dictionary<string, EraTalentDefinition> Talents { get; }
        public Dictionary<string, EraFlagDefinition> Flags { get; }
        public Dictionary<string, HashSet<string>> KeysByKind { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, EraType>> Registries { get; } = new(StringComparer.Ordinal);

        public CatalogSymbols()
        {
            Globals = new(StringComparer.Ordinal);
            TalentKeys = new(StringComparer.Ordinal);
            Talents = new(StringComparer.Ordinal);
            Flags = new(StringComparer.Ordinal);
        }

        public CatalogSymbols(CatalogSymbols source)
        {
            Globals = new(source.Globals, StringComparer.Ordinal);
            TalentKeys = new(source.TalentKeys, StringComparer.Ordinal);
            Talents = new(source.Talents, StringComparer.Ordinal);
            Flags = new(source.Flags, StringComparer.Ordinal);
            foreach (var (kind, keys) in source.KeysByKind)
                KeysByKind[kind] = new(keys, StringComparer.Ordinal);
            foreach (var (name, members) in source.Registries)
                Registries[name] = new(members, StringComparer.Ordinal);
        }

        public void AddTalents(IEnumerable<string> names)
        {
            foreach (string name in names)
            {
                TalentKeys.Add(name);
                Talents.TryAdd(name, new EraTalentDefinition(name, EraTalentKind.Bool));
            }
        }

        public void RegisterTalent(EraTalentDefinition definition)
        {
            TalentKeys.Add(definition.Key);
            Talents[definition.Key] = definition;
        }
    }

    /// <summary>一次重载从宿主声明出发，完整收集默认值和继承字段后再替换旧视图。</summary>
    internal sealed class ProjectSchemas(HostTypeCatalog catalog, Action<ConfigDecl, string?> onRegistered)
    {
        private CatalogSymbols? _symbols;

        public void Register(ConfigDecl entity, IReadOnlyList<ConfigEntry> defaults,
            IReadOnlyDictionary<string, EraType>? constants)
        {
            _symbols ??= new(catalog._host);
            string? registry = catalog.RegisterSchema(_symbols, entity, defaults, constants);
            onRegistered(entity, registry);
        }

        public void Publish()
        {
            if (_symbols is null && catalog._project is null) return;
            catalog._project = _symbols;
            Interlocked.Increment(ref catalog._projectRevision);
        }
    }
}
