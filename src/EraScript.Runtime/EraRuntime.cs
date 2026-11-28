using System.Globalization;
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;
using Lua;

namespace EraScript.Runtime;

/// <summary>
/// 角色台词演出回调上下文（支持在 C# 宿主中异步等待前端文字演出播完，脚本层零 <c>await</c>）。
/// </summary>
public sealed record EraSayRequest(
    LuaValue Speaker,
    string Expression,
    string Text,
    LuaTable? Options);

/// <summary>
/// EraScript 零 Lua 标准库沙箱运行时（基于纯 C# <c>LuaCSharp</c> 裸机）。
/// 默认不加载任何 Lua 内置库（无 <c>os</c>/<c>io</c>/<c>debug</c>/<c>string</c>/<c>table</c>/<c>math</c>/<c>package</c>），
/// 所有基础能力均通过 C# 宿主按需 Opt-In 注入。
/// </summary>
public sealed class EraRuntime : IDisposable
{
    private readonly LuaState _state;
    private readonly EraCompiler _compiler;
    private readonly Dictionary<string, EraSourceMap> _sourceMaps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LuaValue> _moduleCache = new(StringComparer.Ordinal);
    private readonly EraSandboxGuard _sandboxGuard = new();
    private Func<string, string?>? _moduleResolver;
    private Func<EraSayRequest, CancellationToken, ValueTask>? _sayHandler;

    public LuaState State => _state;
    public EraCompiler Compiler => _compiler;
    public EraHookRegistry Hooks { get; } = new();
    public EraConfigRegistry Configs { get; } = new();
    public List<EraSayRequest> SayHistory { get; } = [];

    public EraRuntime(HostTypeCatalog? catalog = null)
    {
        // 裸机沙箱：不调用 OpenStandardLibraries()，彻底零 Lua 标准库暴露！
        _state = LuaState.Create();
        _compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        InstallRuntimeIntrinsics();
    }

    /// <summary>
    /// 创建纯独立脚本模式运行时（<c>.ers</c> 作为独立带类型 Lua 超集，不注入任何 Era/VN 业务全局类型），
    /// 可选启用纯 C# <c>CoreStd</c>（<c>Math</c>/<c>Str</c>/<c>Rng</c>）。
    /// </summary>
    public static EraRuntime CreateStandalone(bool useCoreStd = true, int? rngSeed = null)
    {
        var rt = new EraRuntime(HostTypeCatalog.CreateStandalone());
        if (useCoreStd) rt.UseCoreStd(rngSeed);
        return rt;
    }

    /// <summary>
    /// 按需启用纯 C# 核心标准库（<c>Math</c> / UTF-8 <c>Str</c> / 可设种子 <c>Rng</c>），
    /// 自动通过源生成器同时注册 Lua 函数与编译器类型目录。
    /// </summary>
    public EraRuntime UseCoreStd(int? rngSeed = null)
    {
        EraCoreStdLib.Install(_state, _compiler.Catalog, rngSeed);
        return this;
    }

    /// <summary>
    /// 按需启用 Jai 风格编译工作台元编程模块（<c>Workspace</c>），
    /// 允许 <c>build.ers</c> 脚本自行创建工作台、拦截编译消息并动态注入源码。
    /// </summary>
    public EraRuntime UseWorkspace(string? baseDirectory = null)
    {
        var mod = new EraWorkspaceModule(_state, baseDirectory);
        mod.InstallToLua(_state);
        EraWorkspaceModule.RegisterToCatalog(_compiler.Catalog);
        return this;
    }

    /// <summary>
    /// 注册模块解析器（用于 <c>import { ... } from "path"</c> 与 <c>include "path"</c>）。
    /// </summary>
    public EraRuntime UseModuleResolver(Func<string, string?> resolver)
    {
        _moduleResolver = resolver;
        return this;
    }

