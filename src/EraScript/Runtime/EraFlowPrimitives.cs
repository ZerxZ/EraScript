using EraScript.Semantics;

namespace EraScript.Runtime.Abstractions;

/// <summary>
/// 脚本运行期向宿主发起的一次交互挂起请求（如选项菜单、文本输入、按键等待等），与具体 UI 框架完全解耦。
/// </summary>
public sealed record EraInteractionRequest(
    string Kind,
    string Prompt,
    IReadOnlyList<string> Choices,
    object? Payload = null);

/// <summary>
/// 宿主恢复脚本挂起时回传的交互响应。
/// </summary>
public sealed record EraInteractionResponse(
    string Value,
    int? SelectedIndex = null,
    object? Payload = null);

/// <summary>
/// 脚本运行期发起的顶层阶段切换信号（如 <c>title</c> → <c>shop</c> → <c>event</c> → <c>turn_end</c>）。
/// </summary>
public sealed record EraStageTransition(
    string TargetStage,
    object? Payload = null);

/// <summary>
/// 一等阶段切换控制流异常：用于安全中止当前深层脚本调用栈并交还给 <see cref="EraFlowController"/> 驱动的阶段循环。
/// </summary>
public sealed class EraStageTransitionException(EraStageTransition transition)
    : Exception($"EraScript stage transition -> '{transition.TargetStage}'")
{
    public EraStageTransition Transition { get; } = transition;

    /// <summary>
    /// 从多层 Lua VM 包装异常或挂起信号槽中无损还原 <see cref="EraStageTransition"/>。
    /// </summary>
    public static EraStageTransition? TryExtract(Exception? ex, EraStageTransition? pending = null)
    {
        if (pending is not null) return pending;
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is EraStageTransitionException ste) return ste.Transition;
        }

        return null;
    }
}

/// <summary>
/// 后端无关的 EraScript 交互挂起/恢复与阶段切换控制器（零引擎耦合、零竞态重挂起）。
/// 支持两种宿主驱动模式：
/// <list type="bullet">
/// <item>直接异步回调模式：<see cref="OnSuspendAsync"/>（适合测试与命令行/自定义管线）。</item>
/// <item>拉取/恢复模式：脚本挂起后通过 <see cref="PendingRequest"/> 暴露请求，宿主异步调用 <see cref="Resume"/> 恢复。</item>
/// </list>
/// </summary>
public sealed class EraFlowController
{
    private readonly object _gate = new();
    private TaskCompletionSource<EraInteractionResponse>? _pendingResume;
    private TaskCompletionSource<EraInteractionRequest>? _pendingWaiter;
    private EraInteractionRequest? _pendingRequest;
    private EraStageTransition? _pendingTransition;

    public string CurrentStage { get; internal set; } = "";
    public EraInteractionRequest? PendingRequest { get { lock (_gate) return _pendingRequest; } }
    public bool IsSuspended { get { lock (_gate) return _pendingResume is not null; } }
    public Func<EraInteractionRequest, CancellationToken, ValueTask<EraInteractionResponse>>? OnSuspendAsync { get; set; }

    /// <summary>
    /// 供脚本侧 <c>Flow.suspend(...)</c> 调用：挂起当前脚本执行并等待宿主响应。
    /// </summary>
    public async ValueTask<EraInteractionResponse> SuspendAsync(EraInteractionRequest request, CancellationToken ct = default)
    {
        if (OnSuspendAsync is { } handler)
        {
            return await handler(request, ct);
        }

        TaskCompletionSource<EraInteractionResponse> resumeTcs;
        TaskCompletionSource<EraInteractionRequest>? waiter;
        lock (_gate)
        {
            if (_pendingResume is not null)
            {
                throw new InvalidOperationException("EraFlowController 已处于挂起状态，不能并发重复挂起。");
            }

            resumeTcs = new TaskCompletionSource<EraInteractionResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingResume = resumeTcs;
            _pendingRequest = request;
            waiter = _pendingWaiter;
            _pendingWaiter = null;
        }

        waiter?.TrySetResult(request);

        using var reg = ct.Register(() =>
        {
            TaskCompletionSource<EraInteractionResponse>? toCancel;
            lock (_gate)
            {
                toCancel = _pendingResume;
                if (ReferenceEquals(toCancel, resumeTcs))
                {
                    _pendingResume = null;
                    _pendingRequest = null;
                }
            }

            toCancel?.TrySetCanceled(ct);
        });

        return await resumeTcs.Task;
    }

