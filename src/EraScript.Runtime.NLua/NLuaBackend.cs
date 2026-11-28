using System.Reflection;
using System.Text;
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using NLua;
using NLua.Exceptions;

namespace EraScript.Runtime.NLua;

/// <summary>
/// 基于原生 C <c>Lua 5.4</c>（<c>NLua 1.7.9</c>）的 <see cref="IEraLuaBackend"/> 实现。
/// 默认目标为 <see cref="LuaTarget.Lua54"/>（原生支持 <c>local x &lt;const&gt;</c> 与 <c>goto</c>），
/// 启动时自动剥离全部 Lua 内置标准库（<c>os</c>/<c>io</c>/<c>debug</c>/<c>string</c>/<c>table</c>/<c>math</c>/<c>package</c>），
/// 保持与裸机 <c>LuaCSharp</c> 完全一致的零内置库安全沙箱模型。
/// </summary>
public sealed class NLuaBackend : IEraLuaBackend
{
    private readonly global::NLua.Lua _lua;
    private readonly LuaFunction _makeCallbackFn;
    private readonly LuaFunction _newTableFn;
    private readonly LuaFunction _setMetatableFn;
    private readonly Dictionary<int, Func<object?[], CancellationToken, ValueTask<object?>>> _callbacks = [];
    private int _nextCallbackId;
    private bool _disposed;

    public global::NLua.Lua Lua => _lua;
    public string BackendName => "NLua";
    public LuaTarget TargetLua { get; }
    public bool IsSandboxed { get; }
    public bool SupportsAsyncHostCalls => false;

    public NLuaBackend(LuaTarget target = LuaTarget.Lua54, bool sandboxed = true)
    {
        TargetLua = target;
        IsSandboxed = sandboxed;
        _lua = new global::NLua.Lua();
        _lua.State.Encoding = Encoding.UTF8;

        // 注册内部固定签名分发器，并通过闭包捕获 select 与分发器，确保沙箱清理后外部脚本不可见
        _lua.RegisterFunction(
            "__era_nlua_dispatch",
            this,
            typeof(NLuaBackend).GetMethod(nameof(DispatchCallback), BindingFlags.Instance | BindingFlags.NonPublic)!);

        var helpers = _lua.DoString("""
            local _select = select
            local _setmt = setmetatable
            local _dispatch = __era_nlua_dispatch
            __era_nlua_dispatch = nil

            local function make_cb(id)
                return function(...)
                    local n = _select('#', ...)
                    local packed = {}
                    for i = 1, n do
                        packed[i] = _select(i, ...)
                    end
                    return _dispatch(id, packed, n)
                end
            end

            local function new_tbl()
                return {}
            end

            local function set_mt(t, mt)
                return _setmt(t, mt)
            end

            return make_cb, new_tbl, set_mt
            """);

        _makeCallbackFn = (LuaFunction)helpers[0];
        _newTableFn = (LuaFunction)helpers[1];
        _setMetatableFn = (LuaFunction)helpers[2];

        if (sandboxed)
        {
            ApplyBareSandbox();
        }
    }

    public ValueTask<object?[]> ExecuteLuaAsync(string luaCode, string chunkName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        object[] raw = _lua.DoString(luaCode, chunkName) ?? [];
        var result = new object?[raw.Length];
        for (int i = 0; i < raw.Length; i++) result[i] = NormalizeFromLua(raw[i]);
        return new ValueTask<object?[]>(result);
    }

    public ValueTask<object?[]> CallAsync(object callable, object?[] args, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (callable is not LuaFunction fn)
        {
            throw new ArgumentException("可调用对象不是 NLua LuaFunction。", nameof(callable));
        }

        object?[] prepared = new object?[args.Length];
        for (int i = 0; i < args.Length; i++) prepared[i] = PrepareForLua(args[i]);

        object[] raw = fn.Call(prepared) ?? [];
        var result = new object?[raw.Length];
        for (int i = 0; i < raw.Length; i++) result[i] = NormalizeFromLua(raw[i]);
        return new ValueTask<object?[]>(result);
    }