    /// <summary>
    /// 设置角色表情直呼（如 <c>dmg.smile("...")</c>）的异步宿主处理器。
    /// 若未自定义，默认记录到 <see cref="SayHistory"/>。
    /// </summary>
    public EraRuntime UseSayHandler(Func<EraSayRequest, CancellationToken, ValueTask> handler)
    {
        _sayHandler = handler;
        return this;
    }

    /// <summary>
    /// 配置沙箱执行配额（最大步数预算与单次执行超时），防止不受信任脚本通过死循环或无限递归卡死宿主线程。
    /// </summary>
    public EraRuntime UseSandboxLimits(EraSandboxLimits limits)
    {
        _sandboxGuard.Configure(limits);
        return this;
    }

    /// <summary>
    /// 注入全局变量或对象表到脚本沙箱环境。
    /// </summary>
    public EraRuntime SetGlobal(string name, LuaValue value)
    {
        _state.Environment[name] = value;
        return this;
    }

    /// <summary>
    /// 注入角色对象并同步注册到编译器类型目录为 <c>Chara</c>（自动开启表情直呼与素質白名单校验）。
    /// </summary>
    public EraRuntime SetCharacter(string name, LuaValue charaObject)
    {
        _state.Environment[name] = charaObject;
        if (_compiler.Catalog.NamedTypes.TryGetValue("Chara", out var charaType))
        {
            _compiler.Catalog.RegisterGlobal(name, charaType);
        }

        return this;
    }

    /// <summary>
    /// 读取脚本沙箱环境中的全局变量。
    /// </summary>
    public LuaValue GetGlobal(string name) => _state.Environment[name];

    /// <summary>
    /// 注册一个同步或异步 C# 宿主函数。
    /// 异步函数在执行 <c>await</c> 时会自动挂起当前脚本执行，脚本层无需写 <c>await</c>！
    /// </summary>
    public EraRuntime RegisterFunction(
        string name,
        Func<LuaFunctionExecutionContext, CancellationToken, ValueTask<int>> callback)
    {
        _state.Environment[name] = new LuaFunction(callback);
        return this;
    }

    /// <summary>
    /// 加载并执行一份角色/静态配置文件（强制按 <c>.erc</c> 边界校验），自动将声明的配置块注册至 <see cref="Configs"/>。
    /// </summary>
    public ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> LoadConfigAsync(
        string configSource,
        string filePath = "<config>.erc",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default)
    {
        string normalized = Path.GetExtension(filePath).Equals(".erc", StringComparison.OrdinalIgnoreCase)
            ? filePath
            : $"{filePath}.erc";
        return ExecuteAsync(configSource, normalized, throwOnCompileErrors, ct);
    }

    /// <summary>
    /// 加载并执行一份角色口上文件（强制按 <c>.erk</c> 边界校验），自动将特性钩子注册至 <see cref="Hooks"/>。
    /// </summary>
    public ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> LoadKojoAsync(
        string kojoSource,
        string filePath = "<kojo>.erk",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default)
    {
        string normalized = Path.GetExtension(filePath).Equals(".erk", StringComparison.OrdinalIgnoreCase)
            ? filePath
            : $"{filePath}.erk";
        return ExecuteAsync(kojoSource, normalized, throwOnCompileErrors, ct);
    }

    /// <summary>
    /// 编译并执行一段 EraScript 源码（自动按后缀识别 <c>.erc</c> 角色配置 / <c>.erk</c> 口上 / <c>.ers</c> 通用脚本）。
    /// 若编译期存在错误且 <paramref name="throwOnCompileErrors"/> 为真，抛出 <see cref="EraCompilationException"/>；
    /// 若运行期报错，自动通过 <see cref="EraSourceMap"/> 将报错行号还原为原始源文件行号。
    /// </summary>
    public async ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> ExecuteAsync(
        string eraSource,
        string filePath = "<eval>.ers",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default,
        bool strictFileSeparation = false)
    {
        var compiled = _compiler.Compile(
            eraSource,
            filePath,
            emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua52, emitSandboxGuard: _sandboxGuard.IsEnabled),
            strictFileSeparation: strictFileSeparation);
        if (!compiled.Success)
        {
            if (throwOnCompileErrors)
            {
                throw new EraCompilationException(compiled.Diagnostics);
            }

            return (compiled, []);
        }