    /// <summary>
    /// 宿主等待下一次脚本挂起请求（若已处于挂起态则立即返回）。
    /// </summary>
    public Task<EraInteractionRequest> WaitForSuspendAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_pendingRequest is not null)
            {
                return Task.FromResult(_pendingRequest);
            }

            _pendingWaiter ??= new TaskCompletionSource<EraInteractionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled)
            {
                var w = _pendingWaiter;
                ct.Register(() => w.TrySetCanceled(ct));
            }

            return _pendingWaiter.Task;
        }
    }

    /// <summary>
    /// 宿主投递交互结果并恢复挂起中的脚本。
    /// 严格先清空挂起槽再完成 TCS，防止同步续体立即二次挂起产生竞态！
    /// </summary>
    public bool Resume(EraInteractionResponse response)
    {
        TaskCompletionSource<EraInteractionResponse>? tcs;
        lock (_gate)
        {
            tcs = _pendingResume;
            _pendingResume = null;
            _pendingRequest = null;
        }

        return tcs is not null && tcs.TrySetResult(response);
    }

    public bool Resume(string value, int? selectedIndex = null, object? payload = null) =>
        Resume(new EraInteractionResponse(value, selectedIndex, payload));

    /// <summary>
    /// 供脚本侧 <c>Flow.transition(stage, payload?)</c> 调用：记录切换目标并抛出受控切换信号。
    /// </summary>
    public void RequestTransition(string targetStage, object? payload = null)
    {
        if (string.IsNullOrWhiteSpace(targetStage))
        {
            throw new ArgumentException("阶段名称不能为空。", nameof(targetStage));
        }

        var transition = new EraStageTransition(targetStage.Trim(), payload);
        lock (_gate) _pendingTransition = transition;
        throw new EraStageTransitionException(transition);
    }

    /// <summary>
    /// 尝试消费来自异常链或挂起槽的阶段切换信号。
    /// </summary>
    public EraStageTransition? TryConsumeTransition(Exception? ex = null)
    {
        EraStageTransition? pending;
        lock (_gate)
        {
            pending = _pendingTransition;
            _pendingTransition = null;
        }

        return EraStageTransitionException.TryExtract(ex, pending);
    }

    /// <summary>
    /// 运行完整的阶段状态机循环：每次遇到 <c>Flow.transition(nextStage)</c> 自动切入下一阶段，直到处理器返回 <c>false</c> 或达到最大步数。
    /// </summary>
    public async ValueTask<IReadOnlyList<string>> RunStageLoopAsync(
        string initialStage,
        Func<string, object?, CancellationToken, ValueTask<bool>> stageExecutor,
        object? initialPayload = null,
        int maxTransitions = 10_000,
        CancellationToken ct = default)
    {
        var visited = new List<string>();
        string stage = initialStage;
        object? payload = initialPayload;

        for (int step = 0; step < maxTransitions && !ct.IsCancellationRequested; step++)
        {
            CurrentStage = stage;
            visited.Add(stage);

            try
            {
                bool keepRunning = await stageExecutor(stage, payload, ct);
                if (TryConsumeTransition() is { } deferred)
                {
                    stage = deferred.TargetStage;
                    payload = deferred.Payload;
                    continue;
                }

                if (!keepRunning) break;
            }
            catch (Exception ex) when (TryConsumeTransition(ex) is { } next)
            {
                stage = next.TargetStage;
                payload = next.Payload;
            }
        }

        return visited;
    }

    /// <summary>
    /// 向 <see cref="HostTypeCatalog"/> 注册强类型 <c>Flow</c> 宿主模块（零反射）。
    /// </summary>
    public static void RegisterFlowCatalog(HostTypeCatalog catalog)
    {
        catalog.RegisterGlobal("Flow", new HostObjectType("Flow", new Dictionary<string, EraType>(StringComparer.Ordinal)
        {
            ["suspend"] = new FunctionType(
                [("kind", EraType.String, false), ("prompt", EraType.String, true), ("choices", new ArrayType(EraType.String), true)],
                EraType.String),
            ["transition"] = new FunctionType(
                [("stage", EraType.String, false), ("payload", EraType.Any, true)],
                EraType.Void),
            ["current_stage"] = new FunctionType([], EraType.String),
        }));
    }
}
