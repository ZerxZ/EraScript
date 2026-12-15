using EraScript.Semantics;

namespace EraScript.Config;

/// <summary>由 <c>EraConfigGenerator</c> 自动生成的单个 <c>.erc</c> 动词元数据（同时供去糖器与 LSP 悬停/签名/补全消费）。</summary>
public sealed record EraConfigVerbDescriptor(
    string Name,
    FunctionType Signature,
    string Detail,
    string Documentation,
    string Snippet);

/// <summary>引用的目标类型与部分工作区的缺省行为。</summary>
public sealed record EraConfigReference(string Kind, bool AllowEmptyCatalog = false);

/// <summary>由 <c>EraConfigGenerator</c> 自动生成的配置块字段去糖与类型描述符。</summary>
public sealed record EraConfigFieldDescriptor(
    string Name,
    EraType ValueType,
    bool IsArray,
    bool IsMap,
    bool IsSymbolic,
    bool RecurseSymbolicObject,
    bool AllowRemoveVerb,
    string Description)
{
    /// <summary>未指定时按兼容规则处理 name、title、labels 等字段。</summary>
    public bool? Localized { get; init; }
    public bool Required { get; init; }
    public (long Min, long Max)? Range { get; init; }
    public (long Min, long Max)? ElementRange { get; init; }
    public (int Min, int Max)? Length { get; init; }
    public IReadOnlyList<string> AllowedValues { get; init; } = [];
    public bool IgnoreCase { get; init; }
    public EraConfigReference? ValueReference { get; init; }
    public EraConfigReference? KeyReference { get; init; }
    public EraType? MapValueType { get; init; }

    /// <summary>可移植目录用此标识区分同为 int 的不同数值范围。仅允许内置字面量读取器。</summary>
    public string? LiteralReader { get; init; }

    /// <summary>由源生成器复用水合读取器检查单个字面量，包括集合元素和映射值。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Ast.EraExpr, bool>? AcceptsLiteral { get; init; }
}

/// <summary>复合多参数设置动词去糖规则（如 <c>set_range(min, max)</c> → <c>min</c> + <c>max</c>）。</summary>
public sealed record EraConfigCompositeVerbDescriptor(
    string VerbName,
    IReadOnlyList<string> TargetFields,
    bool SymbolicArgs,
    string Description);

/// <summary>单项键值映射设置动词去糖规则（如 <c>set_relation(k, v)</c> → <c>add_relations: { [k]: v }</c>）。</summary>
public sealed record EraConfigMapVerbDescriptor(
    string VerbName,
    string TargetCollection,
    string KeyParam,
    string ValueParam,
    EraType ValueType,
    bool OptionalBoolDefault,
    bool SymbolicValue,
    string Description);

/// <summary>
/// 单个 <c>[EraConfig]</c> 配置块的完整单点真源描述符（由 Roslyn <c>EraConfigGenerator</c> 零反射生成）。
/// </summary>
public sealed record EraConfigKindDescriptor(
    string Kind,
    IReadOnlyList<string> Aliases,
    string? RegistryName,
    bool IsBuiltIn,
    bool KeyOptional,
    bool AllowExtends,
    string Description,
    string TopLevelSnippet,
    IReadOnlyDictionary<string, EraConfigFieldDescriptor> Fields,
    IReadOnlyDictionary<string, EraConfigCompositeVerbDescriptor> CompositeVerbs,
    IReadOnlyDictionary<string, EraConfigMapVerbDescriptor> MapEntryVerbs,
    IReadOnlyList<EraConfigVerbDescriptor> Verbs)
{
    /// <summary>生成器组装好字段、别名和多参数动词后，统一补充各参数的约束。</summary>
    public EraConfigKindDescriptor WithFieldDocumentation() => this with
    {
        Verbs = Verbs.Select(verb => EraConfigVerbs.Document(this, verb)).ToArray()
    };
}

/// <summary>
/// <c>.erc</c> Xmake DSL 表驱动去糖与元数据注册表：
/// 聚合内置 <c>[EraConfig]</c> 描述符、宿主自定义 <c>[EraConfig]</c> 描述符以及轻量 <c>RegisterConfigKind</c> 名称。
/// </summary>
public sealed class EraConfigDesugarCatalog
{
    private readonly Dictionary<string, EraConfigKindDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _extraKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraConfigFieldDescriptor> _globalFields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraConfigCompositeVerbDescriptor> _globalCompositeVerbs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraConfigMapVerbDescriptor> _globalMapEntryVerbs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraConfigVerbDescriptor> _globalVerbs = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, EraConfigKindDescriptor> Descriptors => _descriptors;
    public IReadOnlySet<string> ExtraKinds => _extraKinds;

    public EraConfigDesugarCatalog(IEnumerable<EraConfigKindDescriptor>? initialDescriptors = null)
    {
        if (initialDescriptors is not null)
        {
            foreach (var d in initialDescriptors)
            {
                RegisterDescriptor(d);
            }
        }
    }

