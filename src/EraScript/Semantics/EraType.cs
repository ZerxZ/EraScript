using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.LuaInterop;

namespace EraScript.Semantics;

public abstract record EraType
{
    public static readonly EraType Int = new PrimitiveType("int");
    public static readonly EraType Float = new PrimitiveType("float");
    public static readonly EraType Bool = new PrimitiveType("bool");
    public static readonly EraType String = new PrimitiveType("string");
    public static readonly EraType Void = new PrimitiveType("void");
    public static readonly EraType Null = new PrimitiveType("null");
    public static readonly EraType Any = new PrimitiveType("any");

    public bool IsNumeric => this == Int || this == Float;
    public bool IsNullable => this is NullableType || this == Null || this == Any;

    public EraType UnwrapNullable() => this is NullableType n ? n.Inner : this;
    public EraType MakeNullable() => IsNullable ? this : new NullableType(this);

    public virtual EraType Substitute(IReadOnlyDictionary<string, EraType> map) => this;

    public bool IsAssignableTo(EraType target)
    {
        if (this == Any || target == Any || Equals(target)) return true;
        if (this == Int && target == Float) return true;
        if (this == Null && target is NullableType) return true;
        if (target is NullableType nt) return IsAssignableTo(nt.Inner);
        if (this is TypeParamType tp)
        {
            if (target is TypeParamType tp2 && tp.Name == tp2.Name) return true;
            if (tp.Constraint is not null && tp.Constraint.IsAssignableTo(target)) return true;
            return false;
        }

        if (this is ArrayType a && target is ArrayType b) return a.Element.IsAssignableTo(b.Element);
        if (this is MapType m1 && target is MapType m2)
            return m1.KeyType.IsAssignableTo(m2.KeyType) && m1.ValueType.IsAssignableTo(m2.ValueType);
        if (this is ResultType res1 && target is ResultType res2)
            return res1.OkType.IsAssignableTo(res2.OkType) && res1.ErrType.IsAssignableTo(res2.ErrType);

        // 对象字面量赋值到 Map<K, V>（如 let scores: Map<string, int> = {} 或 { kaiba: 3000 }）
        if (this is ObjectShapeType shape && target is MapType mt)
        {
            if (shape.Fields.Count == 0) return true;
            return EraType.String.IsAssignableTo(mt.KeyType) && shape.Fields.Values.All(v => v.IsAssignableTo(mt.ValueType));
        }

        if (this is ObjectShapeType s1 && target is ObjectShapeType s2)
        {
            return s2.Fields.All(kv => s1.Fields.TryGetValue(kv.Key, out var actual) && actual.IsAssignableTo(kv.Value));
        }

        if (this is RecordType r1 && target is RecordType r2 && r1.Name == r2.Name)
        {
            if (r1.TypeArguments is null || r2.TypeArguments is null) return true;
            if (r1.TypeArguments.Count != r2.TypeArguments.Count) return false;
            for (int i = 0; i < r1.TypeArguments.Count; i++)
            {
                if (!r1.TypeArguments[i].IsAssignableTo(r2.TypeArguments[i])) return false;
            }

            return true;
        }

        if (this is ClassType c1 && target is ClassType c2 && c1.Name == c2.Name)
        {
            if (c1.TypeArguments is null || c2.TypeArguments is null) return true;
            if (c1.TypeArguments.Count != c2.TypeArguments.Count) return false;
            for (int i = 0; i < c1.TypeArguments.Count; i++)
            {
                if (!c1.TypeArguments[i].IsAssignableTo(c2.TypeArguments[i])) return false;
            }

            return true;
        }

        if (this is ClassType cls && target is InterfaceType iface)
        {
            if (cls.ImplementedInterfaces.Contains(iface.Name)) return true;
            // 结构化契约回退：只要公开方法名全覆盖也视为满足接口
            return iface.Methods.Keys.All(m => cls.Members.TryGetValue(m, out var mem) && mem.IsMethod && !mem.IsPrivate);
        }

        if (this is FunctionType f1 && target is FunctionType f2)
        {
            return f1.ReturnType.IsAssignableTo(f2.ReturnType);
        }

        return false;
    }
}

public sealed record PrimitiveType(string Name) : EraType
{
    public override string ToString() => Name;
}

public sealed record TypeParamType(string Name, EraType? Constraint = null) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        map.TryGetValue(Name, out var replacement) ? replacement : this;

    public override string ToString() => Constraint is not null ? $"{Name}: {Constraint}" : Name;
}

public sealed record NullableType(EraType Inner) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        Inner.Substitute(map).MakeNullable();

    public override string ToString() => $"{Inner}?";
}

public sealed record ArrayType(EraType Element) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        new ArrayType(Element.Substitute(map));

    public override string ToString() => $"{Element}[]";
}

public sealed record MapType(EraType KeyType, EraType ValueType) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        new MapType(KeyType.Substitute(map), ValueType.Substitute(map));

    public override string ToString() => $"Map<{KeyType}, {ValueType}>";
}