        if (compiled.SourceMap is not null)
        {
            _sourceMaps[filePath] = compiled.SourceMap;
        }

        _sandboxGuard.BeginExecution(filePath, ct);

        try
        {
            var results = await _state.DoStringAsync(compiled.LuaCode, chunkName: filePath, ct);
            return (compiled, results);
        }
        catch (EraSandboxLimitException)
        {
            throw;
        }
        catch (Exception ex) when (_sandboxGuard.LastViolation is { } violation)
        {
            throw new EraSandboxLimitException(violation.Kind, violation.SourceFile, violation.SourceLine, violation.StepsExecuted, violation.Message, ex);
        }
        catch (LuaRuntimeException ex)
        {
            throw RemapRuntimeException(filePath, ex);
        }
    }

    /// <summary>
    /// 调用已编译的 Lua 函数，并在出错时自动通过 SourceMap 还原行号。
    /// </summary>
    public async ValueTask<LuaValue[]> CallAsync(
        LuaFunction function,
        LuaValue[]? args = null,
        string fallbackSourceFile = "<call>.ers",
        CancellationToken ct = default)
    {
        try
        {
            return await _state.CallAsync(function, args ?? [], ct);
        }
        catch (LuaRuntimeException ex)
        {
            throw RemapRuntimeException(fallbackSourceFile, ex);
        }
    }

    private EraRuntimeException RemapRuntimeException(string defaultFile, LuaRuntimeException ex)
    {
        string raw = ex.Message;
        string mapped = raw;

        // 1. 先按精准文件名匹配所有已加载模块的 SourceMap
        foreach (var (_, sourceMap) in _sourceMaps)
        {
            mapped = sourceMap.RewriteErrorMessage(mapped, allowGenericChunk: false);
        }

        // 2. 若仍包含通用 chunk:line，再用当前执行文件的 SourceMap 还原
        if (mapped == raw && _sourceMaps.TryGetValue(defaultFile, out var activeMap))
        {
            mapped = activeMap.RewriteErrorMessage(mapped, allowGenericChunk: true);
        }

        return new EraRuntimeException(defaultFile, mapped, raw, ex);
    }

    private void InstallRuntimeIntrinsics()
    {
        // 沙箱执行步数/超时守卫（仅在启用 UseSandboxLimits 时由编译器在循环与函数入口插桩调用）
        _state.Environment["__era_tick"] = new LuaFunction((ctx, _) =>
        {
            int line = ctx.HasArgument(0) ? (int)ctx.GetArgument<double>(0) : 1;
            _sandboxGuard.Tick(line);
            return new(ctx.Return());
        });

        // 最小安全 setmetatable：仅为编译器生成的 class 实例设置元表，不暴露完整 Lua base 库
        _state.Environment["setmetatable"] = new LuaFunction((ctx, _) =>
        {
            var table = ctx.GetArgument<LuaTable>(0);
            table.Metatable = ctx.HasArgument(1) ? ctx.GetArgument<LuaTable>(1) : null;
            return new(ctx.Return(table));
        });

        // ?. 安全属性读取
        _state.Environment["__era_opt"] = new LuaFunction(async (ctx, ct) =>
        {
            var obj = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            if (obj.Type == LuaValueType.Nil) return ctx.Return(LuaValue.Nil);
            var key = ctx.GetArgument(1);
            var value = await ctx.State.GetTableAsync(obj, key, ct);
            return ctx.Return(value);
        });

        // ?.(...) 安全调用
        _state.Environment["__era_opt_call"] = new LuaFunction(async (ctx, ct) =>
        {
            var fn = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            if (fn.Type == LuaValueType.Nil) return ctx.Return(LuaValue.Nil);

            var args = new LuaValue[Math.Max(0, ctx.ArgumentCount - 1)];
            for (int i = 1; i < ctx.ArgumentCount; i++)
            {
                args[i - 1] = ctx.GetArgument(i);
            }

            var res = await ctx.State.CallAsync(fn, args, ct);
            return res.Length > 0 ? ctx.Return(res[0]) : ctx.Return(LuaValue.Nil);
        });

        // ?? 空值合并：严格仅当左侧为 nil 时回退，false 不会被覆盖！
        _state.Environment["__era_coalesce"] = new LuaFunction((ctx, _) =>
        {
            var a = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            var b = ctx.ArgumentCount > 1 ? ctx.GetArgument(1) : LuaValue.Nil;
            return new(ctx.Return(a.Type == LuaValueType.Nil ? b : a));
        });

        // record / object 不可变浅拷贝覆盖：src with { a = 1, b = 2 }
        _state.Environment["__era_with"] = new LuaFunction((ctx, _) =>
        {
            var src = ctx.GetArgument<LuaTable>(0);
            var overrides = ctx.GetArgument<LuaTable>(1);

            var copy = new LuaTable { Metatable = src.Metatable };
            foreach (var kv in src)
            {
                copy[kv.Key] = kv.Value;
            }

            foreach (var kv in overrides)
            {
                copy[kv.Key] = kv.Value;
            }

            return new(ctx.Return(copy));
        });

        // 数组展开 [...a, x, ...b]
        _state.Environment["__era_spread_array"] = new LuaFunction((ctx, _) =>
        {
            var parts = ctx.GetArgument<LuaTable>(0);
            var result = new LuaTable();
            int outIdx = 1;
            int partsLen = parts.ArrayLength;

            for (int i = 1; i <= partsLen; i++)
            {
                if (!parts[i].TryRead<LuaTable>(out var part)) continue;
                bool isSpread = part["__spread"].TryRead<bool>(out var sp) && sp;
                var val = part["value"];

                if (isSpread)
                {
                    if (val.TryRead<LuaTable>(out var sub))
                    {
                        int subLen = sub.ArrayLength;
                        for (int j = 1; j <= subLen; j++)
                        {
                            result[outIdx++] = sub[j];
                        }
                    }
                }
                else
                {
                    result[outIdx++] = val;
                }
            }

            return new(ctx.Return(result));
        });

        // 对象展开 { ...baseObj, k: v }
        _state.Environment["__era_spread_obj"] = new LuaFunction((ctx, _) =>
        {
            var items = ctx.GetArgument<LuaTable>(0);
            var result = new LuaTable();
            int len = items.ArrayLength;

            for (int i = 1; i <= len; i++)
            {
                if (!items[i].TryRead<LuaTable>(out var item)) continue;
                bool isSpread = item["__spread"].TryRead<bool>(out var sp) && sp;
                var val = item["value"];

                if (isSpread)
                {
                    if (val.TryRead<LuaTable>(out var sub))
                    {
                        foreach (var kv in sub)
                        {
                            result[kv.Key] = kv.Value;
                        }
                    }
                }
                else
                {
                    var key = item["key"];
                    if (key.Type != LuaValueType.Nil)
                    {
                        result[key] = val;
                    }
                }
            }

            return new(ctx.Return(result));
        });

        // 0-based 半开区间切片 [start..end]
        _state.Environment["__era_slice"] = new LuaFunction((ctx, _) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            int arrLen = arr.ArrayLength;
            int start = (int)ctx.GetArgument<double>(1);
            int end = ctx.HasArgument(2) ? (int)ctx.GetArgument<double>(2) : arrLen;

            start = Math.Clamp(start, 0, arrLen);
            end = Math.Clamp(end, start, arrLen);

            var result = new LuaTable();
            int outIdx = 1;
            for (int i = start; i < end; i++)
            {
                result[outIdx++] = arr[i + 1];
            }

            return new(ctx.Return(result));
        });

        // C# 倒数索引 arr[^n]
        _state.Environment["__era_index_end"] = new LuaFunction((ctx, _) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            int fromEnd = (int)ctx.GetArgument<double>(1);
            int luaIndex = arr.ArrayLength - fromEnd + 1;
            if (luaIndex < 1 || luaIndex > arr.ArrayLength)
            {
                return new(ctx.Return(LuaValue.Nil));
            }

            return new(ctx.Return(arr[luaIndex]));
        });

        // in / not in 成员测试
        _state.Environment["__era_in"] = new LuaFunction((ctx, _) =>
        {
            var item = ctx.GetArgument(0);
            var collection = ctx.GetArgument(1);

            if (collection.TryRead<LuaTable>(out var tbl))
            {
                int len = tbl.ArrayLength;
                for (int i = 1; i <= len; i++)
                {
                    if (tbl[i].Equals(item))
                    {
                        return new(ctx.Return(true));
                    }
                }

                if (item.Type != LuaValueType.Nil && tbl[item].Type != LuaValueType.Nil)
                {
                    return new(ctx.Return(true));
                }

                return new(ctx.Return(false));
            }

            if (collection.TryRead<string>(out var str) && item.TryRead<string>(out var sub))
            {
                return new(ctx.Return(str.Contains(sub, StringComparison.Ordinal)));
            }

            return new(ctx.Return(false));
        });

        // 零依赖无状态迭代器，用于 for (let x of xs) 与列表推导
        var tableIterFn = new LuaFunction((ctx, _) =>
        {
            if (!ctx.GetArgument(0).TryRead<LuaTable>(out var tbl))
            {
                return new(ctx.Return(LuaValue.Nil));
            }

            int nextIdx = (int)ctx.GetArgument<double>(1) + 1;
            if (nextIdx > tbl.ArrayLength)
            {
                return new(ctx.Return(LuaValue.Nil));
            }

            return new(ctx.Return(nextIdx, tbl[nextIdx]));
        });

        var emptyIterFn = new LuaFunction((ctx, _) => new(ctx.Return(LuaValue.Nil)));

        _state.Environment["__era_iter"] = new LuaFunction((ctx, _) =>
        {
            var collection = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            if (collection.TryRead<LuaTable>(out var tbl))
            {
                return new(ctx.Return(tableIterFn, tbl, 0));
            }

            return new(ctx.Return(emptyIterFn, LuaValue.Nil, 0));
        });

        // .length 通用求长
        _state.Environment["__era_len"] = new LuaFunction((ctx, _) =>
        {
            var val = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            if (val.TryRead<string>(out var s))
            {
                return new(ctx.Return(EraCoreStdLib.CountRunes(s)));
            }

            if (val.TryRead<LuaTable>(out var tbl))
            {
                return new(ctx.Return(tbl.ArrayLength));
            }

            return new(ctx.Return(0));
        });

        // 模板字符串 / 字符串拼接格式化
        _state.Environment["__era_str"] = new LuaFunction((ctx, _) =>
        {
            var val = ctx.ArgumentCount > 0 ? ctx.GetArgument(0) : LuaValue.Nil;
            return new(ctx.Return(FormatLuaValue(val)));
        });

        // 数组集合方法（全部支持异步回调！）
        _state.Environment["__era_push"] = new LuaFunction((ctx, _) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var item = ctx.GetArgument(1);
            int next = arr.ArrayLength + 1;
            arr[next] = item;
            return new(ctx.Return(next));
        });

        _state.Environment["__era_filter"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var fn = ctx.GetArgument<LuaFunction>(1);
            var result = new LuaTable();
            int len = arr.ArrayLength;
            int outIdx = 1;

            for (int i = 1; i <= len; i++)
            {
                var item = arr[i];
                var res = await ctx.State.CallAsync(fn, [item, i - 1], ct);
                if (res.Length > 0 && res[0].ToBoolean())
                {
                    result[outIdx++] = item;
                }
            }

            return ctx.Return(result);
        });

        _state.Environment["__era_map"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var fn = ctx.GetArgument<LuaFunction>(1);
            var result = new LuaTable();
            int len = arr.ArrayLength;

            for (int i = 1; i <= len; i++)
            {
                var res = await ctx.State.CallAsync(fn, [arr[i], i - 1], ct);
                result[i] = res.Length > 0 ? res[0] : LuaValue.Nil;
            }

            return ctx.Return(result);
        });

        _state.Environment["__era_find"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var fn = ctx.GetArgument<LuaFunction>(1);
            int len = arr.ArrayLength;

            for (int i = 1; i <= len; i++)
            {
                var item = arr[i];
                var res = await ctx.State.CallAsync(fn, [item, i - 1], ct);
                if (res.Length > 0 && res[0].ToBoolean())
                {
                    return ctx.Return(item);
                }
            }

            return ctx.Return(LuaValue.Nil);
        });

        _state.Environment["__era_some"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var fn = ctx.GetArgument<LuaFunction>(1);
            int len = arr.ArrayLength;

            for (int i = 1; i <= len; i++)
            {
                var res = await ctx.State.CallAsync(fn, [arr[i], i - 1], ct);
                if (res.Length > 0 && res[0].ToBoolean())
                {
                    return ctx.Return(true);
                }
            }

            return ctx.Return(false);
        });

        _state.Environment["__era_every"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var fn = ctx.GetArgument<LuaFunction>(1);
            int len = arr.ArrayLength;

            for (int i = 1; i <= len; i++)
            {
                var res = await ctx.State.CallAsync(fn, [arr[i], i - 1], ct);
                if (res.Length == 0 || !res[0].ToBoolean())
                {
                    return ctx.Return(false);
                }
            }

            return ctx.Return(true);
        });

        _state.Environment["__era_count"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            int len = arr.ArrayLength;
            if (!ctx.HasArgument(1))
            {
                return ctx.Return(len);
            }

            var fn = ctx.GetArgument<LuaFunction>(1);
            int count = 0;
            for (int i = 1; i <= len; i++)
            {
                var res = await ctx.State.CallAsync(fn, [arr[i], i - 1], ct);
                if (res.Length > 0 && res[0].ToBoolean())
                {
                    count++;
                }
            }

            return ctx.Return(count);
        });

        _state.Environment["__era_sort_by"] = new LuaFunction(async (ctx, ct) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            var keyFn = ctx.GetArgument<LuaFunction>(1);
            int len = arr.ArrayLength;

            var items = new List<(LuaValue Value, LuaValue Key, int OriginalIndex)>(len);
            for (int i = 1; i <= len; i++)
            {
                var item = arr[i];
                var res = await ctx.State.CallAsync(keyFn, [item], ct);
                items.Add((item, res.Length > 0 ? res[0] : LuaValue.Nil, i));
            }

            items.Sort((a, b) =>
            {
                int cmp = CompareLuaValues(a.Key, b.Key);
                return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
            });

            var result = new LuaTable();
            for (int i = 0; i < items.Count; i++)
            {
                result[i + 1] = items[i].Value;
            }

            return ctx.Return(result);
        });

        _state.Environment["__era_take"] = new LuaFunction((ctx, _) =>
        {
            var arr = ctx.GetArgument<LuaTable>(0);
            int n = Math.Max(0, (int)ctx.GetArgument<double>(1));
            int count = Math.Min(n, arr.ArrayLength);
            var result = new LuaTable();
            for (int i = 1; i <= count; i++)
            {
                result[i] = arr[i];
            }

            return new(ctx.Return(result));
        });

        // 角色表情直呼：dmg.smile("...", opts) -> __era_say(dmg, "smile", "...", opts)
        _state.Environment["__era_say"] = new LuaFunction(async (ctx, ct) =>
        {
            var speaker = ctx.GetArgument(0);
            string expr = ctx.GetArgument<string>(1);
            string text = ctx.HasArgument(2) ? FormatLuaValue(ctx.GetArgument(2)) : string.Empty;
            LuaTable? opts = ctx.HasArgument(3) && ctx.GetArgument(3).TryRead<LuaTable>(out var o) ? o : null;

            var req = new EraSayRequest(speaker, expr, text, opts);
            SayHistory.Add(req);
            if (_sayHandler is not null)
            {
                await _sayHandler(req, ct);
            }

            return ctx.Return();
        });

        // C# 风格特性钩子注册
        _state.Environment["__era_register_hook"] = new LuaFunction((ctx, _) =>
        {
            string attrName = ctx.GetArgument<string>(0);
            string funcName = ctx.GetArgument<string>(1);
            LuaTable? argsTable = ctx.HasArgument(2) && ctx.GetArgument(2).TryRead<LuaTable>(out var t) ? t : null;
            var handler = ctx.GetArgument<LuaFunction>(3);

            Hooks.Register(attrName, funcName, argsTable, handler);
            return new(ctx.Return());
        });

        // 声明式配置注册
        _state.Environment["__era_register_config"] = new LuaFunction((ctx, _) =>
        {
            string kind = ctx.GetArgument<string>(0);
            string? key = ctx.HasArgument(1) ? ctx.GetArgument<string>(1) : null;
            var data = ctx.GetArgument<LuaTable>(2);

            Configs.Register(kind, key, data);
            return new(ctx.Return());
        });

        // 模块导入（带缓存）
        _state.Environment["__era_import"] = new LuaFunction(async (ctx, ct) =>
        {
            string modulePath = ctx.GetArgument<string>(0);
            if (_moduleCache.TryGetValue(modulePath, out var cached))
            {
                return ctx.Return(cached);
            }

            if (_moduleResolver is null)
            {
                throw new InvalidOperationException($"无法解析模块 '{modulePath}'：未配置 ModuleResolver。");
            }

            string? source = _moduleResolver(modulePath);
            if (source is null)
            {
                throw new FileNotFoundException($"找不到 EraScript 模块 '{modulePath}'。");
            }

            var (_, results) = await ExecuteAsync(source, modulePath, throwOnCompileErrors: true, ct);
            var exported = results.Length > 0 ? results[0] : new LuaTable();
            _moduleCache[modulePath] = exported;
            return ctx.Return(exported);
        });

        // 脚本包含
        _state.Environment["__era_include"] = new LuaFunction(async (ctx, ct) =>
        {
            string path = ctx.GetArgument<string>(0);
            if (_moduleResolver is null)
            {
                throw new InvalidOperationException($"无法解析 include '{path}'：未配置 ModuleResolver。");
            }

            string? source = _moduleResolver(path);
            if (source is null)
            {
                throw new FileNotFoundException($"找不到 EraScript 文件 '{path}'。");
            }

            await ExecuteAsync(source, path, throwOnCompileErrors: true, ct);
            return ctx.Return();
        });
    }

    private static string FormatLuaValue(LuaValue val) => val.Type switch
    {
        LuaValueType.Nil => "nil",
        LuaValueType.Boolean => val.Read<bool>() ? "true" : "false",
        LuaValueType.String => val.Read<string>(),
        LuaValueType.Number => FormatNumber(val.Read<double>()),
        _ => val.ToString(),
    };

    private static string FormatNumber(double d)
    {
        if (!double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && Math.Abs(d) < 1e15)
        {
            return ((long)d).ToString(CultureInfo.InvariantCulture);
        }

        return d.ToString("G", CultureInfo.InvariantCulture);
    }

    private static int CompareLuaValues(LuaValue a, LuaValue b)
    {
        if (a.TryRead<double>(out var da) && b.TryRead<double>(out var db))
        {
            return da.CompareTo(db);
        }

        if (a.TryRead<string>(out var sa) && b.TryRead<string>(out var sb))
        {
            return string.CompareOrdinal(sa, sb);
        }

        return string.CompareOrdinal(FormatLuaValue(a), FormatLuaValue(b));
    }

    public void Dispose()
    {
        _state.Dispose();
    }
}
