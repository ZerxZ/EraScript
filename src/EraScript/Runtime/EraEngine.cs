using System.Globalization;
using System.Text;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Semantics;

namespace EraScript.Runtime.Abstractions;

public sealed record EraEngineSayRecord(object? Speaker, string Expression, string Text, object? Options);

public sealed record EraEngineConfigRecord(string Kind, string? Key, object Data);

public sealed class EraEngineHookRecord : IRuntimeHook
{
    public required string AttributeName { get; init; }
    public required string FunctionName { get; init; }
    public required int Priority { get; init; }
    public required bool Once { get; init; }
    public required object Handler { get; init; }
    public string? EventId { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? SourceFile { get; init; }
    public bool HasFired { get; internal set; }
    void IRuntimeHook.MarkFired() => HasFired = true;
}

public sealed class EraEngineCompilationException(IReadOnlyList<EraDiagnostic> diagnostics)
    : Exception("EraScript 编译失败:\n" + string.Join("\n", diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)))
{
    public IReadOnlyList<EraDiagnostic> Diagnostics { get; } = diagnostics;
}

public sealed class EraEngineRuntimeException(string sourceFile, string mappedMessage, string rawLuaMessage, Exception? inner = null)
    : Exception(mappedMessage, inner)
{
    public string SourceFile { get; } = sourceFile;
    public string RawLuaMessage { get; } = rawLuaMessage;
}

/// <summary>
/// 后端无关的 EraScript 通用脚本引擎：
/// 可挂载任意实现 <see cref="IEraLuaBackend"/> 的 Lua 虚拟机（LuaCSharp / NLua Lua 5.4 / MoonSharp / 自定义 VM），
/// 自动按后端目标标准（<see cref="IEraLuaBackend.TargetLua"/>）编译、安装纯 C# Opt-In CoreStd、管理钩子与配置表并还原 SourceMap 错误。
/// </summary>
public sealed class EraEngine : IDisposable
{
    private readonly IEraLuaBackend _backend;
    private readonly EraCompiler _compiler;
    private readonly RuntimeExecution<object?> _execution;
    private readonly RuntimeModules<object?> _modules;
    private readonly HookDispatcher<EraEngineHookRecord> _hooks = new();
    private readonly List<EraEngineConfigRecord> _configs = [];
    private readonly Dictionary<string, object> _configRegistries = new(StringComparer.Ordinal);
    private Func<EraEngineSayRecord, CancellationToken, ValueTask>? _sayHandler;
    private bool _bootstrapped;

    public IEraLuaBackend Backend => _backend;
    public EraStoryState StoryState { get; }
    public EraEventFilter EventFilter => _hooks.EventFilter;
    public EraCompiler Compiler => _compiler;
    public LuaTarget TargetLua { get => _modules.Target; set => _modules.Target = value; }
    public List<EraEngineSayRecord> SayHistory { get; } = [];
    public IReadOnlyList<EraEngineConfigRecord> Configs => _configs;

    public EraEngine(IEraLuaBackend backend, HostTypeCatalog? catalog = null)
    {
        _backend = backend;
        _execution = new(backend, backend.ExecuteLuaAsync,
            static (file, message, raw, ex) => new EraEngineRuntimeException(file, message, raw, ex));
        StoryState = new EraStoryState(backend);
        _compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        _modules = new(_execution, _compiler, () => backend.CreateTable(),
            static diagnostics => new EraEngineCompilationException(diagnostics)) { Target = backend.TargetLua };
        InstallHostBridgeFunctions();
        EventFilter.Install(backend);
    }

    /// <summary>
    /// 创建纯独立脚本模式通用引擎（<c>.ers</c> 作为独立带类型 Lua 超集，支持任意 <see cref="IEraLuaBackend"/>）。
    /// </summary>
    public static EraEngine CreateStandalone(IEraLuaBackend backend, bool useCoreStd = true, int? rngSeed = null)
    {
        var engine = new EraEngine(backend, HostTypeCatalog.CreateStandalone());
        if (useCoreStd) engine.UseCoreStd(rngSeed);
        return engine;
    }

