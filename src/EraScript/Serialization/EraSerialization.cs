using System.Collections.Concurrent;
using System.Globalization;
using EraScript.Runtime.Abstractions;

namespace EraScript.Serialization;

/// <summary>
/// 零反射双向 Lua 表序列化器接口（AOT / IL Trimming 友好）。
/// </summary>
public interface IEraFormatter<T>
{
    object? Serialize(T value, IEraLuaBackend backend, IEraFormatterResolver resolver);
    T Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver);
}

/// <summary>
/// 按类型解析 <see cref="IEraFormatter{T}"/> 的解析器契约。
/// </summary>
public interface IEraFormatterResolver
{
    IEraFormatter<T>? GetFormatter<T>();
}

/// <summary>
/// 线程安全的格式化器注册表；Roslyn 生成的 <c>[EraSerializable]</c> 格式化器会通过 <c>[ModuleInitializer]</c> 自动注册至 <see cref="Global"/>。
/// </summary>
public sealed class EraFormatterRegistry : IEraFormatterResolver
{
    public static EraFormatterRegistry Global { get; } = new();

    private readonly ConcurrentDictionary<Type, object> _formatters = new();

    public EraFormatterRegistry Register<T>(IEraFormatter<T> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        _formatters[typeof(T)] = formatter;
        return this;
    }

    /// <summary>注册生成的嵌套类型，不覆盖宿主已经安装的格式化器。</summary>
    public bool TryRegister<T>(IEraFormatter<T> formatter) => _formatters.TryAdd(typeof(T), formatter);

    public IEraFormatter<T>? GetFormatter<T>() =>
        _formatters.TryGetValue(typeof(T), out var found) ? (IEraFormatter<T>)found : null;
}

/// <summary>
/// 组合解析器：按顺序依次查询自定义解析器、全局自动注册表与内置基础类型解析器。
/// </summary>
public sealed class EraCompositeResolver : IEraFormatterResolver
{
    public static EraCompositeResolver Default { get; } = new(
        EraFormatterRegistry.Global,
        EraBuiltInFormatterResolver.Instance);

    private readonly IEraFormatterResolver[] _resolvers;

    public EraCompositeResolver(params IEraFormatterResolver[] resolvers)
    {
        _resolvers = resolvers ?? [];
    }

    public IEraFormatter<T>? GetFormatter<T>()
    {
        foreach (var resolver in _resolvers)
        {
            var fmt = resolver.GetFormatter<T>();
            if (fmt is not null) return fmt;
        }

        return null;
    }
}

/// <summary>
/// 零反射基础标量类型内置解析器（不调用 <c>MakeGenericType</c>，100% NativeAOT 友好）。
/// </summary>
public sealed class EraBuiltInFormatterResolver : IEraFormatterResolver
{
    public static EraBuiltInFormatterResolver Instance { get; } = new();

    public IEraFormatter<T>? GetFormatter<T>()
    {
        if (typeof(T) == typeof(bool)) return (IEraFormatter<T>)(object)BoolFormatter.Instance;
        if (typeof(T) == typeof(int)) return (IEraFormatter<T>)(object)IntFormatter.Instance;
        if (typeof(T) == typeof(ushort)) return (IEraFormatter<T>)(object)UnsignedFormatter<ushort>.Instance;
        if (typeof(T) == typeof(uint)) return (IEraFormatter<T>)(object)UnsignedFormatter<uint>.Instance;
        if (typeof(T) == typeof(ulong)) return (IEraFormatter<T>)(object)UnsignedFormatter<ulong>.Instance;
        if (typeof(T) == typeof(long)) return (IEraFormatter<T>)(object)LongFormatter.Instance;
        if (typeof(T) == typeof(float)) return (IEraFormatter<T>)(object)FloatFormatter.Instance;
        if (typeof(T) == typeof(double)) return (IEraFormatter<T>)(object)DoubleFormatter.Instance;
        if (typeof(T) == typeof(string)) return (IEraFormatter<T>)(object)StringFormatter.Instance;
        return null;
    }

    private sealed class BoolFormatter : IEraFormatter<bool>
    {
        public static readonly BoolFormatter Instance = new();
        public object? Serialize(bool value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value;
        public bool Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value switch
        {
            bool b => b,
            int i => i != 0,
            long l => l != 0,
            double d => d != 0,
            _ => false,
        };
    }