/// <summary>
/// 一等结果类型 <c>Result&lt;T, E&gt;</c>（省略 <c>E</c> 时默认 <c>Result&lt;T, string&gt;</c>），
/// 用于显式可恢复错误传播，替代魔数与全局 <c>RESULT</c> 寄存器。
/// </summary>
public sealed record ResultType(EraType OkType, EraType ErrType) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        new ResultType(OkType.Substitute(map), ErrType.Substitute(map));

    public override string ToString() => $"Result<{OkType}, {ErrType}>";
}

/// <summary>
/// 对象字面量自动推导出的结构形状类型（支持动态扩展属性 + 静态提示补全）。
/// </summary>
public sealed record ObjectShapeType(IReadOnlyDictionary<string, EraType> Fields) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map) =>
        new ObjectShapeType(Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Substitute(map), StringComparer.Ordinal));

    public ObjectShapeType WithField(string name, EraType type)
    {
        var copy = new Dictionary<string, EraType>(Fields, StringComparer.Ordinal) { [name] = type };
        return new ObjectShapeType(copy);
    }

    public override string ToString() =>
        Fields.Count == 0
            ? "{}"
            : $"{{ {string.Join(", ", Fields.Select(kv => $"{kv.Key}: {kv.Value}"))} }}";
}

public sealed record FunctionType(
    IReadOnlyList<(string Name, EraType Type, bool Optional)> Parameters,
    EraType ReturnType,
    IReadOnlyList<TypeParamType>? TypeParameters = null,
    IReadOnlyList<EraType>? TypeArguments = null,
    EraType? VariadicElementType = null) : EraType
{
    public bool IsVariadic => VariadicElementType is not null;

    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map)
    {
        // 如果函数本身声明了同名泛型参数，避免外层替换遮蔽内层泛型参数
        IReadOnlyDictionary<string, EraType> effective = map;
        if (TypeParameters is { Count: > 0 })
        {
            var filtered = new Dictionary<string, EraType>(map, StringComparer.Ordinal);
            foreach (var tp in TypeParameters) filtered.Remove(tp.Name);
            if (filtered.Count == 0) return this;
            effective = filtered;
        }

        var ps = Parameters.Select(p => (p.Name, p.Type.Substitute(effective), p.Optional)).ToArray();
        var ret = ReturnType.Substitute(effective);
        return new FunctionType(
            ps,
            ret,
            TypeParameters,
            TypeArguments?.Select(a => a.Substitute(effective)).ToArray(),
            VariadicElementType?.Substitute(effective));
    }

    public FunctionType Instantiate(IReadOnlyList<EraType> typeArgs)
    {
        if (TypeParameters is not { Count: > 0 }) return this;
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        for (int i = 0; i < TypeParameters.Count; i++)
        {
            map[TypeParameters[i].Name] = i < typeArgs.Count ? typeArgs[i] : EraType.Any;
        }

        var ps = Parameters.Select(p => (p.Name, p.Type.Substitute(map), p.Optional)).ToArray();
        var ret = ReturnType.Substitute(map);
        return new FunctionType(ps, ret, TypeParameters: null, TypeArguments: typeArgs, VariadicElementType: VariadicElementType?.Substitute(map));
    }

    public override string ToString()
    {
        string tpPart = TypeArguments is { Count: > 0 }
            ? $"<{string.Join(", ", TypeArguments)}>"
            : (TypeParameters is { Count: > 0 } ? $"<{string.Join(", ", TypeParameters)}>" : "");
        var parts = Parameters.Select((p, idx) =>
            IsVariadic && idx == Parameters.Count - 1 ? $"...{p.Name}: {p.Type}" : $"{p.Name}: {p.Type}");
        return $"{tpPart}({string.Join(", ", parts)}) => {ReturnType}";
    }
}

public sealed record RecordType(
    string Name,
    IReadOnlyDictionary<string, EraType> Fields,
    IReadOnlyList<TypeParamType>? TypeParameters = null,
    IReadOnlyList<EraType>? TypeArguments = null) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map)
    {
        var fields = Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Substitute(map), StringComparer.Ordinal);
        var args = TypeArguments is not null
            ? TypeArguments.Select(a => a.Substitute(map)).ToArray()
            : (TypeParameters is { Count: > 0 } && TypeParameters.Any(tp => map.ContainsKey(tp.Name))
                ? TypeParameters.Select(tp => map.TryGetValue(tp.Name, out var r) ? r : (EraType)tp).ToArray()
                : null);
        return new RecordType(Name, fields, args is not null ? null : TypeParameters, args);
    }

    public RecordType Instantiate(IReadOnlyList<EraType> typeArgs)
    {
        if (TypeParameters is not { Count: > 0 }) return this;
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        for (int i = 0; i < TypeParameters.Count; i++)
        {
            map[TypeParameters[i].Name] = i < typeArgs.Count ? typeArgs[i] : EraType.Any;
        }

        var fields = Fields.ToDictionary(kv => kv.Key, kv => kv.Value.Substitute(map), StringComparer.Ordinal);
        return new RecordType(Name, fields, TypeParameters: null, TypeArguments: typeArgs);
    }

    public override string ToString() =>
        TypeArguments is { Count: > 0 }
            ? $"{Name}<{string.Join(", ", TypeArguments)}>"
            : (TypeParameters is { Count: > 0 } ? $"{Name}<{string.Join(", ", TypeParameters)}>" : Name);
}

