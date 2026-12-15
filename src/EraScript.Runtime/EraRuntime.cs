using System.Globalization;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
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
    private readonly Stack<string> _executingFileStack = new();
    private EraBuildDslGlobals? _buildDsl;
    private IEraFileSystem? _fileSystem;
    private (Packaging.EraBundle Bundle, string From)? _loadingEntry;
    private Func<string, string?>? _moduleResolver;
    private Func<EraSayRequest, CancellationToken, ValueTask>? _sayHandler;

    public LuaState State => _state;

    /// <summary>与 State 共用同一裸机和生命周期，供跨后端组件的 InstallToBackend 使用。</summary>
    public IEraLuaBackend Backend { get; }
    public EraStoryState StoryState { get; }
    public EraCompiler Compiler => _compiler;
    public IEraFileSystem? FileSystem => _fileSystem;
    public EraHookRegistry Hooks { get; } = new();
    public EraEventFilter EventFilter => Hooks.EventFilter;
    public EraConfigRegistry Configs { get; } = new();
    public List<EraSayRequest> SayHistory { get; } = [];

    /// <summary>按事件标识分发。过滤或已消耗的候选会让位给同一事件的下一个段落。</summary>
    public ValueTask<int> InvokeEventAsync(string eventId, LuaValue[]? args = null,
        bool stopOnHandled = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        return Hooks.InvokeAsync(State, "Event", args, entry => entry.EventId == eventId, stopOnHandled, ct);
    }

    public EraRuntime(HostTypeCatalog? catalog = null)
    {
        // 裸机沙箱：不调用 OpenStandardLibraries()，彻底零 Lua 标准库暴露！
        var backend = new LuaCSharpBackend();
        Backend = backend;
        StoryState = new EraStoryState(backend);
        _state = backend.State;
        _compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        InstallRuntimeIntrinsics();
        EventFilter.Install(backend);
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
    /// 按需启用编译工作台元编程模块：同时提供命令式 <c>Workspace.*</c> 与 Xmake 风格声明式全局 DSL
    /// （<c>set_project</c>/<c>target</c>/<c>option</c>/<c>rule</c>/<c>add_files</c>/<c>remove_files</c>/<c>add_rules</c>/<c>on_file_parsed</c>/<c>build_all</c> 等）。
    /// </summary>
    public EraRuntime UseWorkspace(
        string? baseDirectory = null,
        IReadOnlyDictionary<string, object?>? optionOverrides = null)
    {
        var mod = new EraWorkspaceModule(_state, baseDirectory);
        mod.InstallToLua(_state);
        EraWorkspaceModule.RegisterToCatalog(_compiler.Catalog);

        var dsl = new EraBuildDslGlobals(
            _state,
            baseDirectory,
            optionOverrides,
            scriptRunner: async (src, path, ct) =>
            {
                await ExecuteAsync(src, path, throwOnCompileErrors: true, ct);
            });
        dsl.InstallToLua(_state);
        EraBuildDslGlobals.InstallConstantsToLua(_state);
        EraBuildDslGlobals.RegisterToCatalog(_compiler.Catalog);
        EraBuildDslGlobals.RegisterConstantsToCatalog(_compiler.Catalog);
        _buildDsl = dsl;
        return this;
    }

    /// <summary>
    /// 执行磁盘上的 Xmake 风格 <c>build.ers</c> 构建脚本：
    /// 若脚本为纯声明式（未在末尾手动写 <c>return build_all()</c> / 汇总报表模板），自动调用 <c>build_all()</c> 并返回完整结构化构建报告！
    /// 若脚本已显式返回报表对象，则兼容直接返回其结果。
    /// </summary>
    public async ValueTask<(EraCompileResult CompileResult, LuaTable Report)> RunBuildScriptAsync(
        string buildScriptPath,
        string? outputDirectory = null,
        IReadOnlyDictionary<string, object?>? optionOverrides = null,
        CancellationToken ct = default)
    {
        string fullPath = Path.GetFullPath(buildScriptPath);
        if (_buildDsl is null)
        {
            UseWorkspace(Path.GetDirectoryName(fullPath), optionOverrides);
        }

        string source = await File.ReadAllTextAsync(fullPath, ct);
        return await RunBuildSourceAsync(source, Path.GetFileName(fullPath), outputDirectory, ct);
    }

    /// <summary>
    /// 执行内存中的 Xmake 风格 <c>build.ers</c> 构建脚本，未显式返回报告时自动执行 <c>build_all()</c>。
    /// </summary>
    public async ValueTask<(EraCompileResult CompileResult, LuaTable Report)> RunBuildSourceAsync(
        string buildSource,
        string filePath = "build.ers",
        string? outputDirectory = null,
        CancellationToken ct = default)
    {
        if (_buildDsl is null)
        {
            UseWorkspace(Environment.CurrentDirectory);
        }

        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            SetGlobal("OUTPUT_DIR", outputDirectory);
        }

        var (compiled, results) = await ExecuteAsync(buildSource, filePath, throwOnCompileErrors: true, ct);
        if (results.Length > 0 && results[0].TryRead<LuaTable>(out var explicitReport) &&
            explicitReport["success"].Type != LuaValueType.Nil)
        {
            return (compiled, explicitReport);
        }

        var autoReport = await _buildDsl!.BuildAllAsync(ct);
        return (compiled, autoReport);
    }

    /// <summary>
    /// 绑定沙箱虚拟文件系统（<see cref="IEraFileSystem"/>）：
    /// 启用后，运行期所有 <c>import</c>/<c>include</c> 与编译期路径校验均严格限制在虚拟文件系统及显式挂载的外部模块（<c>@alias/...</c>）范围内，
    /// 任何路径穿越（<c>../</c> 逃逸）、绝对 OS 路径或符号链接逃逸均直接触发 <see cref="EraSecurityException"/>（<c>ERA226</c>）。
    /// </summary>
    public EraRuntime UseFileSystem(IEraFileSystem fileSystem)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        return this;
    }

    /// <summary>
    /// 将指定物理目录作为只读沙箱工作区根目录绑定到运行时，并可选通过回调挂载外部只读模块（如 <c>vfs.MountExternalDirectory("shared", dir)</c>）。
    /// </summary>
    public EraRuntime UseWorkspaceDirectory(
        string workspaceRoot,
        Action<EraVirtualFileSystem>? configure = null,
        EraFileSystemOptions? options = null)
    {
        var vfs = EraVirtualFileSystem.CreateSandboxedDirectory(workspaceRoot, readOnly: true, options);
        configure?.Invoke(vfs);
        _fileSystem = vfs;
        return this;
    }

    /// <summary>
    /// 通过已绑定的沙箱虚拟文件系统读取并执行指定虚拟路径脚本（自动校验工作区边界与文件大小上限）。
    /// </summary>
    public async ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> ExecuteFileAsync(
        string virtualPath,
        bool throwOnCompileErrors = true,
        CancellationToken ct = default,
        bool strictFileSeparation = false)
    {
        if (_fileSystem is null)
        {
            throw new InvalidOperationException("ExecuteFileAsync 需要先调用 UseFileSystem(...) 或 UseWorkspaceDirectory(...) 绑定虚拟文件系统。");
        }

        string normalized = _fileSystem.NormalizePath(virtualPath);
        string source = await _fileSystem.ReadAllTextAsync(normalized, ct);
        return await ExecuteAsync(source, normalized, throwOnCompileErrors, ct, strictFileSeparation);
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
    /// 预注册已由 <see cref="EraScript.Workspace.EraWorkspace"/> 编译好的模块导出表，
    /// 使运行期 <c>import { ... } from "path"</c> 直接命中编译缓存（无需二次重编，且完整保留跨文件 <c>partial</c> 与源代码生成器产物）。
    /// </summary>
    public EraRuntime RegisterModule(string modulePath, LuaValue exports)
    {
        _moduleCache[modulePath] = exports;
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

    private EraFlowController? _flow;

    public EraFlowController? Flow => _flow;

    /// <summary>
    /// 启用一等交互挂起与阶段切换原语（向脚本暴露强类型 <c>Flow.suspend</c> / <c>Flow.transition</c> / <c>Flow.current_stage</c>）。
    /// </summary>
    public EraRuntime UseFlow(EraFlowController? controller = null)
    {
        _flow = controller ?? new EraFlowController();
        var flowTbl = new LuaTable();
        flowTbl["suspend"] = new LuaFunction(async (ctx, ct) =>
        {
            string kind = ctx.HasArgument(0) ? FormatLuaValue(ctx.GetArgument(0)) : "input";
            string prompt = ctx.HasArgument(1) && ctx.GetArgument(1).Type != LuaValueType.Nil
                ? FormatLuaValue(ctx.GetArgument(1))
                : "";
            var choices = new List<string>();
            if (ctx.HasArgument(2) && ctx.GetArgument(2).TryRead<LuaTable>(out var choiceTbl))
            {
                int len = choiceTbl.ArrayLength;
                for (int i = 1; i <= len; i++)
                {
                    choices.Add(FormatLuaValue(choiceTbl[i]));
                }
            }

            var req = new EraInteractionRequest(kind, prompt, choices);
            var resp = await _flow.SuspendAsync(req, ct);
            return ctx.Return(resp.Value);
        });

        flowTbl["transition"] = new LuaFunction((ctx, _) =>
        {
            string stage = ctx.HasArgument(0) ? FormatLuaValue(ctx.GetArgument(0)) : "";
            object? payload = null;
            if (ctx.HasArgument(1) && ctx.GetArgument(1).Type != LuaValueType.Nil)
            {
                var arg = ctx.GetArgument(1);
                payload = arg.Type switch
                {
                    LuaValueType.String => arg.Read<string>(),
                    LuaValueType.Boolean => arg.Read<bool>(),
                    LuaValueType.Number => arg.Read<double>(),
                    LuaValueType.Table => arg.Read<LuaTable>(),
                    _ => arg.ToString(),
                };
            }
            _flow.RequestTransition(stage, payload);
            return new(ctx.Return());
        });

        flowTbl["current_stage"] = new LuaFunction((ctx, _) =>
            new(ctx.Return(_flow.CurrentStage)));

        _state.Environment["Flow"] = flowTbl;
        EraFlowController.RegisterFlowCatalog(_compiler.Catalog);
        return this;
    }

    /// <summary>
    /// 启动受控阶段状态机循环（配合脚本侧 <c>Flow.transition(nextStage)</c> 使用）。
    /// </summary>
    public ValueTask<IReadOnlyList<string>> RunStageLoopAsync(
        string initialStage,
        Func<string, object?, CancellationToken, ValueTask<bool>> stageExecutor,
        object? initialPayload = null,
        int maxTransitions = 10_000,
        CancellationToken ct = default)
    {
        if (_flow is null) UseFlow();
        return _flow!.RunStageLoopAsync(initialStage, stageExecutor, initialPayload, maxTransitions, ct);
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
    /// 配置编译器提示与非阻塞告警开关（如关闭 <c>ERA401</c> Lua 兼容写法提示、<c>ERA214</c> 属性拼写提示等）。
    /// </summary>
    public EraRuntime ConfigureDiagnostics(Action<EraDiagnosticOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_compiler.DiagnosticOptions);
        return this;
    }

    /// <summary>
    /// 快速关闭非阻塞提示：不传参时一键关闭全部非阻塞提示（Info/Lua 兼容/拼写/本地化提示）；传入诊断码时仅屏蔽指定代码（Error 始终保留）。
    /// </summary>
    public EraRuntime SuppressHints(params string[] codes)
    {
        EraRuntimeHelpers.SuppressHints(_compiler, codes);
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
        EraRuntimeHelpers.RegisterCharacterTypeIfMissing(_compiler.Catalog, name);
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
        CancellationToken ct = default) =>
        ExecuteAsync(configSource, EraRuntimeHelpers.EnsureExtension(filePath, ".erc"), throwOnCompileErrors, ct);

    /// <summary>
    /// 加载并执行一份角色口上文件（强制按 <c>.erk</c> 边界校验），自动将特性钩子注册至 <see cref="Hooks"/>。
    /// </summary>
    public ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> LoadKojoAsync(
        string kojoSource,
        string filePath = "<kojo>.erk",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default) =>
        ExecuteAsync(kojoSource, EraRuntimeHelpers.EnsureExtension(filePath, ".erk"), throwOnCompileErrors, ct);

    /// <summary>
    /// 编译并执行一段 EraScript 源码（自动按后缀识别 <c>.erc</c> 角色配置 / <c>.erk</c> 口上 / <c>.ers</c> 通用脚本）。
    /// 若编译期存在错误且 <paramref name="throwOnCompileErrors"/> 为真，抛出 <see cref="EraCompilationException"/>；
    /// 若运行期报错，自动通过 <see cref="EraSourceMap"/> 将报错行号还原为原始源文件行号。
    /// </summary>
    public ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> ExecuteAsync(
        string eraSource,
        string filePath = "<eval>.ers",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default,
        bool strictFileSeparation = false)
        => ExecuteSourceAsync(eraSource, filePath, throwOnCompileErrors, ct, strictFileSeparation, importing: false);

    private async ValueTask<(EraCompileResult CompileResult, LuaValue[] ReturnValues)> ExecuteSourceAsync(
        string eraSource, string filePath, bool throwOnCompileErrors, CancellationToken ct,
        bool strictFileSeparation, bool importing)
    {
        var compiled = _compiler.Compile(
            eraSource,
            filePath,
            emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua52, emitSandboxGuard: _sandboxGuard.IsEnabled),
            fragmentResolver: _moduleResolver,
            strictFileSeparation: strictFileSeparation,
            fileSystem: _fileSystem,
            enforceWorkspaceBoundary: _fileSystem is not null);
        if (importing && compiled.FileKind == EraScript.Ast.EraFileKind.Kojo && compiled.Ast is not { IsFragmentLibrary: true })
            throw new InvalidOperationException($"只能导入独立的 @FRAGMENT 库：{filePath}");
        if (!compiled.Success)
        {
            if (throwOnCompileErrors)
            {
                throw new EraCompilationException(compiled.Diagnostics);
            }

            return (compiled, []);
        }

        var results = await ExecuteCompiledAsync(compiled, filePath, ct);
        return (compiled, results);
    }

    /// <summary>
    /// 执行已由 <see cref="EraScript.Workspace.EraWorkspace"/> 预编译好的 <see cref="EraCompileResult"/>：
    /// 自动登记 SourceMap、压入当前虚拟文件路径栈（保障相对 <c>import</c> 解析），并套用沙箱限流与异常映射。
    /// </summary>
    public async ValueTask<LuaValue[]> ExecuteCompiledAsync(
        EraCompileResult compiled,
        string filePath = "<compiled>.ers",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        if (!compiled.Success)
        {
            throw new EraCompilationException(compiled.Diagnostics);
        }

        if (compiled.SourceMap is not null)
        {
            _sourceMaps[filePath] = compiled.SourceMap;
        }

        _sandboxGuard.BeginExecution(filePath, ct);
        _executingFileStack.Push(filePath);

        try
        {
            return await _state.DoStringAsync(compiled.LuaCode, chunkName: filePath, ct);
        }
        catch (EraStageTransitionException)
        {
            throw;
        }
        catch (Exception ex) when (_flow?.TryConsumeTransition(ex) is { } transition)
        {
            throw new EraStageTransitionException(transition);
        }
        catch (EraSandboxLimitException)
        {
            throw;
        }
        catch (EraSecurityException)
        {
            throw;
        }
        catch (Exception ex) when (ex.InnerException is EraSecurityException secEx)
        {
            throw secEx;
        }
        catch (Exception ex) when (_sandboxGuard.LastViolation is { } violation)
        {
            throw new EraSandboxLimitException(violation.Kind, violation.SourceFile, violation.SourceLine, violation.StepsExecuted, violation.Message, ex);
        }
        catch (LuaRuntimeException ex)
        {
            throw RemapRuntimeException(filePath, ex);
        }
        finally
        {
            if (_executingFileStack.Count > 0) _executingFileStack.Pop();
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
        catch (EraStageTransitionException)
        {
            throw;
        }
        catch (Exception ex) when (_flow?.TryConsumeTransition(ex) is { } transition)
        {
            throw new EraStageTransitionException(transition);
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
        // LuaCSharpBackend 已安装最小安全原语。这里只安装 C# 宿主桥接原语（与 EraRuntimeBootstrap.HostBridgeIntrinsicNames 保持 1:1 单点真源对齐）
        _state.Environment["__era_tick"] = new LuaFunction((ctx, _) =>
        {
            int line = ctx.HasArgument(0) ? (int)ctx.GetArgument<double>(0) : 1;
            _sandboxGuard.Tick(line);
            return new(ctx.Return());
        });

        _state.Environment["__era_panic"] = new LuaFunction((ctx, _) =>
        {
            string msg = ctx.HasArgument(0) ? FormatLuaValue(ctx.GetArgument(0)) : "EraScript runtime panic";
            throw new InvalidOperationException(msg);
        });

        // .length 通用求长（UTF-8 Rune 安全）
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

        // 字符串子串包含测试（供 PureLuaIntrinsicsChunk 中的 __era_in 复用）
        _state.Environment["__era_str_contains"] = new LuaFunction((ctx, _) =>
        {
            string haystack = ctx.ArgumentCount > 0 ? FormatLuaValue(ctx.GetArgument(0)) : string.Empty;
            string needle = ctx.ArgumentCount > 1 ? FormatLuaValue(ctx.GetArgument(1)) : string.Empty;
            return new(ctx.Return(haystack.Contains(needle, StringComparison.Ordinal)));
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

            string? currentFile = _executingFileStack.Count > 0 ? _executingFileStack.Peek() : null;
            Hooks.Register(attrName, funcName, argsTable, handler, currentFile);
            return new(ctx.Return());
        });

        // 声明式配置注册（同步回填强类型配置表 Game / Flags / Items / Locations / Charas / Talents）
        _state.Environment["__era_register_config"] = new LuaFunction((ctx, _) =>
        {
            string kind = ctx.GetArgument<string>(0);
            string? key = ctx.HasArgument(1) && ctx.GetArgument(1).Type != LuaValueType.Nil
                ? ctx.GetArgument<string>(1)
                : null;
            var data = ctx.GetArgument<LuaTable>(2);

            Configs.Register(kind, key, data);
            HydrateTypedConfigGlobal(kind, key, data);
            return new(ctx.Return());
        });

        // 模块导入（带缓存 + 沙箱虚拟文件系统边界隔离）
        _state.Environment["__era_import"] = new LuaFunction(async (ctx, ct) =>
        {
            string modulePath = ctx.GetArgument<string>(0);
            if (_loadingEntry is { } entry && entry.Bundle.ResolveFragment(modulePath, entry.From) is { } library)
            {
                if (!_moduleCache.TryGetValue(library, out var fragments))
                    throw new InvalidDataException($"片段库 {library} 必须在 {entry.From} 之前加载。");
                return ctx.Return(fragments);
            }
            string? currentFile = _executingFileStack.Count > 0 ? _executingFileStack.Peek() : null;
            string cacheKey = modulePath;
            string? source;

            if (_fileSystem is not null)
            {
                string? resolved = _fileSystem.ResolveImportPath(modulePath, currentFile);
                if (resolved is null)
                {
                    if (_moduleCache.TryGetValue(modulePath, out var preCached))
                    {
                        return ctx.Return(preCached);
                    }

                    throw new FileNotFoundException($"虚拟文件系统找不到模块 '{modulePath}'。");
                }

                cacheKey = resolved;
                if (_moduleCache.TryGetValue(cacheKey, out var cachedVfs))
                {
                    return ctx.Return(cachedVfs);
                }

                source = await _fileSystem.ReadAllTextAsync(resolved, ct);
            }
            else
            {
                if (_moduleCache.TryGetValue(modulePath, out var cached))
                {
                    return ctx.Return(cached);
                }

                if (_moduleResolver is null)
                {
                    throw new InvalidOperationException($"无法解析模块 '{modulePath}'：未配置 FileSystem 或 ModuleResolver。");
                }

                source = _moduleResolver(modulePath);
                if (source is null)
                {
                    throw new FileNotFoundException($"找不到 EraScript 模块 '{modulePath}'。");
                }
            }

            LuaValue exported;
            if (cacheKey.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            {
                var rawLuaResults = await _state.DoStringAsync(source, chunkName: cacheKey, ct);
                exported = rawLuaResults.Length > 0 ? rawLuaResults[0] : new LuaTable();
            }
            else
            {
                var (_, results) = await ExecuteSourceAsync(source, cacheKey, true, ct, strictFileSeparation: false, importing: true);
                exported = results.Length > 0 ? results[0] : new LuaTable();
            }

            _moduleCache[cacheKey] = exported;
            return ctx.Return(exported);
        });

        // 脚本包含（同步接入虚拟文件系统沙箱隔离）
        _state.Environment["__era_include"] = new LuaFunction(async (ctx, ct) =>
        {
            string path = ctx.GetArgument<string>(0);
            string? currentFile = _executingFileStack.Count > 0 ? _executingFileStack.Peek() : null;
            string effectivePath = path;
            string? source;

            if (_fileSystem is not null)
            {
                string? resolved = _fileSystem.ResolveImportPath(path, currentFile);
                if (resolved is null)
                {
                    throw new FileNotFoundException($"虚拟文件系统找不到 include 文件 '{path}'。");
                }

                effectivePath = resolved;
                source = await _fileSystem.ReadAllTextAsync(resolved, ct);
            }
            else
            {
                if (_moduleResolver is null)
                {
                    throw new InvalidOperationException($"无法解析 include '{path}'：未配置 FileSystem 或 ModuleResolver。");
                }

                source = _moduleResolver(path);
                if (source is null)
                {
                    throw new FileNotFoundException($"找不到 EraScript 文件 '{path}'。");
                }
            }

            await ExecuteAsync(source, effectivePath, throwOnCompileErrors: true, ct);
            return ctx.Return();
        });

        // 3. 直接执行 EraRuntimeBootstrap 单源纯 Lua 原语脚本（彻底消除双份维护风险，同时在 LuaCSharp 中原生支持异步回调挂起）
        _state.DoStringAsync(EraRuntimeBootstrap.PureLuaIntrinsicsChunk, "<era_bootstrap>.lua")
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    private void HydrateTypedConfigGlobal(string kind, string? key, LuaTable data)
    {
        string kindLower = kind.ToLowerInvariant();
        if (kindLower == "game")
        {
            if (!string.IsNullOrWhiteSpace(key) && data["id"].Type == LuaValueType.Nil)
            {
                data["id"] = key;
            }

            if (_state.Environment["Game"].TryRead<LuaTable>(out var existing))
            {
                foreach (var kv in data)
                {
                    existing[kv.Key] = kv.Value;
                }
            }
            else
            {
                _state.Environment["Game"] = data;
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(key)) return;
        string? registryName = HostTypeCatalog.MapConfigKindToRegistryName(kindLower);
        if (registryName is null) return;

        if (!_state.Environment[registryName].TryRead<LuaTable>(out var reg))
        {
            reg = new LuaTable();
            _state.Environment[registryName] = reg;
        }

        reg[key] = data;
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

    /// <summary>当前运行时内置的一等协程挂起调度器（随 <see cref="Dispose"/> 自动安全取消全部挂起协程）。</summary>
    public EraCoroutineScheduler Coroutines { get; } = new();

    /// <summary>
    /// 零解析、零磁盘 IO 直接加载离线预编译 <see cref="Packaging.EraBundle"/>（完整保留 SourceMap 行号与标识符还原）。
    /// </summary>
    public async ValueTask LoadBundleAsync(Packaging.EraBundle bundle, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        foreach (var entry in bundle.Entries)
        {
            _sourceMaps[entry.VirtualPath] = entry.SourceMap;
            var previous = _loadingEntry;
            _loadingEntry = (bundle, entry.VirtualPath);
            _executingFileStack.Push(entry.VirtualPath);
            try
            {
                var retVals = await _state.DoStringAsync(entry.LuaCode, chunkName: entry.VirtualPath, ct);
                if (entry.IsFragmentLibrary && retVals.Length > 0)
                    _moduleCache[entry.VirtualPath] = retVals[0];
                if (entry.FileKind == Ast.EraFileKind.Script && retVals.Length > 0)
                {
                    _moduleCache[entry.VirtualPath] = retVals[0];
                    _moduleCache["./" + entry.VirtualPath] = retVals[0];
                    _moduleCache["./" + Path.GetFileName(entry.VirtualPath)] = retVals[0];
                }
            }
            catch (LuaRuntimeException ex)
            {
                throw RemapRuntimeException(entry.VirtualPath, ex);
            }
            finally
            {
                _loadingEntry = previous;
                if (_executingFileStack.Count > 0) _executingFileStack.Pop();
            }
        }
    }

    public void Dispose()
    {
        Coroutines.Dispose();
        Backend.Dispose();
    }
}
