using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using Lua;

namespace EraScript.Runtime;

/// <summary>
/// 基于纯 C# <c>LuaCSharp</c>（Lua 5.2，零原生 DLL，原生支持脚本侧零 await 异步挂起）的 <see cref="IEraLuaBackend"/> 实现。
/// </summary>
public sealed class LuaCSharpBackend : IEraLuaBackend
{
    private readonly LuaState _state;

    public LuaState State => _state;
    public string BackendName => "LuaCSharp";
    public LuaTarget TargetLua { get; }
    public bool IsSandboxed => true;
    public bool SupportsAsyncHostCalls => true;

    public LuaCSharpBackend(LuaTarget target = LuaTarget.Lua52)
    {
        TargetLua = target;
        // 裸机沙箱：不打开任何 Lua 内置库（无 os/io/debug/string/table/math/package）
        _state = LuaState.Create();
        InstallMinimalSafePrimitives(_state);
    }

    public async ValueTask<object?[]> ExecuteLuaAsync(string luaCode, string chunkName, CancellationToken ct = default)
    {
        var results = await _state.DoStringAsync(luaCode, chunkName, ct);
        var arr = new object?[results.Length];
        for (int i = 0; i < results.Length; i++)
        {
            arr[i] = UnwrapValue(results[i]);
        }

        return arr;
    }

    public async ValueTask<object?[]> CallAsync(object callable, object?[] args, CancellationToken ct = default)
    {
        if (callable is not LuaFunction fn)
        {
            throw new ArgumentException("可调用对象不是 LuaCSharp LuaFunction。", nameof(callable));
        }

        var luaArgs = new LuaValue[args.Length];
        for (int i = 0; i < args.Length; i++) luaArgs[i] = WrapValue(args[i]);

        var results = await _state.CallAsync(fn, luaArgs, ct);
        var arr = new object?[results.Length];
        for (int i = 0; i < results.Length; i++) arr[i] = UnwrapValue(results[i]);
        return arr;
    }

    public object? GetGlobal(string name) => UnwrapValue(_state.Environment[name]);

    public void SetGlobal(string name, object? value) => _state.Environment[name] = WrapValue(value);

    public void RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        _state.Environment[name] = WrapCallback(callback);
    }

    public object CreateTable(IDictionary<string, object?>? initialValues = null)
    {
        var tbl = new LuaTable();
        if (initialValues is not null)
        {
            foreach (var (k, v) in initialValues)
            {
                tbl[k] = WrapValue(v);
            }
        }

        return tbl;
    }

    public void SetTableField(object table, object key, object? value)
    {
        var tbl = (LuaTable)table;
        tbl[WrapValue(key)] = WrapValue(value);
    }

    public object? GetTableField(object table, object key)
    {
        var tbl = (LuaTable)table;
        return UnwrapValue(tbl[WrapValue(key)]);
    }

    public void SetMetatable(object table, object? metatable)
    {
        var tbl = (LuaTable)table;
        tbl.Metatable = metatable as LuaTable;
    }

    public IReadOnlyList<object?> ReadArray(object table)
    {
        if (table is not LuaTable tbl) return [];
        int len = tbl.ArrayLength;
        var list = new object?[len];
        for (int i = 1; i <= len; i++)
        {
            list[i - 1] = UnwrapValue(tbl[i]);
        }

        return list;
    }

    public IReadOnlyDictionary<object, object?> ReadDictionary(object table)
    {
        var dict = new Dictionary<object, object?>();
        if (table is not LuaTable tbl) return dict;
        foreach (var kv in tbl)
        {
            object? k = UnwrapValue(kv.Key);
            if (k is not null) dict[k] = UnwrapValue(kv.Value);
        }

        return dict;
    }

    public string? TryExtractRuntimeError(Exception exception) =>
        exception is LuaRuntimeException lre ? lre.Message : null;

    internal static void InstallMinimalSafePrimitives(LuaState state)
    {
        // 仅安装 4 个绝对安全的基础表原语（零 IO/OS/Debug/StdLib，且 getmetatable 仅允许 table 防止 string 元表逃逸）
        state.Environment["setmetatable"] = new LuaFunction((ctx, _) =>
        {
            var table = ctx.GetArgument<LuaTable>(0);
            table.Metatable = ctx.HasArgument(1) ? ctx.GetArgument<LuaTable>(1) : null;
            return new(ctx.Return(table));
        });

        state.Environment["getmetatable"] = new LuaFunction((ctx, _) =>
        {
            var arg = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            if (arg.TryRead<LuaTable>(out var tbl) && tbl.Metatable is not null)
            {
                return new(ctx.Return(tbl.Metatable));
            }

            return new(ctx.Return(LuaValue.Nil));
        });

        state.Environment["type"] = new LuaFunction((ctx, _) =>
        {
            var arg = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            string t = arg.Type switch
            {
                LuaValueType.Nil => "nil",
                LuaValueType.Boolean => "boolean",
                LuaValueType.Number => "number",
                LuaValueType.String => "string",
                LuaValueType.Table => "table",
                LuaValueType.Function => "function",
                LuaValueType.Thread => "thread",
                _ => "userdata",
            };
            return new(ctx.Return(t));
        });

        state.Environment["next"] = new LuaFunction((ctx, _) =>
        {
            var tbl = ctx.GetArgument<LuaTable>(0);
            var key = ctx.ArgumentCount > 1 ? ctx.GetArgument(1) : LuaValue.Nil;
            if (tbl.TryGetNext(key, out var nextPair))
            {
                return new(ctx.Return(nextPair.Key, nextPair.Value));
            }

            return new(ctx.Return(LuaValue.Nil));
        });
    }

    private static LuaFunction WrapCallback(Func<object?[], CancellationToken, ValueTask<object?>> callback) =>
        new(async (ctx, ct) =>
        {
            int count = ctx.ArgumentCount;
            var args = new object?[count];
            for (int i = 0; i < count; i++) args[i] = UnwrapValue(ctx.GetArgument(i));
            object? result = await callback(args, ct);
            return result is null ? ctx.Return() : ctx.Return(WrapValue(result));
        });

    private static LuaValue WrapValue(object? val) => val switch
    {
        null => LuaValue.Nil,
        LuaValue lv => lv,
        bool b => b,
        int i => i,
        long l => (double)l,
        float f => f,
        double d => d,
        string s => s,
        LuaTable t => t,
        LuaFunction fn => fn,
        Func<object?[], CancellationToken, ValueTask<object?>> cb => WrapCallback(cb),
        _ => LuaValue.FromObject(val),
    };

    private static object? UnwrapValue(LuaValue val) => val.Type switch
    {
        LuaValueType.Nil => null,
        LuaValueType.Boolean => val.Read<bool>(),
        LuaValueType.Number => val.Read<double>(),
        LuaValueType.String => val.Read<string>(),
        LuaValueType.Table => val.Read<LuaTable>(),
        LuaValueType.Function => val.Read<LuaFunction>(),
        _ => val.Read<object>(),
    };

    public void Dispose() => _state.Dispose();
}