public sealed record ClassMemberInfo(
    string Name,
    EraType Type,
    bool IsMethod,
    bool IsPropertyGetter,
    bool IsReadOnly,
    bool IsPrivate,
    bool IsStatic);

public sealed record ClassType(
    string Name,
    IReadOnlyList<string> ImplementedInterfaces,
    IReadOnlyDictionary<string, ClassMemberInfo> Members,
    IReadOnlyList<TypeParamType>? TypeParameters = null,
    IReadOnlyList<EraType>? TypeArguments = null) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map)
    {
        var members = Members.ToDictionary(
            kv => kv.Key,
            kv => kv.Value with { Type = kv.Value.Type.Substitute(map) },
            StringComparer.Ordinal);
        var args = TypeArguments is not null
            ? TypeArguments.Select(a => a.Substitute(map)).ToArray()
            : (TypeParameters is { Count: > 0 } && TypeParameters.Any(tp => map.ContainsKey(tp.Name))
                ? TypeParameters.Select(tp => map.TryGetValue(tp.Name, out var r) ? r : (EraType)tp).ToArray()
                : null);
        return new ClassType(Name, ImplementedInterfaces, members, args is not null ? null : TypeParameters, args);
    }

    public ClassType Instantiate(IReadOnlyList<EraType> typeArgs)
    {
        if (TypeParameters is not { Count: > 0 }) return this;
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        for (int i = 0; i < TypeParameters.Count; i++)
        {
            map[TypeParameters[i].Name] = i < typeArgs.Count ? typeArgs[i] : EraType.Any;
        }

        var members = Members.ToDictionary(
            kv => kv.Key,
            kv => kv.Value with { Type = kv.Value.Type.Substitute(map) },
            StringComparer.Ordinal);
        return new ClassType(Name, ImplementedInterfaces, members, TypeParameters: null, TypeArguments: typeArgs);
    }

    public override string ToString() =>
        TypeArguments is { Count: > 0 }
            ? $"{Name}<{string.Join(", ", TypeArguments)}>"
            : (TypeParameters is { Count: > 0 } ? $"{Name}<{string.Join(", ", TypeParameters)}>" : Name);
}

public sealed record InterfaceType(
    string Name,
    IReadOnlyDictionary<string, FunctionType> Methods,
    IReadOnlyList<TypeParamType>? TypeParameters = null,
    IReadOnlyList<EraType>? TypeArguments = null) : EraType
{
    public override EraType Substitute(IReadOnlyDictionary<string, EraType> map)
    {
        var methods = Methods.ToDictionary(
            kv => kv.Key,
            kv => (FunctionType)kv.Value.Substitute(map),
            StringComparer.Ordinal);
        var args = TypeArguments is not null
            ? TypeArguments.Select(a => a.Substitute(map)).ToArray()
            : (TypeParameters is { Count: > 0 } && TypeParameters.Any(tp => map.ContainsKey(tp.Name))
                ? TypeParameters.Select(tp => map.TryGetValue(tp.Name, out var r) ? r : (EraType)tp).ToArray()
                : null);
        return new InterfaceType(Name, methods, args is not null ? null : TypeParameters, args);
    }

    public InterfaceType Instantiate(IReadOnlyList<EraType> typeArgs)
    {
        if (TypeParameters is not { Count: > 0 }) return this;
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        for (int i = 0; i < TypeParameters.Count; i++)
        {
            map[TypeParameters[i].Name] = i < typeArgs.Count ? typeArgs[i] : EraType.Any;
        }

        var methods = Methods.ToDictionary(
            kv => kv.Key,
            kv => (FunctionType)kv.Value.Substitute(map),
            StringComparer.Ordinal);
        return new InterfaceType(Name, methods, TypeParameters: null, TypeArguments: typeArgs);
    }

    public override string ToString() =>
        TypeArguments is { Count: > 0 }
            ? $"{Name}<{string.Join(", ", TypeArguments)}>"
            : (TypeParameters is { Count: > 0 } ? $"{Name}<{string.Join(", ", TypeParameters)}>" : Name);
}

public enum TypeHintKind
{
    Variable,
    Parameter,
    FunctionReturn,
    MethodReturn,
    Property,
    Field,
    GenericCall,
}

/// <summary>
/// 静态类型提示元数据（供 IDE Inlay Hints、悬停提示与诊断展示使用）。
/// </summary>
public sealed record InferredTypeHint(
    string Name,
    EraType InferredType,
    TypeHintKind Kind,
    SourceSpan Span)
{
    public override string ToString() => $"{Name}: {InferredType}";
}

public sealed record EnumType(
    string Name,
    IReadOnlyDictionary<string, object> Members) : EraType
{
    public override string ToString() => Name;
}

public sealed record HostObjectType(
    string Name,
    IReadOnlyDictionary<string, EraType> Members,
    bool IsCharacter = false,
    IReadOnlySet<string>? AllowedExpressions = null,
    bool AllowDynamicMembers = false) : EraType
{
    public override string ToString() => Name;
}

