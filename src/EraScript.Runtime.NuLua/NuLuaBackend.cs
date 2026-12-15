using System.Runtime.InteropServices;
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using NuLua;
using NuLua.Lua54;
using NuLua.Luau;

namespace EraScript.Runtime.NuLua;

internal static class NuLuaNativeResolver
{
    private static int _initialized;

    internal static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;

        var interopAsm = typeof(global::NuLua.Interop.Lua54.lua_State).Assembly;
        NativeLibrary.SetDllImportResolver(interopAsm, static (libraryName, assembly, searchPath) =>
        {
            if (libraryName is "lua54" or "liblua54")
            {
                string rid = GetCurrentRid();
                string fileName = OperatingSystem.IsWindows() ? "lua54.dll"
                    : OperatingSystem.IsMacOS() ? "liblua54.dylib"
                    : "liblua54.so";
                string isolatedPath = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", "nulua", fileName);
                if (File.Exists(isolatedPath) && NativeLibrary.TryLoad(isolatedPath, out nint handle))
                {
                    return handle;
                }
            }

            return IntPtr.Zero;
        });
    }

    private static string GetCurrentRid()
    {
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }
}

/// <summary>
/// <see cref="NuLuaBackend{TState}"/> 静态工厂入口，提供开箱即用的
/// <c>NuLua.Lua54</c>（原生 C Lua 5.4）与 <c>NuLua.Luau</c>（Roblox Luau）零内置库沙箱后端，
/// 同时支持传入任意 <see cref="ILuaState{TState}"/>（如 <c>Lua51</c>/<c>Lua52</c>/<c>Lua53</c>/<c>Lua55</c>/<c>LuaJit</c>）。
/// </summary>
public static class NuLuaBackend
{
    /// <summary>
    /// 创建基于 <c>NuLua.Lua54</c> 的原生 Lua 5.4 后端（默认开启零内置库沙箱与原生 <c>async/await</c> 挂起）。
    /// </summary>
    public static NuLuaBackend<Lua54State> CreateLua54(bool sandboxed = true)
    {
        NuLuaNativeResolver.EnsureInitialized();
        var state = Lua54State.Create();
        state.OpenBaseLibrary();
        return new NuLuaBackend<Lua54State>(state, LuaTarget.Lua54, "NuLua(Lua54)", sandboxed);
    }

    /// <summary>
    /// 创建基于 <c>NuLua.Luau</c> 的 Luau 后端（默认目标为 <see cref="LuaTarget.Luau"/>，
    /// 原生支持 Luau <c>continue</c> / 复合赋值 / 内联 <c>if ... then ... else</c> 与异步挂起）。
    /// </summary>
    public static NuLuaBackend<LuauState> CreateLuau(bool sandboxed = true)
    {
        var state = LuauState.Create();
        state.OpenBaseLibrary();
        return new NuLuaBackend<LuauState>(state, LuaTarget.Luau, "NuLua(Luau)", sandboxed);
    }

    /// <summary>
    /// 包装外部已创建的任意 <see cref="ILuaState{TState}"/>（如 <c>Lua51State</c> / <c>Lua52State</c> / <c>LuaJitState</c>）。
    /// </summary>
    public static NuLuaBackend<TState> Create<TState>(
        TState state,
        LuaTarget target,
        string backendName = "NuLua",
        bool sandboxed = true)
        where TState : class, ILuaState<TState>
    {
        return new NuLuaBackend<TState>(state, target, backendName, sandboxed);
    }
}

