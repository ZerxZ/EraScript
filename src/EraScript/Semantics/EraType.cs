using EraScript.Diagnostics;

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
    IReadOnlyList<EraType>? TypeArguments = null) : EraType
{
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
        return new FunctionType(ps, ret, TypeParameters, TypeArguments?.Select(a => a.Substitute(effective)).ToArray());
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
        return new FunctionType(ps, ret, TypeParameters: null, TypeArguments: typeArgs);
    }

    public override string ToString()
    {
        string tpPart = TypeArguments is { Count: > 0 }
            ? $"<{string.Join(", ", TypeArguments)}>"
            : (TypeParameters is { Count: > 0 } ? $"<{string.Join(", ", TypeParameters)}>" : "");
        return $"{tpPart}({string.Join(", ", Parameters.Select(p => $"{p.Name}: {p.Type}"))}) => {ReturnType}";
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
/// 宿主 API 与内容键白名单目录（由 C# 后端/源生成器注入，零反射）。
/// </summary>
public sealed class HostTypeCatalog
{
    private readonly Dictionary<string, EraType> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _namedTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _traitKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _defaultExpressions = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, EraType> Globals => _globals;
    public IReadOnlyDictionary<string, EraType> NamedTypes => _namedTypes;
    public IReadOnlySet<string> TraitKeys => _traitKeys;
    public IReadOnlySet<string> DefaultExpressions => _defaultExpressions;

    public HostTypeCatalog RegisterType(string name, EraType type)
    {
        _namedTypes[name] = type;
        return this;
    }

    public HostTypeCatalog RegisterGlobal(string name, EraType type)
    {
        _globals[name] = type;
        return this;
    }

    public HostTypeCatalog AddTraits(params string[] traits)
    {
        foreach (string t in traits) _traitKeys.Add(t);
        return this;
    }

    public HostTypeCatalog AddDefaultExpressions(params string[] expressions)
    {
        foreach (string e in expressions) _defaultExpressions.Add(e);
        return this;
    }

    /// <summary>
    /// 创建包含 EgoPro 核心标准库（Math / Str / Rng）与基础 Era/Duel 类型的默认目录。
    /// </summary>
    public static HostTypeCatalog CreateDefault()
    {
        var catalog = new HostTypeCatalog()
            .AddDefaultExpressions("normal", "smile", "surprised", "blush", "shocked", "excited", "smirk", "shy", "happy", "angry", "confident", "flustered")
            .AddTraits("female", "male", "lover", "affection", "cheerful", "curious", "spellcaster", "maid", "energetic", "gentle", "polite", "cooking_lover", "monster_spirit");

        var traitsBag = new HostObjectType("TraitBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var flagsBag = new HostObjectType("FlagBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var ablBag = new HostObjectType("AblBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);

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
                ["traits"] = traitsBag,
                ["flags"] = flagsBag,
                ["abl"] = ablBag,
            },
            IsCharacter: true,
            AllowedExpressions: catalog.DefaultExpressions);

        var duelResultType = new HostObjectType(
            "DuelResult",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["player_won"] = EraType.Bool,
                ["surrendered"] = EraType.Bool,
                ["turns"] = EraType.Int,
                ["lp_left"] = EraType.Int,
            });

        var duelCtxType = new HostObjectType(
            "DuelEventContext",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["by_player"] = EraType.Bool,
                ["cause_card_code"] = EraType.Int,
                ["card_code"] = EraType.Int,
                ["card_chara"] = charaType.MakeNullable(),
            });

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
        catalog
            .RegisterType("int", EraType.Int)
            .RegisterType("float", EraType.Float)
            .RegisterType("bool", EraType.Bool)
            .RegisterType("string", EraType.String)
            .RegisterType("void", EraType.Void)
            .RegisterType("any", EraType.Any)
            .RegisterType("Chara", charaType)
            .RegisterType("DuelResult", duelResultType)
            .RegisterType("DuelEventContext", duelCtxType)
            .RegisterType("World", worldType)
            .RegisterGlobal("world", worldType)
            .RegisterGlobal("player", charaType)
            .RegisterGlobal("target", charaType)
            .RegisterGlobal("self", charaType)
            .RegisterGlobal("nar", new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("say", new FunctionType([("speaker", EraType.Any, false), ("text", EraType.String, true), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("ask", new FunctionType([("choices", EraType.Any, false)], EraType.String))
            .RegisterGlobal("trans", new FunctionType([("kind", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("duel_cutin", new FunctionType([("a", EraType.Any, false), ("b", EraType.Any, true), ("c", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("start_duel", new FunctionType([("opts", EraType.Any, true)], duelResultType))
            .RegisterGlobal("toast", new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void))
            .RegisterGlobal("debug_log", new FunctionType([("msg", EraType.Any, false)], EraType.Void));

        return catalog;
    }
}