/// <summary>
/// 素質（<c>talent</c>）的值形态（改用 <c>talent</c> 彻底避免与编程语言的 <c>trait</c> 概念冲突）：
/// <list type="bullet">
///   <item><description><see cref="Bool"/>：布尔标签型（默认，兼容 <c>talents: ["barista_ace"]</c> 与 <c>talents: { barista_ace: true }</c>）。</description></item>
///   <item><description><see cref="Graded"/>：分级 / 双向极性整数型（带 <c>min..max</c> 与挡位标签，如 <c>bravery: -1..1</c>）。</description></item>
///   <item><description><see cref="Enum"/>：离散枚举字符串型（带 <c>values</c> 白名单与显示标签，如 <c>element: "light" | "dark"</c>）。</description></item>
/// </list>
/// </summary>
public enum EraTalentKind
{
    Bool,
    Graded,
    Enum,
}

/// <summary>
/// 结构化素質定义（由 <c>.erc</c> 的 <c>talent</c> 块或宿主 <see cref="HostTypeCatalog.RegisterTalent"/> 注册）。
/// </summary>
public sealed record EraTalentDefinition(
    string Key,
    EraTalentKind Kind = EraTalentKind.Bool,
    int? Min = null,
    int? Max = null,
    object? DefaultValue = null,
    IReadOnlyList<string>? AllowedValues = null,
    string? DisplayName = null,
    string? Category = null,
    IReadOnlyDictionary<string, string>? Labels = null,
    bool Hidden = false)
{
    public EraType ValueType => Kind switch
    {
        EraTalentKind.Graded => EraType.Int,
        EraTalentKind.Enum => EraType.String,
        _ => EraType.Bool,
    };
}

/// <summary>
/// 宿主 API 与内容键白名单目录（由 C# 后端/源生成器注入，零反射）。
/// </summary>
public sealed class HostTypeCatalog
{
    private readonly Dictionary<string, EraType> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _namedTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _talentKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraTalentDefinition> _talentDefinitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _defaultExpressions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _customConfigKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _customConfigKindAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _kojoHookAttributes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hookDefaultContextTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hookAttributeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _localizationFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _configKeysByKind = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, EraType>> _configRegistryMembers = new(StringComparer.Ordinal);
    private long _version;

    public IReadOnlyDictionary<string, EraType> Globals => _globals;
    public IReadOnlyDictionary<string, EraType> NamedTypes => _namedTypes;
    public IReadOnlySet<string> TalentKeys => _talentKeys;
    public IReadOnlyDictionary<string, EraTalentDefinition> TalentDefinitions => _talentDefinitions;
    public IReadOnlySet<string> DefaultExpressions => _defaultExpressions;
    /// <summary>下游宿主外部注册的自定义 <c>.erc</c> 配置块关键字集合（例如 <c>card_pack</c>、<c>duel_ruleset</c>）。</summary>
    public IReadOnlySet<string> CustomConfigKinds => _customConfigKinds;
    /// <summary>下游宿主外部注册的自定义配置块中/日文别名到英文主规范键的映射（例如 <c>卡包</c> → <c>card_pack</c>）。</summary>
    public IReadOnlyDictionary<string, string> CustomConfigKindAliases => _customConfigKindAliases;
    /// <summary>被识别为口上/演出钩子的特性名集合（用于严格分层校验 <c>ERA219</c>）。</summary>
    public IReadOnlySet<string> KojoHookAttributes => _kojoHookAttributes;
    /// <summary>钩子特性名到默认上下文类型名的映射（未标注参数类型时自动推导，且 <c>.erk</c> 可省略显式 <c>(ctx)</c>）。</summary>
    public IReadOnlyDictionary<string, string> HookDefaultContextTypes => _hookDefaultContextTypes;
    /// <summary>下游宿主外部注册的自定义钩子特性别名到英文主特性名的映射（例如 <c>决斗</c> → <c>Duel</c>）。</summary>
    public IReadOnlyDictionary<string, string> HookAttributeAliases => _hookAttributeAliases;
    /// <summary>由本地化提取器自动提取首字符串实参的全局演出/文本函数名集合（默认 <c>nar</c>、<c>toast</c>）。</summary>
    public IReadOnlySet<string> LocalizationFunctions => _localizationFunctions;
    /// <summary>目录变更版本号（每次注册类型、全局符号、素質、表情或外部扩展时递增，用于编译器缓存失效）。</summary>
    public long Version => Volatile.Read(ref _version);

    public HostTypeCatalog RegisterType(string name, EraType type)
    {
        _namedTypes[name] = type;
        Interlocked.Increment(ref _version);
        return this;
    }

    public HostTypeCatalog RegisterGlobal(string name, EraType type)
    {
        _globals[name] = type;
        Interlocked.Increment(ref _version);
        return this;
    }

    public HostTypeCatalog AddTalents(params string[] talents)
    {
        foreach (string t in talents)
        {
            _talentKeys.Add(t);
            _talentDefinitions.TryAdd(t, new EraTalentDefinition(t, EraTalentKind.Bool));
        }

        if (talents.Length > 0) Interlocked.Increment(ref _version);
        return this;
    }