/// <summary>
/// 基于 <c>nuskey8/NuLua</c>（<see cref="ILuaState{TState}"/>）的通用 <see cref="IEraLuaBackend"/> 实现。
/// 仅开启最小 Base 基础原语并剥离危险全局（<c>dofile</c>/<c>loadfile</c>/<c>load</c>/<c>require</c>/<c>os</c>/<c>io</c>/<c>debug</c>/<c>package</c> 等），
/// 原生支持脚本零 <c>await</c> 异步调用 C# 宿主函数。
/// </summary>
public sealed class NuLuaBackend<TState> : IEraLuaBackend
    where TState : class, ILuaState<TState>
{
    // NuLua 0.2.0 将异步入口委托缓存在每种状态类型的静态字段中。多个 VM 首次同时注册时，
    // 较早交给原生 VM 的委托可能被另一个实例覆盖。仅串行创建闭包，执行回调时不持锁。
    private static readonly Lock FunctionRegistration = new();
    private readonly TState _state;
    private readonly LuaFunction _setMetatableFn;
    private bool _disposed;

    public TState State => _state;
    public string BackendName { get; }
    public LuaTarget TargetLua { get; }
    public bool IsSandboxed { get; }
    public bool SupportsAsyncHostCalls => true;

    public NuLuaBackend(TState state, LuaTarget target, string backendName = "NuLua", bool sandboxed = true)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        TargetLua = target;
        BackendName = backendName;
        IsSandboxed = sandboxed;

        // 捕获最小 setmetatable 辅助函数，支持后续绑定与清空（nil）元表
        var helperRes = _state.DoString("""
            local _setmt = setmetatable
            return function(t, mt)
                return _setmt(t, mt)
            end
            """);
        _setMetatableFn = helperRes[0].Read<LuaFunction>();

        if (sandboxed)
        {
            ApplyBareSandbox();
        }
    }

    public async ValueTask<object?[]> ExecuteLuaAsync(string luaCode, string chunkName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        _state.LoadString(luaCode.AsSpan(), chunkName.AsSpan());
        using var chunkFn = _state.ToLuaValue(-1).Read<LuaFunction>();
        _state.Pop(1);

        var raw = await chunkFn.InvokeAsync(ReadOnlyMemory<LuaValue>.Empty, ct);
        return ConvertResults(raw);
    }

    public async ValueTask<object?[]> CallAsync(object callable, object?[] args, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (callable is not LuaFunction fn)
        {
            throw new ArgumentException("可调用对象不是 NuLua LuaFunction。", nameof(callable));
        }

        var luaArgs = new LuaValue[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            luaArgs[i] = ToLuaValue(args[i]);
        }

        // 始终通过主 _state 发起异步调用，避免钩子函数在临时协程线程中注册后因协程回收触发 ObjectDisposedException
        var rebound = new LuaFunction(_state, fn.Reference);
        var raw = await rebound.InvokeAsync(luaArgs, ct);
        return ConvertResults(raw);
    }

    public object? GetGlobal(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return FromLuaValue(_state[name]);
    }

    public void SetGlobal(string name, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _state[name] = ToLuaValue(value);
    }

    public void RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _state[name] = LuaValue.FromFunction(CreateLuaFunction(callback));
    }

    public object CreateTable(IDictionary<string, object?>? initialValues = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = _state.CreateTable(0, initialValues?.Count ?? 0);
        if (initialValues is not null)
        {
            foreach (var (k, v) in initialValues)
            {
                tbl[k] = ToLuaValue(v);
            }
        }

        return tbl;
    }

    public void SetTableField(object table, object key, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        LuaValue lv = ToLuaValue(value);
        switch (key)
        {
            case string s:
                tbl[s] = lv;
                break;
            case int i:
                tbl[i] = lv;
                break;
            case long l:
                tbl[(int)l] = lv;
                break;
            default:
                tbl[ToLuaValue(key)] = lv;
                break;
        }
    }

    public object? GetTableField(object table, object key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        LuaValue raw = key switch
        {
            string s => tbl[s],
            int i => tbl[i],
            long l => tbl[(int)l],
            _ => tbl[ToLuaValue(key)],
        };
        return FromLuaValue(raw);
    }

    public void SetMetatable(object table, object? metatable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        LuaValue mtVal = metatable is LuaTable mt ? LuaValue.FromTable(mt) : default;
        _setMetatableFn.Invoke([LuaValue.FromTable(tbl), mtVal]);
    }

    public IReadOnlyList<object?> ReadArray(object table)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        int len = tbl.Length;
        var list = new List<object?>(len);
        for (int i = 1; i <= len; i++)
        {
            list.Add(FromLuaValue(tbl[i]));
        }

        return list;
    }

    public IReadOnlyDictionary<object, object?> ReadDictionary(object table)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tbl = (LuaTable)table;
        var dict = new Dictionary<object, object?>();
        foreach (var kv in tbl)
        {
            object? k = FromLuaValue(kv.Key);
            if (k is not null)
            {
                dict[k] = FromLuaValue(kv.Value);
            }
        }

        return dict;
    }

    public string? TryExtractRuntimeError(Exception exception) =>
        exception is LuaException le ? le.Message : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _setMetatableFn.Dispose();
        _state.Dispose();
    }

    private void ApplyBareSandbox()
    {
        string[] blockedGlobals =
        [
            "os", "io", "debug", "package", "string", "table", "math", "utf8", "coroutine",
            "bit32", "buffer", "vector",
            "dofile", "loadfile", "load", "loadstring", "require", "collectgarbage",
            "print", "warn", "newproxy",
        ];

        foreach (string name in blockedGlobals)
        {
            _state[name] = default;
        }

        // 防护 string 共享元表泄露（仅对可写元表生效；Luau 沙箱默认冻结 string 元表，此处用 pcall 兼容）
        _state.DoString("""
            if getmetatable ~= nil then
                local ok, smt = pcall(getmetatable, "")
                if ok and smt ~= nil and type(smt) == "table" then
                    pcall(function()
                        smt.__index = nil
                        smt.__metatable = false
                    end)
                end
            end
            """);
    }

    private LuaFunction CreateLuaFunction(Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        lock (FunctionRegistration) return _state.CreateFunction(InvokeAsync);

        async ValueTask<int> InvokeAsync(TState s, LuaFuncArguments args, CancellationToken ct)
        {
            var clrArgs = new object?[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                clrArgs[i] = FromLuaValue(args[i]);
            }

            object? res = await callback(clrArgs, ct);
            if (res is null)
            {
                return 0;
            }

            s.Push(ToLuaValue(res));
            return 1;
        }
    }

    private LuaValue ToLuaValue(object? value) => value switch
    {
        null => default,
        LuaValue lv => lv,
        bool b => LuaValue.FromBoolean(b),
        int i => LuaValue.FromNumber(i),
        long l => LuaValue.FromNumber(l),
        float f => LuaValue.FromNumber(f),
        double d => LuaValue.FromNumber(d),
        string s => LuaValue.FromString(s),
        LuaTable t => LuaValue.FromTable(t),
        LuaFunction fn => LuaValue.FromFunction(fn),
        Func<object?[], CancellationToken, ValueTask<object?>> cb => LuaValue.FromFunction(CreateLuaFunction(cb)),
        IDictionary<string, object?> dict => LuaValue.FromTable((LuaTable)CreateTable(dict)),
        _ => LuaValue.FromString(value.ToString() ?? ""),
    };

    private object? FromLuaValue(LuaValue value) => value.Type switch
    {
        LuaValueType.Nil => null,
        LuaValueType.Boolean => value.Read<bool>(),
        LuaValueType.Number => value.Read<double>(),
        LuaValueType.String => value.Read<string>(),
        LuaValueType.Table => new LuaTable(_state, value.Read<LuaTable>().Reference),
        LuaValueType.Function => new LuaFunction(_state, value.Read<LuaFunction>().Reference),
        _ => value.ToString(),
    };

    private object?[] ConvertResults(LuaValue[] raw)
    {
        var result = new object?[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            result[i] = FromLuaValue(raw[i]);
        }

        return result;
    }
}