    /// <summary>
    /// 按需启用纯 C# 核心标准库（<c>Math</c> / UTF-8 <c>Str</c> / 可设种子确定性 <c>Rng</c>），
    /// 与底层 Lua 虚拟机完全解耦。
    /// </summary>
    public EraEngine UseCoreStd(int? rngSeed = null)
    {
        var math = _backend.CreateTable();
        _backend.SetTableField(math, "clamp", WrapSync(args => Math.Clamp(ToDouble(args, 0), ToDouble(args, 1), ToDouble(args, 2))));
        _backend.SetTableField(math, "floor", WrapSync(args => (double)(int)Math.Floor(ToDouble(args, 0))));
        _backend.SetTableField(math, "ceil", WrapSync(args => (double)(int)Math.Ceiling(ToDouble(args, 0))));
        _backend.SetTableField(math, "round", WrapSync(args => (double)(int)Math.Round(ToDouble(args, 0), MidpointRounding.AwayFromZero)));
        _backend.SetTableField(math, "abs", WrapSync(args => Math.Abs(ToDouble(args, 0))));
        _backend.SetTableField(math, "min", WrapSync(args => Math.Min(ToDouble(args, 0), ToDouble(args, 1))));
        _backend.SetTableField(math, "max", WrapSync(args => Math.Max(ToDouble(args, 0), ToDouble(args, 1))));
        _backend.SetTableField(math, "lerp", WrapSync(args =>
        {
            double a = ToDouble(args, 0), b = ToDouble(args, 1), t = ToDouble(args, 2);
            return a + (b - a) * t;
        }));
        _backend.SetGlobal("Math", math);

        var str = _backend.CreateTable();
        _backend.SetTableField(str, "len", WrapSync(args => (double)CountRunes(ToStr(args, 0))));
        _backend.SetTableField(str, "sub", WrapSync(args =>
        {
            string s = ToStr(args, 0);
            int start = (int)ToDouble(args, 1);
            int? len = args.Length > 2 && args[2] is not null ? (int)ToDouble(args, 2) : null;
            var runes = s.EnumerateRunes().ToArray();
            if (start < 0) start = Math.Max(0, runes.Length + start);
            if (start >= runes.Length) return string.Empty;
            int take = len.HasValue ? Math.Clamp(len.Value, 0, runes.Length - start) : runes.Length - start;
            var sb = new StringBuilder(take);
            for (int i = 0; i < take; i++) sb.Append(runes[start + i]);
            return sb.ToString();
        }));
        _backend.SetTableField(str, "contains", WrapSync(args => ToStr(args, 0).Contains(ToStr(args, 1), StringComparison.Ordinal)));
        _backend.SetTableField(str, "upper", WrapSync(args => ToStr(args, 0).ToUpperInvariant()));
        _backend.SetTableField(str, "lower", WrapSync(args => ToStr(args, 0).ToLowerInvariant()));
        _backend.SetTableField(str, "trim", WrapSync(args => ToStr(args, 0).Trim()));
        _backend.SetGlobal("Str", str);

        var random = rngSeed.HasValue ? new Random(rngSeed.Value) : new Random();
        var rng = _backend.CreateTable();
        _backend.SetTableField(rng, "next_int", WrapSync(args => (double)random.Next((int)ToDouble(args, 0), (int)ToDouble(args, 1))));
        _backend.SetTableField(rng, "chance", WrapSync(args => random.NextDouble() < ToDouble(args, 0)));
        _backend.SetTableField(rng, "pick", WrapSync(args =>
        {
            if (args.Length == 0 || args[0] is null) return null;
            var list = _backend.ReadArray(args[0]!);
            return list.Count == 0 ? null : list[random.Next(0, list.Count)];
        }));
        _backend.SetGlobal("Rng", rng);

        RegisterCoreStdCatalog(_compiler.Catalog);
        return this;
    }

    /// <summary>
    /// 配置编译器提示与非阻塞告警开关（如关闭 <c>ERA401</c> Lua 兼容写法提示、<c>ERA214</c> 属性拼写提示等）。
    /// </summary>
    public EraFlowController? Flow => _execution.Flow;