    public IReadOnlySet<string> GetConfigKeys(string kind) =>
        _configKeysByKind.TryGetValue(kind, out var set) ? set : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 从 <c>.erc</c> 配置块 AST 自动推导并注册强类型 Schema 符号（<c>Flags</c> / <c>Items</c> / <c>Locations</c> /
    /// <c>Charas</c> / <c>Talents</c> / <c>Game</c>），使 <c>.ers</c> 可直接强类型访问配置字段并在编译期拦截拼写错误。
    /// </summary>
    public HostTypeCatalog RegisterConfigSchema(Ast.ConfigDecl cfg)
    {
        var entryShape = InferConfigBlockShape(cfg);
        string kindLower = cfg.Kind.ToLowerInvariant();

        if (kindLower == "game" && string.IsNullOrWhiteSpace(cfg.Key))
        {
            if (!_configRegistryMembers.TryGetValue("Game", out var gameMembers))
            {
                gameMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                _configRegistryMembers["Game"] = gameMembers;
            }

            foreach (var (k, v) in entryShape.Fields)
            {
                gameMembers[k] = v;
            }

            _globals["Game"] = new HostObjectType("Game", new Dictionary<string, EraType>(gameMembers, StringComparer.Ordinal));
            Interlocked.Increment(ref _version);
            return this;
        }

        if (string.IsNullOrWhiteSpace(cfg.Key)) return this;

        if (!_configKeysByKind.TryGetValue(kindLower, out var keySet))
        {
            keySet = new HashSet<string>(StringComparer.Ordinal);
            _configKeysByKind[kindLower] = keySet;
        }

        keySet.Add(cfg.Key);

        if (kindLower == "talent")
        {
            RegisterTalent(ParseTalentDefinitionFromConfig(cfg));
        }
        else if (kindLower == "chara" && _namedTypes.TryGetValue("Chara", out var charaType))
        {
            _globals[cfg.Key] = charaType;
        }

        string? registryName = MapConfigKindToRegistryName(kindLower);
        if (registryName is not null)
        {
            if (!_configRegistryMembers.TryGetValue(registryName, out var regMembers))
            {
                regMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                _configRegistryMembers[registryName] = regMembers;
            }

            regMembers[cfg.Key] = entryShape;
            _globals[registryName] = new HostObjectType(registryName, new Dictionary<string, EraType>(regMembers, StringComparer.Ordinal));
            Interlocked.Increment(ref _version);
        }

        return this;
    }

    public static string? MapConfigKindToRegistryName(string kind) => kind.ToLowerInvariant() switch
    {
        "flag" => "Flags",
        "item" => "Items",
        "location" => "Locations",
        "chara" => "Charas",
        "talent" => "Talents",
        _ => null,
    };

    private static ObjectShapeType InferConfigBlockShape(Ast.ConfigDecl cfg)
    {
        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var entry in cfg.Entries)
        {
            string fieldKey = entry.Key;
            if ((fieldKey.StartsWith("add_", StringComparison.Ordinal) || fieldKey.StartsWith("remove_", StringComparison.Ordinal)) &&
                fieldKey.IndexOf('_') is int uIdx && uIdx + 1 < fieldKey.Length)
            {
                fieldKey = fieldKey[(uIdx + 1)..];
            }

            fields[fieldKey] = InferStaticConfigExprType(entry.Value);
        }

        foreach (var method in cfg.Methods)
        {
            var ps = method.Parameters.Select(p => (p.Name, EraType.Any, p.DefaultValue is not null || p.IsParams)).ToArray();
            fields[method.Name] = new FunctionType(ps, EraType.Any);
        }