    private sealed class IntFormatter : IEraFormatter<int>
    {
        public static readonly IntFormatter Instance = new();
        public object? Serialize(int value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value;
        public int Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    // 在仅支持 double 的 VM 上也能精确往返完整的 64 位无符号编号。
    private sealed class UnsignedFormatter<T> : IEraFormatter<T> where T : struct, System.Numerics.IBinaryInteger<T>
    {
        public static readonly UnsignedFormatter<T> Instance = new();
        public object Serialize(T value, IEraLuaBackend backend, IEraFormatterResolver resolver)
        {
            ulong number = ulong.CreateChecked(value);
            return number > 9_007_199_254_740_991UL ? number.ToString(CultureInfo.InvariantCulture) : (double)number;
        }
        public T Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value is null ? T.Zero : T.CreateChecked(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
    }

    private sealed class LongFormatter : IEraFormatter<long>
    {
        public static readonly LongFormatter Instance = new();
        public object? Serialize(long value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value;
        public long Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value is null ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private sealed class FloatFormatter : IEraFormatter<float>
    {
        public static readonly FloatFormatter Instance = new();
        public object? Serialize(float value, IEraLuaBackend backend, IEraFormatterResolver resolver) => (double)value;
        public float Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value is null ? 0f : Convert.ToSingle(value, CultureInfo.InvariantCulture);
    }

    private sealed class DoubleFormatter : IEraFormatter<double>
    {
        public static readonly DoubleFormatter Instance = new();
        public object? Serialize(double value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value;
        public double Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value is null ? 0d : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    private sealed class StringFormatter : IEraFormatter<string>
    {
        public static readonly StringFormatter Instance = new();
        public object? Serialize(string value, IEraLuaBackend backend, IEraFormatterResolver resolver) => value;
        public string Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
            value?.ToString() ?? "";
    }
}

/// <summary>可空值类型零反射格式化器。</summary>
public sealed class EraNullableFormatter<T> : IEraFormatter<T?> where T : struct
{
    public static EraNullableFormatter<T> Instance { get; } = new();

    public object? Serialize(T? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (!value.HasValue) return null;
        return EraSerializer.Serialize(value.Value, backend, resolver);
    }

    public T? Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return null;
        return EraSerializer.Deserialize<T>(value, backend, resolver);
    }
}

/// <summary>枚举零反射格式化器（支持数值或枚举名双向解析）。</summary>
public sealed class EraEnumFormatter<TEnum> : IEraFormatter<TEnum> where TEnum : struct, Enum
{
    public static EraEnumFormatter<TEnum> Instance { get; } = new();

    public object? Serialize(TEnum value, IEraLuaBackend backend, IEraFormatterResolver resolver) =>
        Convert.ToInt32(value, CultureInfo.InvariantCulture);

    public TEnum Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return default;
        if (value is TEnum direct) return direct;
        if (value is string s && Enum.TryParse<TEnum>(s, ignoreCase: true, out var parsed)) return parsed;
        int intVal = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        return (TEnum)Enum.ToObject(typeof(TEnum), intVal);
    }
}

/// <summary>数组 <c>T[]</c> 零反射格式化器（1-based Lua 数组）。</summary>
public sealed class EraArrayFormatter<T> : IEraFormatter<T[]>
{
    public static EraArrayFormatter<T> Instance { get; } = new();

    public object? Serialize(T[] value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return null;
        var tbl = backend.CreateTable();
        for (int i = 0; i < value.Length; i++)
        {
            backend.SetTableField(tbl, i + 1, EraSerializer.Serialize(value[i], backend, resolver));
        }

        return tbl;
    }

    public T[] Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return [];
        var items = backend.ReadArray(value);
        var arr = new T[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            arr[i] = EraSerializer.Deserialize<T>(items[i], backend, resolver);
        }

        return arr;
    }
}

/// <summary><see cref="List{T}"/> 零反射格式化器。</summary>
public sealed class EraListFormatter<T> : IEraFormatter<List<T>>
{
    public static EraListFormatter<T> Instance { get; } = new();

    public object? Serialize(List<T> value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return null;
        var tbl = backend.CreateTable();
        for (int i = 0; i < value.Count; i++)
        {
            backend.SetTableField(tbl, i + 1, EraSerializer.Serialize(value[i], backend, resolver));
        }

        return tbl;
    }

    public List<T> Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return [];
        var items = backend.ReadArray(value);
        var list = new List<T>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            list.Add(EraSerializer.Deserialize<T>(items[i], backend, resolver));
        }

        return list;
    }
}

/// <summary><see cref="Dictionary{TKey, TValue}"/>（字符串键）零反射格式化器。</summary>
public sealed class EraDictionaryFormatter<TValue> : IEraFormatter<Dictionary<string, TValue>>
{
    public static EraDictionaryFormatter<TValue> Instance { get; } = new();

    public object? Serialize(Dictionary<string, TValue> value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        if (value is null) return null;
        var tbl = backend.CreateTable();
        foreach (var kv in value)
        {
            backend.SetTableField(tbl, kv.Key, EraSerializer.Serialize(kv.Value, backend, resolver));
        }

        return tbl;
    }

    public Dictionary<string, TValue> Deserialize(object? value, IEraLuaBackend backend, IEraFormatterResolver resolver)
    {
        var dict = new Dictionary<string, TValue>(StringComparer.Ordinal);
        if (value is null) return dict;
        foreach (var kv in backend.ReadDictionary(value))
        {
            string key = kv.Key.ToString() ?? "";
            dict[key] = EraSerializer.Deserialize<TValue>(kv.Value, backend, resolver);
        }

        return dict;
    }
}

/// <summary>
/// 统一零反射序列化门面：跨 <c>LuaCSharp</c> / <c>NLua</c> / <c>MoonSharp</c> / <c>NuLua</c> 将强类型 DTO 与 Lua 表无损互转。
/// </summary>
public static class EraSerializer
{
    public static object? Serialize<T>(T value, IEraLuaBackend backend, IEraFormatterResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (value is null) return null;
        var active = resolver ?? EraCompositeResolver.Default;
        var formatter = active.GetFormatter<T>()
            ?? throw new InvalidOperationException($"未找到类型 '{typeof(T).FullName}' 的 IEraFormatter<T>。请为其添加 [EraSerializable] 或注册自定义格式化器。");
        return formatter.Serialize(value, backend, active);
    }

    public static T Deserialize<T>(object? value, IEraLuaBackend backend, IEraFormatterResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (value is null) return default!;
        var active = resolver ?? EraCompositeResolver.Default;
        var formatter = active.GetFormatter<T>()
            ?? throw new InvalidOperationException($"未找到类型 '{typeof(T).FullName}' 的 IEraFormatter<T>。请为其添加 [EraSerializable] 或注册自定义格式化器。");
        return formatter.Deserialize(value, backend, active);
    }
}
