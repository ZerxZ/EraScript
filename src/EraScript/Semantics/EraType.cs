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
/// <c>.erc</c> 中声明的强类型标志（<c>flag</c>）定义，同步映射到 <c>world.flags.&lt;key&gt;</c> / <c>chara.flags.&lt;key&gt;</c> 静态类型。
/// </summary>
public sealed record EraFlagDefinition(
    string Key,
    string Scope,
    EraType ValueType,
    string? DisplayName = null);