    public object? GetGlobal(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NormalizeFromLua(_lua[name]);
    }

    public void SetGlobal(string name, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lua[name] = PrepareForLua(value);
    }

    public void RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lua[name] = CreateLuaCallback(callback);
    }

    public object CreateTable(IDictionary<string, object?>? initialValues = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)_newTableFn.Call()[0];
        if (initialValues is not null)
        {
            foreach (var (k, v) in initialValues)
            {
                tbl[k] = PrepareForLua(v);
            }
        }

        return tbl;
    }

    public void SetTableField(object table, object key, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        tbl[key] = PrepareForLua(value);
    }

    public object? GetTableField(object table, object key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        return NormalizeFromLua(tbl[key]);
    }

    public void SetMetatable(object table, object? metatable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _setMetatableFn.Call(table, metatable);
    }

    public IReadOnlyList<object?> ReadArray(object table)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (table is not LuaTable tbl) return [];

        var list = new List<object?>();
        long idx = 1;
        while (true)
        {
            object? val = tbl[idx];
            if (val is null) break;
            list.Add(NormalizeFromLua(val));
            idx++;
        }

        return list;
    }

    public IReadOnlyDictionary<object, object?> ReadDictionary(object table)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var dict = new Dictionary<object, object?>();
        if (table is not LuaTable tbl) return dict;

        foreach (object key in tbl.Keys)
        {
            object? normKey = NormalizeFromLua(key);
            if (normKey is not null)
            {
                dict[normKey] = NormalizeFromLua(tbl[key]);
            }
        }

        return dict;
    }

    public string? TryExtractRuntimeError(Exception exception) =>
        exception is LuaException le ? le.Message : null;

    private LuaFunction CreateLuaCallback(Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        int id = ++_nextCallbackId;
        _callbacks[id] = callback;
        return (LuaFunction)_makeCallbackFn.Call(id)[0];
    }

    private object? DispatchCallback(int id, LuaTable packedArgs, int count)
    {
        if (!_callbacks.TryGetValue(id, out var cb)) return null;

        var args = new object?[count];
        for (int i = 1; i <= count; i++)
        {
            args[i - 1] = NormalizeFromLua(packedArgs[i]);
        }

        var vt = cb(args, CancellationToken.None);
        object? res = vt.IsCompleted ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
        return PrepareForLua(res);
    }

    private object? PrepareForLua(object? val) => val switch
    {
        Func<object?[], CancellationToken, ValueTask<object?>> cb => CreateLuaCallback(cb),
        _ => val,
    };

    private static object? NormalizeFromLua(object? val) => val switch
    {
        null => null,
        long l => (double)l,
        int i => (double)i,
        float f => (double)f,
        _ => val,
    };

    private void ApplyBareSandbox()
    {
        // 清空字符串等非表类型的默认元表（防止 (""):byte / getmetatable("").__index 绕过 string=nil 拿回原生 string 库），
        // 限制 getmetatable 仅作用于 table，并剥离全部 Lua 内置库与危险全局函数
        _lua.DoString("""
            if debug ~= nil and debug.setmetatable ~= nil then
                debug.setmetatable("", nil)
            end

            local _raw_getmetatable = getmetatable
            local _raw_type = type
            getmetatable = function(obj)
                if _raw_type(obj) ~= "table" then return nil end
                return _raw_getmetatable(obj)
            end

            local blocked = {
                "os", "io", "debug", "package", "require", "dofile", "loadfile", "load", "loadstring",
                "collectgarbage", "string", "table", "math", "coroutine", "utf8",
                "print", "select", "luanet", "import", "warn"
            }
            for i = 1, #blocked do
                _G[blocked[i]] = nil
            end
            """);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _makeCallbackFn.Dispose();
        _newTableFn.Dispose();
        _setMetatableFn.Dispose();
        _lua.Dispose();
    }
}