    /// <summary>
    /// 启用后端无关的一等交互挂起与阶段切换原语（暴露强类型 <c>Flow.suspend</c> / <c>Flow.transition</c> / <c>Flow.current_stage</c>）。
    /// </summary>
    public EraEngine UseFlow(EraFlowController? controller = null)
    {
        _execution.Flow = controller ?? new EraFlowController();
        var flowTbl = _backend.CreateTable();
        _backend.SetTableField(flowTbl, "suspend", (Func<object?[], CancellationToken, ValueTask<object?>>)(async (args, ct) =>
        {
            string kind = ToStr(args, 0);
            string prompt = args.Length > 1 && args[1] is not null ? ToStr(args, 1) : "";
            var choices = args.Length > 2 && args[2] is not null
                ? _backend.ReadArray(args[2]!).Select(FormatValue).ToArray()
                : Array.Empty<string>();
            var resp = await _execution.Flow.SuspendAsync(new EraInteractionRequest(kind, prompt, choices), ct);
            return resp.Value;
        }));
        _backend.SetTableField(flowTbl, "transition", WrapSync(args =>
        {
            string stage = ToStr(args, 0);
            object? payload = args.Length > 1 ? args[1] : null;
            _execution.Flow.RequestTransition(stage, payload);
            return null;
        }));
        _backend.SetTableField(flowTbl, "current_stage", WrapSync(_ => _execution.Flow.CurrentStage));
        _backend.SetGlobal("Flow", flowTbl);
        EraFlowController.RegisterFlowCatalog(_compiler.Catalog);
        return this;
    }

    public ValueTask<IReadOnlyList<string>> RunStageLoopAsync(
        string initialStage,
        Func<string, object?, CancellationToken, ValueTask<bool>> stageExecutor,
        object? initialPayload = null,
        int maxTransitions = 10_000,
        CancellationToken ct = default)
    {
        if (_execution.Flow is null) UseFlow();
        return _execution.Flow!.RunStageLoopAsync(initialStage, stageExecutor, initialPayload, maxTransitions, ct);
    }