        return new ObjectShapeType(fields);
    }

    private static EraType InferStaticConfigExprType(Ast.EraExpr expr) => expr switch
    {
        Ast.IntLiteralExpr => EraType.Int,
        Ast.FloatLiteralExpr => EraType.Float,
        Ast.BoolLiteralExpr => EraType.Bool,
        Ast.StringLiteralExpr or Ast.TemplateStringExpr => EraType.String,
        Ast.NullLiteralExpr => EraType.Null,
        Ast.UnaryExpr { Operator: "-" or "+", Operand: Ast.IntLiteralExpr } => EraType.Int,
        Ast.UnaryExpr { Operator: "-" or "+", Operand: Ast.FloatLiteralExpr } => EraType.Float,
        Ast.UnaryExpr { Operator: "!" } => EraType.Bool,
        Ast.ArrayLiteralExpr arr when arr.Elements.Count > 0 =>
            new ArrayType(InferStaticConfigExprType(arr.Elements[0].Expression)),
        Ast.ArrayLiteralExpr => new ArrayType(EraType.Any),
        Ast.ObjectLiteralExpr obj => new ObjectShapeType(
            obj.Entries
                .Where(e => !e.IsSpread && e.Key is not null)
                .ToDictionary(e => e.Key!, e => InferStaticConfigExprType(e.Value), StringComparer.Ordinal)),
        _ => EraType.Any,
    };

    public HostTypeCatalog RegisterTalent(EraTalentDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Key)) return this;
        _talentKeys.Add(definition.Key);
        _talentDefinitions[definition.Key] = definition;
        Interlocked.Increment(ref _version);
        return this;
    }

    public bool TryGetTalentDefinition(string key, out EraTalentDefinition definition) =>
        _talentDefinitions.TryGetValue(key, out definition!);

    /// <summary>
    /// 从 <c>.erc</c> 的 <c>talent</c> 配置块 AST 解析结构化 <see cref="EraTalentDefinition"/>（单点真源）。
    /// </summary>
    public static EraTalentDefinition ParseTalentDefinitionFromConfig(Ast.ConfigDecl cfg)
    {
        string key = cfg.Key ?? "";
        EraTalentKind kind = EraTalentKind.Bool;
        int? min = null;
        int? max = null;
        object? defaultVal = null;
        List<string>? values = null;
        string? displayName = null;
        string? category = null;
        Dictionary<string, string>? labels = null;
        bool hidden = false;

        static bool TryReadStringOrIdent(Ast.EraExpr expr, out string text)
        {
            if (expr is Ast.StringLiteralExpr s) { text = s.Value; return true; }
            if (expr is Ast.IdentExpr id) { text = id.Name; return true; }
            text = "";
            return false;
        }

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "kind" when TryReadStringOrIdent(e.Value, out string kindStr):
                    kind = kindStr.ToLowerInvariant() switch
                    {
                        "graded" or "int" => EraTalentKind.Graded,
                        "enum" => EraTalentKind.Enum,
                        _ => EraTalentKind.Bool,
                    };
                    break;
                case "range" when e.Value is Ast.ArrayLiteralExpr rangeArr && rangeArr.Elements.Count >= 2:
                    if (TryReadConstInt(rangeArr.Elements[0].Expression, out int rMin)) min = rMin;
                    if (TryReadConstInt(rangeArr.Elements[1].Expression, out int rMax)) max = rMax;
                    break;
                case "min" when TryReadConstInt(e.Value, out int minVal):
                    min = minVal;
                    break;
                case "max" when TryReadConstInt(e.Value, out int maxVal):
                    max = maxVal;
                    break;
                case "default":
                    if (e.Value is Ast.BoolLiteralExpr bv) defaultVal = bv.Value;
                    else if (TryReadConstInt(e.Value, out int iv)) defaultVal = iv;
                    else if (TryReadStringOrIdent(e.Value, out string sv)) defaultVal = sv;
                    break;
                case "values" when e.Value is Ast.ArrayLiteralExpr arr:
                    values = arr.Elements
                        .Select(el => TryReadStringOrIdent(el.Expression, out string sv) ? sv : null)
                        .Where(v => !string.IsNullOrEmpty(v))
                        .Cast<string>()
                        .ToList();
                    break;
                case "name" when TryReadStringOrIdent(e.Value, out string ns):
                    displayName = ns;
                    break;
                case "category" when TryReadStringOrIdent(e.Value, out string cs):
                    category = cs;
                    break;
                case "hidden" when e.Value is Ast.BoolLiteralExpr hb:
                    hidden = hb.Value;
                    break;
                case "labels" when e.Value is Ast.ObjectLiteralExpr obj:
                    labels = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var le in obj.Entries)
                    {
                        if (!le.IsSpread && le.Key is not null && le.Value is Ast.StringLiteralExpr lsv)
                        {
                            labels[le.Key] = lsv.Value;
                        }
                    }

                    break;
            }
        }

        // 若未显式写 kind 但声明了 values，自动视为 enum；若声明了 min/max，自动视为 graded
        if (kind == EraTalentKind.Bool)
        {
            if (values is { Count: > 0 }) kind = EraTalentKind.Enum;
            else if (min.HasValue || max.HasValue) kind = EraTalentKind.Graded;
        }

        return new EraTalentDefinition(key, kind, min, max, defaultVal, values, displayName, category, labels, hidden);
    }

    internal static bool TryReadConstInt(Ast.EraExpr expr, out int value)
    {
        if (expr is Ast.IntLiteralExpr il)
        {
            value = (int)il.Value;
            return true;
        }

        if (expr is Ast.UnaryExpr { Operator: "-", Operand: Ast.IntLiteralExpr neg })
        {
            value = (int)-neg.Value;
            return true;
        }

        if (expr is Ast.UnaryExpr { Operator: "+", Operand: Ast.IntLiteralExpr pos })
        {
            value = (int)pos.Value;
            return true;
        }

        value = 0;
        return false;
    }

    public HostTypeCatalog AddDefaultExpressions(params string[] expressions)
    {
        foreach (string e in expressions) _defaultExpressions.Add(e);
        if (expressions.Length > 0) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 向词法/语法分析器注册下游宿主特有的 <c>.erc</c> 配置块关键字（如 <c>card_pack</c>、<c>duel_ruleset</c>）。
    /// 注册后仅在配置块声明位生效，在 <c>.ers</c> 中仍可作为普通变量/参数标识符使用，并在 <c>.erk</c> 中自动触发 <c>ERA218</c>。
    /// </summary>
    public HostTypeCatalog RegisterConfigKind(params string[] kinds)
    {
        bool changed = false;
        foreach (string kind in kinds)
        {
            if (!string.IsNullOrWhiteSpace(kind) && _customConfigKinds.Add(kind))
            {
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 向词法/语法分析器注册下游宿主特有的 <c>.erc</c> 配置块关键字及其可选中/日文别名（编译后统一归一化为英文主规范键 <paramref name="canonicalKind"/>）。
    /// </summary>
    public HostTypeCatalog RegisterConfigKindAliases(string canonicalKind, params string[] aliases)
    {
        if (string.IsNullOrWhiteSpace(canonicalKind)) return this;
        bool changed = _customConfigKinds.Add(canonicalKind);
        foreach (string alias in aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _customConfigKindAliases[alias] = canonicalKind;
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册下游宿主自定义的演出/口上钩子特性名，可选绑定默认上下文参数类型名（需在 <see cref="NamedTypes"/> 中注册）
    /// 与中/日文特性别名（在 <c>.erk</c> 中自动归一化为英文主特性名）。
    /// </summary>
    public HostTypeCatalog RegisterHookAttribute(
        string attributeName,
        string? defaultContextTypeName = null,
        bool isKojoHook = true,
        IReadOnlyList<string>? aliases = null)
    {
        if (string.IsNullOrWhiteSpace(attributeName)) return this;
        if (isKojoHook)
        {
            _kojoHookAttributes.Add(attributeName);
        }

        if (!string.IsNullOrWhiteSpace(defaultContextTypeName))
        {
            _hookDefaultContextTypes[attributeName] = defaultContextTypeName;
        }

        if (aliases is not null)
        {
            foreach (string alias in aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    _hookAttributeAliases[alias] = attributeName;
                }
            }
        }

        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册下游宿主自定义的可本地化全局演出/文本函数名（例如 <c>cutin</c>、<c>banner</c>），
    /// 编译器将对其字符串参数执行 <c>{placeholder}</c> 校验并自动提取至本地化词条。
    /// </summary>
    public HostTypeCatalog RegisterLocalizationFunction(params string[] functionNames)
    {
        bool changed = false;
        foreach (string name in functionNames)
        {
            if (!string.IsNullOrWhiteSpace(name) && _localizationFunctions.Add(name))
            {
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    public bool IsKojoHookAttribute(string attributeName) => _kojoHookAttributes.Contains(attributeName);

    public bool TryGetHookDefaultContextType(string attributeName, out EraType contextType)
    {
        if (_hookDefaultContextTypes.TryGetValue(attributeName, out var typeName) &&
            _namedTypes.TryGetValue(typeName, out var resolved))
        {
            contextType = resolved;
            return true;
        }

        contextType = EraType.Any;
        return false;
    }

    /// <summary>加载 Lua 内置标准库（string/table/math/utf8/coroutine/basic 等）静态类型签名。</summary>
    public HostTypeCatalog UseLuaStdLib(
        LuaTarget target = LuaTarget.Lua54,
        IReadOnlyDictionary<string, string>? builtinOverrides = null)
    {
        LuaStdLibCatalog.Install(this, target, builtinOverrides);
        return this;
    }

    /// <summary>直接从 Lua 源码自动推导类型（支持 EmmyLua / LuaLS 注解与纯无注解 Lua 模块）。</summary>
    public HostTypeCatalog LoadLuaSource(string luaSource, string filePath = "<memory>.lua")
    {
        LuaAnnotationLoader.LoadFromSource(this, luaSource, filePath);
        return this;
    }

    /// <summary>直接从磁盘 <c>.lua</c> 文件自动推导类型并注入目录。</summary>
    public HostTypeCatalog LoadLuaFile(string filePath)
    {
        LuaAnnotationLoader.LoadFromFile(this, filePath);
        return this;
    }

    /// <summary>扫描目录下全部 <c>.lua</c> 文件（含 <c>---@meta</c> 声明库与普通模块）并自动推导类型。</summary>
    public HostTypeCatalog LoadLuaDirectory(string directoryPath, bool recursive = true)
    {
        LuaAnnotationLoader.LoadFromDirectory(this, directoryPath, recursive: recursive);
        return this;
    }

    /// <summary>读取 <c>.luarc.json</c>，自动加载 <c>runtime.builtin</c>、<c>workspace.library</c> 与 <c>diagnostics.globals</c>。</summary>
    public HostTypeCatalog LoadFromLuaRc(string luaRcPath, bool loadStdLib = true)
    {
        LuaRcConfig.LoadFromFile(luaRcPath).ApplyTo(this, loadStdLib);
        return this;
    }

    /// <summary>将当前宿主类型目录导出为 EmmyLua &amp; LuaLS 兼容的 <c>---@meta</c> Lua 声明文件内容。</summary>
    public string ExportMetaLua(string? metaName = null) =>
        LuaAnnotationEmitter.EmitMetaLua(this, metaName);

    private static ClassType CreateStringBuilderType()
    {
        var members = new Dictionary<string, ClassMemberInfo>(StringComparer.Ordinal);
        var sbType = new ClassType("StringBuilder", [], members);

        static ClassMemberInfo Field(string name, EraType type) =>
            new(name, type, IsPrivate: false, IsReadOnly: true, IsMethod: false, IsPropertyGetter: false, IsStatic: false);
        static ClassMemberInfo Method(string name, FunctionType fn) =>
            new(name, fn, IsPrivate: false, IsReadOnly: true, IsMethod: true, IsPropertyGetter: false, IsStatic: false);

        members["length"] = Field("length", EraType.Int);
        members["is_empty"] = Field("is_empty", EraType.Bool);
        members["indent_level"] = Field("indent_level", EraType.Int);

        members["append"] = Method("append", new FunctionType([("value", EraType.Any, false)], sbType));
        members["append_line"] = Method("append_line", new FunctionType([("value", EraType.Any, true)], sbType));
        members["append_join"] = Method("append_join", new FunctionType([("sep", EraType.String, false), ("items", EraType.Any, false)], sbType));
        members["append_lines"] = Method("append_lines", new FunctionType([("items", EraType.Any, false)], sbType));
        members["append_indent"] = Method("append_indent", new FunctionType([("value", EraType.Any, true)], sbType));
        members["append_indent_line"] = Method("append_indent_line", new FunctionType([("value", EraType.Any, true)], sbType));
        members["indent"] = Method("indent", new FunctionType([("delta", EraType.Int, true)], sbType));
        members["dedent"] = Method("dedent", new FunctionType([("delta", EraType.Int, true)], sbType));
        members["clear"] = Method("clear", new FunctionType([], sbType));
        members["to_string"] = Method("to_string", new FunctionType([], EraType.String));

        return sbType;
    }

    private static HostTypeCatalog RegisterBuiltInRuntimeTypes(HostTypeCatalog catalog)
    {
        var sbType = CreateStringBuilderType();
        var okFn = new FunctionType([("value", EraType.Any, false)], new ResultType(EraType.Any, EraType.Any));
        var errFn = new FunctionType([("error", EraType.Any, false)], new ResultType(EraType.Any, EraType.Any));
        return catalog
            .RegisterType("int", EraType.Int)
            .RegisterType("float", EraType.Float)
            .RegisterType("bool", EraType.Bool)
            .RegisterType("string", EraType.String)
            .RegisterGlobal("Ok", okFn)
            .RegisterGlobal("Err", errFn)
            .RegisterType("void", EraType.Void)
            .RegisterType("any", EraType.Any)
            .RegisterType("StringBuilder", sbType);
    }

    /// <summary>
    /// 创建纯独立脚本模式的类型目录（仅包含基础标量类型 <c>int/float/bool/string/void/any</c> 与内置 <c>StringBuilder</c>，
    /// 不注入任何 Era/VN 领域类型与全局函数），适用于将 <c>.ers</c> 作为独立带类型 Lua 超集（类 TypeScript）使用。
    /// </summary>
    public static HostTypeCatalog CreateStandalone()
    {
        return RegisterBuiltInRuntimeTypes(new HostTypeCatalog());
    }

    /// <summary>
    /// 创建包含 EraScript 基础角色/对话/世界类型的默认目录（零特定游戏业务耦合；
    /// 特定业务配置块、类型与钩子可通过 <see cref="RegisterConfigKind"/>、<see cref="RegisterHookAttribute"/>、
    /// <see cref="RegisterLocalizationFunction"/> 与 <see cref="RegisterType"/> 由外部宿主按需注册）。
    /// </summary>
    public static HostTypeCatalog CreateDefault()
    {
        var catalog = new HostTypeCatalog()
            .AddDefaultExpressions("normal", "smile", "surprised", "blush", "shocked", "excited", "smirk", "shy", "happy", "angry", "confident", "flustered")
            .AddTalents("female", "male", "lover", "affection", "cheerful", "curious", "spellcaster", "maid", "energetic", "gentle", "polite", "cooking_lover", "monster_spirit");

        var talentsBag = new HostObjectType("TalentBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var flagsBag = new HostObjectType("FlagBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var ablBag = new HostObjectType("AblBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var relationsBag = new HostObjectType("RelationBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);

        var charaType = new HostObjectType(
            "Chara",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["key"] = EraType.String,
                ["name"] = EraType.String,
                ["call_name"] = EraType.String,
                ["favor"] = EraType.Int,
                ["stamina"] = EraType.Int,
                ["energy"] = EraType.Int,
                ["talents"] = talentsBag,
                ["flags"] = flagsBag,
                ["abl"] = ablBag,
                ["relations"] = relationsBag,
            },
            IsCharacter: true,
            AllowedExpressions: catalog.DefaultExpressions);

        var worldType = new HostObjectType(
            "World",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["day"] = EraType.Int,
                ["dp"] = EraType.Int,
                ["slot"] = EraType.String,
                ["location"] = EraType.String,
                ["flags"] = flagsBag,
            });

        // Math / Str / Rng 由 Roslyn 源生成器（EraScript.Generators）按需 Opt-In 注册，
        // 避免在编译器与运行时两边重复维护签名（单点真源）。
        RegisterBuiltInRuntimeTypes(catalog)
            .RegisterType("Chara", charaType)
            .RegisterType("World", worldType)
            .RegisterGlobal("world", worldType)
            .RegisterGlobal("player", charaType)
            .RegisterGlobal("target", charaType)
            .RegisterGlobal("self", charaType)
            .RegisterGlobal("nar", new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("say", new FunctionType([("speaker", EraType.Any, false), ("text", EraType.String, true), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("ask", new FunctionType([("choices", EraType.Any, false)], EraType.String))
            .RegisterGlobal("trans", new FunctionType([("kind", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("toast", new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("debug_log", new FunctionType([("msg", EraType.Any, false)], EraType.Void))
            .RegisterHookAttribute("Talk")
            .RegisterHookAttribute("Kojo")
            .RegisterHookAttribute("Event")
            .RegisterHookAttribute("Daily")
            .RegisterHookAttribute("Command")
            .RegisterLocalizationFunction("nar", "toast");

        return catalog;
    }
}
