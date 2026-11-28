using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using MoonSharp.Interpreter;

namespace EraScript.Runtime.MoonSharp;

/// <summary>
/// 基于纯 C# <c>MoonSharp</c>（<see cref="CoreModules.None"/> 裸机沙箱，零原生 DLL）的 <see cref="IEraLuaBackend"/> 实现。
/// 默认目标为 <see cref="LuaTarget.Lua52"/>，也可切换至 <see cref="LuaTarget.Lua51"/>。
/// </summary>
public sealed class MoonSharpBackend : IEraLuaBackend
{
    private readonly Script _script;

    public Script Script => _script;
    public string BackendName => "MoonSharp";
    public LuaTarget TargetLua { get; }
    public bool IsSandboxed => true;
    public bool SupportsAsyncHostCalls => false;

    public MoonSharpBackend(LuaTarget target = LuaTarget.Lua52)
    {
        TargetLua = target;
        // CoreModules.None：彻底零 Lua 标准库暴露（无 os/io/debug/string/table/math/package）
        _script = new Script(CoreModules.None);
        InstallMinimalSafePrimitives();
    }

    public ValueTask<object?[]> ExecuteLuaAsync(string luaCode, string chunkName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        DynValue res = _script.DoString(luaCode, codeFriendlyName: chunkName);
        return new ValueTask<object?[]>(UnwrapResults(res));
    }

    public ValueTask<object?[]> CallAsync(object callable, object?[] args, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var dynArgs = new object?[args.Length];
        for (int i = 0; i < args.Length; i++) dynArgs[i] = WrapValue(args[i]);
        DynValue res = _script.Call(callable, dynArgs);
        return new ValueTask<object?[]>(UnwrapResults(res));
    }

    public object? GetGlobal(string name) => UnwrapValue(_script.Globals.Get(name));

    public void SetGlobal(string name, object? value) => _script.Globals.Set(name, WrapValue(value));

    public void RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        _script.Globals.Set(name, WrapCallback(callback));
    }

    public object CreateTable(IDictionary<string, object?>? initialValues = null)
    {
        var tbl = new Table(_script);
        if (initialValues is not null)
        {
            foreach (var (k, v) in initialValues)
            {
                tbl.Set(k, WrapValue(v));
            }
        }

        return tbl;
    }

    public void SetTableField(object table, object key, object? value)
    {
        var tbl = (Table)table;
        tbl.Set(WrapValue(key), WrapValue(value));
    }

    public object? GetTableField(object table, object key)
    {
        var tbl = (Table)table;
        return UnwrapValue(tbl.Get(WrapValue(key)));
    }

    public void SetMetatable(object table, object? metatable)
    {
        var tbl = (Table)table;
        tbl.MetaTable = metatable as Table;
    }

    public IReadOnlyList<object?> ReadArray(object table)
    {
        if (table is not Table tbl) return [];
        int len = tbl.Length;
        var list = new object?[len];
        for (int i = 1; i <= len; i++)
        {
            list[i - 1] = UnwrapValue(tbl.Get(i));
        }

        return list;
    }

    public IReadOnlyDictionary<object, object?> ReadDictionary(object table)
    {
        var dict = new Dictionary<object, object?>();
        if (table is not Table tbl) return dict;
        foreach (var pair in tbl.Pairs)
        {
            object? k = UnwrapValue(pair.Key);
            if (k is not null) dict[k] = UnwrapValue(pair.Value);
        }

        return dict;
    }

    public string? TryExtractRuntimeError(Exception exception) =>
        exception is InterpreterException ie ? ie.DecoratedMessage ?? ie.Message : null;

    private void InstallMinimalSafePrimitives()
    {
        // 仅提供 4 个安全表原语，不加载任何 Lua 标准库
        _script.Globals.Set("setmetatable", DynValue.NewCallback((_, args) =>
        {
            var tbl = args.AsType(0, "setmetatable", DataType.Table).Table;
            var mtArg = args.Count > 1 ? args[1] : DynValue.Nil;
            tbl.MetaTable = mtArg.Type == DataType.Table ? mtArg.Table : null;
            return DynValue.NewTable(tbl);
        }));

        _script.Globals.Set("getmetatable", DynValue.NewCallback((_, args) =>
        {
            var arg = args.Count > 0 ? args[0] : DynValue.Nil;
            return arg.Type == DataType.Table && arg.Table.MetaTable is not null
                ? DynValue.NewTable(arg.Table.MetaTable)
                : DynValue.Nil;
        }));

        _script.Globals.Set("type", DynValue.NewCallback((_, args) =>
        {
            var arg = args.Count > 0 ? args[0] : DynValue.Nil;
            string t = arg.Type switch
            {
                DataType.Nil or DataType.Void => "nil",
                DataType.Boolean => "boolean",
                DataType.Number => "number",
                DataType.String => "string",
                DataType.Table => "table",
                DataType.Function or DataType.ClrFunction => "function",
                DataType.Thread => "thread",
                _ => "userdata",
            };
            return DynValue.NewString(t);
        }));

        _script.Globals.Set("next", DynValue.NewCallback((_, args) =>
        {
            var tbl = args.AsType(0, "next", DataType.Table).Table;
            var key = args.Count > 1 ? args[1] : DynValue.Nil;
            TablePair? pair = tbl.NextKey(key);
            return pair.HasValue ? DynValue.NewTuple(pair.Value.Key, pair.Value.Value) : DynValue.Nil;
        }));
    }

    private DynValue WrapCallback(Func<object?[], CancellationToken, ValueTask<object?>> callback) =>
        DynValue.NewCallback((_, cbArgs) =>
        {
            var arr = new object?[cbArgs.Count];
            for (int i = 0; i < cbArgs.Count; i++) arr[i] = UnwrapValue(cbArgs[i]);
            var vt = callback(arr, CancellationToken.None);
            object? res = vt.IsCompleted ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
            return WrapValue(res);
        });

    private DynValue WrapValue(object? val) => val switch
    {
        null => DynValue.Nil,
        DynValue dv => dv,
        bool b => DynValue.NewBoolean(b),
        int i => DynValue.NewNumber(i),
        long l => DynValue.NewNumber(l),
        float f => DynValue.NewNumber(f),
        double d => DynValue.NewNumber(d),
        string s => DynValue.NewString(s),
        Table t => DynValue.NewTable(t),
        Closure c => DynValue.NewClosure(c),
        Func<object?[], CancellationToken, ValueTask<object?>> cb => WrapCallback(cb),
        _ => DynValue.FromObject(_script, val),
    };

    private static object?[] UnwrapResults(DynValue val)
    {
        if (val.Type == DataType.Void) return [];
        if (val.Type == DataType.Tuple)
        {
            var arr = new object?[val.Tuple.Length];
            for (int i = 0; i < val.Tuple.Length; i++) arr[i] = UnwrapValue(val.Tuple[i]);
            return arr;
        }

        return [UnwrapValue(val)];
    }

    private static object? UnwrapValue(DynValue val) => val.Type switch
    {
        DataType.Nil or DataType.Void => null,
        DataType.Boolean => val.Boolean,
        DataType.Number => val.Number,
        DataType.String => val.String,
        DataType.Table => val.Table,
        DataType.Function => val.Function,
        DataType.ClrFunction => val.Callback,
        _ => val.ToObject(),
    };

    public void Dispose()
    {
        // MoonSharp Script 为纯托管对象，无需非托管资源释放
    }
}