    public EraEngine ConfigureDiagnostics(Action<EraDiagnosticOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_compiler.DiagnosticOptions);
        return this;
    }

    /// <summary>
    /// 快速关闭非阻塞提示：不传参时一键关闭全部非阻塞提示；传入诊断码时仅屏蔽指定代码（Error 始终保留）。
    /// </summary>
    public EraEngine SuppressHints(params string[] codes)
    {
        EraRuntimeHelpers.SuppressHints(_compiler, codes);
        return this;
    }

    /// <summary>编译时和运行时共用 VFS 的导入路径及访问边界。</summary>
    public EraEngine UseFileSystem(IEraFileSystem fileSystem)
    {
        _modules.FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        return this;
    }

    public EraEngine UseModuleResolver(Func<string, string?> resolver)
    {
        _modules.Resolver = resolver;
        return this;
    }

    /// <summary>登记当前后端执行模块后返回的原生导出，后续导入无需再执行初始化。</summary>
    public EraEngine RegisterModule(string modulePath, object? exports)
    {
        _modules.Register(modulePath, exports);
        return this;
    }

    /// <summary>移除指定模块及其包内别名的导出缓存。已捕获旧导出的调用方需要重新加载。</summary>
    public bool InvalidateModule(string modulePath) => _modules.Invalidate(modulePath);

    public EraEngine UseSayHandler(Func<EraEngineSayRecord, CancellationToken, ValueTask> handler)
    {
        _sayHandler = handler;
        return this;
    }

    /// <summary>
    /// 配置沙箱执行配额（最大步数预算与单次执行超时），在全部 Lua VM 后端上防止死循环与无限递归。
    /// </summary>
    public EraEngine UseSandboxLimits(EraSandboxLimits limits)
    {
        _execution.Sandbox.Configure(limits);
        return this;
    }

    public EraEngine SetGlobal(string name, object? value)
    {
        _backend.SetGlobal(name, value);
        return this;
    }

    public EraEngine SetCharacter(string name, object charaTable)
    {
        _backend.SetGlobal(name, charaTable);
        EraRuntimeHelpers.RegisterCharacterTypeIfMissing(_compiler.Catalog, name);
        return this;
    }

    public EraEngine RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback)
    {
        _backend.RegisterFunction(name, callback);
        return this;
    }

    public ValueTask<(EraCompileResult CompileResult, object?[] ReturnValues)> LoadConfigAsync(
        string configSource,
        string filePath = "<config>.erc",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default) =>
        ExecuteAsync(configSource, EraRuntimeHelpers.EnsureExtension(filePath, ".erc"), throwOnCompileErrors, ct);

    public ValueTask<(EraCompileResult CompileResult, object?[] ReturnValues)> LoadKojoAsync(
        string kojoSource,
        string filePath = "<kojo>.erk",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default) =>
        ExecuteAsync(kojoSource, EraRuntimeHelpers.EnsureExtension(filePath, ".erk"), throwOnCompileErrors, ct);

    public async ValueTask<(EraCompileResult CompileResult, object?[] ReturnValues)> ExecuteAsync(
        string eraSource,
        string filePath = "<eval>.ers",
        bool throwOnCompileErrors = true,
        CancellationToken ct = default,
        bool strictFileSeparation = false)
    {
        await EnsureBootstrappedAsync(ct);
        return await _modules.ExecuteSourceAsync(eraSource, filePath, ct, throwOnCompileErrors, strictFileSeparation);
    }

    /// <summary>执行与当前后端目标一致的工作台编译结果，保留虚拟路径和错误映射。</summary>
    public async ValueTask<object?[]> ExecuteCompiledAsync(
        EraCompileResult compiled, string filePath = "<compiled>.ers", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        if (!compiled.Success) throw new EraEngineCompilationException(compiled.Diagnostics);
        await EnsureBootstrappedAsync(ct);
        return await _execution.RunAsync(compiled.LuaCode, filePath, compiled.SourceMap, ct);
    }

    public IReadOnlyList<EraEngineHookRecord> GetHooks(string attributeName) => _hooks.GetHooks(attributeName);

    public IReadOnlyList<EraEngineHookRecord> GetEligibleHooks(string attributeName) => _hooks.GetEligibleHooks(attributeName);

    /// <summary>热重载时按源文件移除钩子，不影响同名事件的其他来源。</summary>
    public int UnregisterHooksBySourceFile(string sourceFile) => _hooks.UnregisterBySourceFile(sourceFile);

    /// <summary>按事件标识分发。过滤或已消耗的候选会让位给同一事件的下一个段落。</summary>
    public ValueTask<int> InvokeEventAsync(string eventId, object?[]? args = null,
        bool stopOnHandled = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        return DispatchHooksAsync("Event", entry => entry.EventId == eventId, args, stopOnHandled, ct);
    }

    public ValueTask<int> InvokeHooksAsync(
        string attributeName,
        object?[]? args = null,
        bool stopOnHandled = false,
        CancellationToken ct = default) =>
        DispatchHooksAsync(attributeName, null, args, stopOnHandled, ct);

    private ValueTask<int> DispatchHooksAsync(string attributeName, Func<EraEngineHookRecord, bool>? predicate,
        object?[]? args, bool stopOnHandled, CancellationToken ct)
    {
        var callArgs = args ?? [];
        return _hooks.DispatchAsync(attributeName, predicate, InvokeHandler, stopOnHandled, ct);

        async ValueTask<bool> InvokeHandler(EraEngineHookRecord entry, CancellationToken token)
        {
            var results = await _backend.CallAsync(entry.Handler, callArgs, token);
            return results.Length > 0 && results[0] is true;
        }
    }

    public EraEngineConfigRecord? FindConfig(string kind, string key) =>
        _configs.LastOrDefault(c => c.Kind == kind && c.Key == key);

    private async ValueTask EnsureBootstrappedAsync(CancellationToken ct)
    {
        if (_bootstrapped) return;
        await _backend.ExecuteLuaAsync(EraRuntimeBootstrap.PureLuaIntrinsicsChunk, "<era_bootstrap>.lua", ct);
        _bootstrapped = true;
    }

    private void InstallHostBridgeFunctions()
    {
        _backend.RegisterFunction("__era_tick", WrapSync(args =>
        {
            int line = args.Length > 0 && args[0] is not null ? (int)ToDouble(args, 0) : 1;
            _execution.Sandbox.Tick(line);
            return null;
        }));

        _backend.RegisterFunction("__era_str", WrapSync(args => FormatValue(args.Length > 0 ? args[0] : null)));

        _backend.RegisterFunction("__era_str_contains", WrapSync(args =>
            ToStr(args, 0).Contains(ToStr(args, 1), StringComparison.Ordinal)));

        _backend.RegisterFunction("__era_len", WrapSync(args =>
        {
            object? val = args.Length > 0 ? args[0] : null;
            if (val is string s) return (double)CountRunes(s);
            if (val is not null) return (double)_backend.ReadArray(val).Count;
            return 0.0;
        }));

        _backend.RegisterFunction("__era_panic", WrapSync(args =>
        {
            string msg = args.Length > 0 ? ToStr(args, 0) : "EraScript runtime panic";
            throw new InvalidOperationException(msg);
        }));

        _backend.RegisterFunction("__era_say", async (args, ct) =>
        {
            var req = new EraEngineSayRecord(
                args.Length > 0 ? args[0] : null,
                ToStr(args, 1),
                args.Length > 2 ? FormatValue(args[2]) : "",
                args.Length > 3 ? args[3] : null);
            SayHistory.Add(req);
            if (_sayHandler is not null) await _sayHandler(req, ct);
            return null;
        });

        _backend.RegisterFunction("__era_register_hook", WrapSync(args =>
        {
            string attrName = ToStr(args, 0);
            string fnName = ToStr(args, 1);
            object? argsTbl = args.Length > 2 ? args[2] : null;
            object? handler = args.Length > 3 ? args[3] : null;
            if (handler is null) return null;

            int priority = 0;
            bool once = false;
            string? eventId = null;
            IReadOnlyList<string> tags = [];
            if (argsTbl is not null)
            {
                var dict = _backend.ReadDictionary(argsTbl);
                if (attrName == "Event")
                    eventId = dict.TryGetValue("event_id", out var id)
                        ? id as string : _backend.ReadArray(argsTbl).FirstOrDefault() as string;
                if (dict.TryGetValue("priority", out var pv) && pv is not null) priority = (int)Convert.ToDouble(pv, CultureInfo.InvariantCulture);
                if (dict.TryGetValue("once", out var ov) && ov is bool ob) once = ob;
                if (dict.TryGetValue("tags", out var values) && values is not null)
                    tags = _backend.ReadArray(values).OfType<string>().ToList().AsReadOnly();
            }

            _hooks.Register(new EraEngineHookRecord
            {
                SourceFile = _execution.Sources.CurrentFile,
                AttributeName = attrName,
                FunctionName = fnName,
                Priority = priority,
                Once = once,
                EventId = eventId,
                Tags = tags,
                Handler = handler,
            });
            return null;
        }));

        _backend.RegisterFunction("__era_register_config", WrapSync(args =>
        {
            string kind = ToStr(args, 0);
            string? key = args.Length > 1 && args[1] is string ks ? ks : null;
            object data = args.Length > 2 && args[2] is not null ? args[2]! : _backend.CreateTable();
            _configs.Add(new EraEngineConfigRecord(kind, key, data));
            HydrateTypedConfigGlobal(kind, key, data);
            return null;
        }));

        _backend.RegisterFunction("__era_import", (args, ct) => _modules.ImportAsync(ToStr(args, 0), ct));
        _backend.RegisterFunction("__era_include", async (args, ct) =>
        {
            await _modules.IncludeAsync(ToStr(args, 0), ct);
            return null;
        });
    }

    private static void RegisterCoreStdCatalog(HostTypeCatalog catalog)
    {
        catalog.RegisterGlobal("Math", new HostObjectType("Math", new Dictionary<string, EraType>(StringComparer.Ordinal)
        {
            ["clamp"] = new FunctionType([("v", EraType.Float, false), ("min", EraType.Float, false), ("max", EraType.Float, false)], EraType.Float),
            ["floor"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["ceil"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["round"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["abs"] = new FunctionType([("v", EraType.Float, false)], EraType.Float),
            ["min"] = new FunctionType([("a", EraType.Float, false), ("b", EraType.Float, false)], EraType.Float),
            ["max"] = new FunctionType([("a", EraType.Float, false), ("b", EraType.Float, false)], EraType.Float),
            ["lerp"] = new FunctionType([("a", EraType.Float, false), ("b", EraType.Float, false), ("t", EraType.Float, false)], EraType.Float),
        }));

        catalog.RegisterGlobal("Str", new HostObjectType("Str", new Dictionary<string, EraType>(StringComparer.Ordinal)
        {
            ["len"] = new FunctionType([("s", EraType.String, false)], EraType.Int),
            ["sub"] = new FunctionType([("s", EraType.String, false), ("start", EraType.Int, false), ("length", EraType.Int, true)], EraType.String),
            ["contains"] = new FunctionType([("s", EraType.String, false), ("sub", EraType.String, false)], EraType.Bool),
            ["upper"] = new FunctionType([("s", EraType.String, false)], EraType.String),
            ["lower"] = new FunctionType([("s", EraType.String, false)], EraType.String),
            ["trim"] = new FunctionType([("s", EraType.String, false)], EraType.String),
        }));

        catalog.RegisterGlobal("Rng", new HostObjectType("Rng", new Dictionary<string, EraType>(StringComparer.Ordinal)
        {
            ["next_int"] = new FunctionType([("min", EraType.Int, false), ("max", EraType.Int, false)], EraType.Int),
            ["chance"] = new FunctionType([("prob", EraType.Float, false)], EraType.Bool),
            ["pick"] = new FunctionType([("arr", new ArrayType(EraType.Any), false)], EraType.Any),
        }));
    }

    private static Func<object?[], CancellationToken, ValueTask<object?>> WrapSync(Func<object?[], object?> fn) =>
        (args, _) => new ValueTask<object?>(fn(args));

    private static double ToDouble(object?[] args, int index) =>
        index < args.Length && args[index] is not null ? Convert.ToDouble(args[index], CultureInfo.InvariantCulture) : 0.0;

    private static string ToStr(object?[] args, int index) =>
        index < args.Length ? FormatValue(args[index]) : "";

    private static int CountRunes(string s)
    {
        int count = 0;
        foreach (var _ in s.EnumerateRunes()) count++;
        return count;
    }

    private static string FormatValue(object? val) => val switch
    {
        null => "nil",
        bool b => b ? "true" : "false",
        string s => s,
        double d when !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && Math.Abs(d) < 1e15 =>
            ((long)d).ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("G", CultureInfo.InvariantCulture),
        float f => f.ToString("G", CultureInfo.InvariantCulture),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => val.ToString() ?? "",
    };

    private void HydrateTypedConfigGlobal(string kind, string? key, object data)
    {
        string kindLower = kind.ToLowerInvariant();
        if (kindLower == "game")
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                _backend.SetTableField(data, "id", key);
            }

            _backend.SetGlobal("Game", data);
            return;
        }

        if (string.IsNullOrWhiteSpace(key)) return;
        string? registryName = HostTypeCatalog.MapConfigKindToRegistryName(kindLower);
        if (registryName is null) return;

        if (!_configRegistries.TryGetValue(registryName, out var reg))
        {
            reg = _backend.CreateTable();
            _configRegistries[registryName] = reg;
            _backend.SetGlobal(registryName, reg);
        }

        _backend.SetTableField(reg, key, data);
    }

    /// <summary>当前引擎内置的一等协程挂起调度器（随 <see cref="Dispose"/> 自动安全取消全部挂起协程）。</summary>
    public EraCoroutineScheduler Coroutines { get; } = new();

    /// <summary>
    /// 零解析、零磁盘 IO 直接加载离线预编译 <see cref="Packaging.EraBundle"/>。
    /// </summary>
    public async ValueTask LoadBundleAsync(Packaging.EraBundle bundle, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        await EnsureBootstrappedAsync(ct);
        await _modules.LoadBundleAsync(bundle, ct);
    }

    public void Dispose()
    {
        Coroutines.Dispose();
        _backend.Dispose();
    }
}