    public void RegisterDescriptor(EraConfigKindDescriptor descriptor)
    {
        _descriptors[descriptor.Kind] = descriptor;

        foreach (var (k, f) in descriptor.Fields)
        {
            if (_globalFields.TryGetValue(k, out var existing))
            {
                _globalFields[k] = existing with
                {
                    IsArray = existing.IsArray || f.IsArray,
                    IsMap = existing.IsMap || f.IsMap,
                    IsSymbolic = existing.IsSymbolic || f.IsSymbolic,
                    RecurseSymbolicObject = existing.RecurseSymbolicObject || f.RecurseSymbolicObject,
                    AllowRemoveVerb = existing.AllowRemoveVerb || f.AllowRemoveVerb,
                };
            }
            else
            {
                _globalFields[k] = f;
            }
        }

        foreach (var (k, cv) in descriptor.CompositeVerbs)
        {
            _globalCompositeVerbs[k] = cv;
        }

        foreach (var (k, mv) in descriptor.MapEntryVerbs)
        {
            _globalMapEntryVerbs[k] = mv;
        }

        foreach (var v in descriptor.Verbs)
        {
            _globalVerbs.TryAdd(v.Name, v);
        }
    }

    public void RegisterBareKind(string kind)
    {
        if (!string.IsNullOrWhiteSpace(kind) && !_descriptors.ContainsKey(kind))
        {
            _extraKinds.Add(kind);
        }
    }

    public bool IsConfigKind(string name) =>
        _descriptors.ContainsKey(name) || _extraKinds.Contains(name);

    public bool TryGetDescriptor(string? kind, out EraConfigKindDescriptor descriptor)
    {
        if (!string.IsNullOrEmpty(kind) && _descriptors.TryGetValue(kind, out var found))
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }

    public string ResolveFieldName(string? kind, string key) =>
        TryGetDescriptor(kind, out var descriptor) && descriptor.Fields.TryGetValue(key, out var field)
            ? field.Name : key;

    public bool IsSymbolicField(string? activeKind, string fieldKey, out bool recurseObject)
    {
        if (!string.IsNullOrEmpty(activeKind) &&
            activeKind != "__defaults__" &&
            _descriptors.TryGetValue(activeKind, out var desc) &&
            desc.Fields.TryGetValue(fieldKey, out var scopedField))
        {
            recurseObject = scopedField.RecurseSymbolicObject;
            return scopedField.IsSymbolic;
        }

        if (_globalFields.TryGetValue(fieldKey, out var globalField))
        {
            recurseObject = globalField.RecurseSymbolicObject;
            return globalField.IsSymbolic;
        }

        recurseObject = false;
        return false;
    }

    public bool IsArrayField(string? activeKind, string fieldKey)
    {
        if (!string.IsNullOrEmpty(activeKind) &&
            activeKind != "__defaults__" &&
            _descriptors.TryGetValue(activeKind, out var desc) &&
            desc.Fields.TryGetValue(fieldKey, out var scopedField))
        {
            return scopedField.IsArray;
        }

        return _globalFields.TryGetValue(fieldKey, out var globalField) && globalField.IsArray;
    }

    public bool TryGetCompositeVerb(string? activeKind, string verbName, out EraConfigCompositeVerbDescriptor verb)
    {
        if (!string.IsNullOrEmpty(activeKind) &&
            activeKind != "__defaults__" &&
            _descriptors.TryGetValue(activeKind, out var desc) &&
            desc.CompositeVerbs.TryGetValue(verbName, out var scopedVerb))
        {
            verb = scopedVerb;
            return true;
        }

        return _globalCompositeVerbs.TryGetValue(verbName, out verb!);
    }

    public bool TryGetMapEntryVerb(string? activeKind, string verbName, out EraConfigMapVerbDescriptor verb)
    {
        if (!string.IsNullOrEmpty(activeKind) &&
            activeKind != "__defaults__" &&
            _descriptors.TryGetValue(activeKind, out var desc) &&
            desc.MapEntryVerbs.TryGetValue(verbName, out var scopedVerb))
        {
            verb = scopedVerb;
            return true;
        }

        return _globalMapEntryVerbs.TryGetValue(verbName, out verb!);
    }

    public bool TryGetVerbDescriptor(string? activeKind, string verbName, out EraConfigVerbDescriptor verb)
    {
        if (!string.IsNullOrEmpty(activeKind) &&
            _descriptors.TryGetValue(activeKind, out var desc))
        {
            for (int i = 0; i < desc.Verbs.Count; i++)
            {
                if (desc.Verbs[i].Name == verbName)
                {
                    verb = desc.Verbs[i];
                    return true;
                }
            }
        }

        return _globalVerbs.TryGetValue(verbName, out verb!);
    }
}
