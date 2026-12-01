using System.Collections.Concurrent;
using EraScript.CodeGen;

namespace EraScript.Debugging;

public enum EraDebugStepMode
{
    Continue,
    StepIn,
    StepOver,
    StepOut,
    Pause,
}

public sealed record EraBreakpoint(int Line, string? Condition = null);

public sealed record EraStackFrame(
    int Id,
    string FunctionName,
    string SourcePath,
    int Line,
    IReadOnlyDictionary<string, object?> Locals);

public sealed record EraDebugStopEvent(
    string Reason,
    string SourcePath,
    int Line,
    IReadOnlyList<EraStackFrame> CallStack);

/// <summary>
/// 协议无关源码级调试内核（单一职责）：
/// 1. 依托 <see cref="EraSourceMap"/> 将运行期执行位点还原为 <c>.ers</c>/<c>.erk</c> 真实行号并反混淆 Unicode 变量名；
/// 2. 支持行断点、条件断点委托、Step In / Step Over / Step Out / Pause 与调用栈变量检视；
/// 3. 内建 IDE 断连防死锁保护（<c>_hadAttachedClient</c>）：客户端断开时立即唤醒阻塞线程并将后续断点降级为 no-op。
/// </summary>
public sealed class EraDebugger : IDisposable
{
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, EraBreakpoint[]> _breakpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, EraSourceMap> _sourceMaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EraStackFrame> _frames = [];
    private TaskCompletionSource<EraDebugStepMode>? _parkedVm;
    private EraDebugStepMode _stepMode = EraDebugStepMode.Continue;
    private int _stepTargetDepth;
    private bool _isAttached;
    private bool _hadAttachedClient;
    private bool _disposed;
    private int _nextFrameId;

    /// <summary>条件断点求值委托（可选，返回 <c>true</c> 时命中断点）。</summary>
    public Func<string, IReadOnlyDictionary<string, object?>, bool>? ConditionEvaluator { get; set; }

    /// <summary>虚拟机在断点或单步停下时触发的通知事件（供 DAP 推送 <c>stopped</c> 事件）。</summary>
    public event Action<EraDebugStopEvent>? Stopped;

    public bool IsAttached
    {
        get { lock (_sync) return _isAttached; }
    }

    public bool IsPaused
    {
        get { lock (_sync) return _parkedVm is not null; }
    }

    public void AttachClient()
    {
        lock (_sync)
        {
            _isAttached = true;
            _hadAttachedClient = true;
        }
    }

    /// <summary>
    /// 客户端（IDE）断开连接：立即唤醒任何挂起中的虚拟机线程，且后续断点/单步自动降级为 no-op，绝不卡死宿主线程。
    /// </summary>
    public void DetachClient()
    {
        TaskCompletionSource<EraDebugStepMode>? toWake;
        lock (_sync)
        {
            _isAttached = false;
            _stepMode = EraDebugStepMode.Continue;
            toWake = _parkedVm;
            _parkedVm = null;
        }

        toWake?.TrySetResult(EraDebugStepMode.Continue);
    }

    public void RegisterSourceMap(EraSourceMap sourceMap)
    {
        ArgumentNullException.ThrowIfNull(sourceMap);
        _sourceMaps[NormalizePath(sourceMap.FilePath)] = sourceMap;
    }

    public IReadOnlyList<int> SetBreakpoints(string sourcePath, IEnumerable<EraBreakpoint> breakpoints)
    {
        string norm = NormalizePath(sourcePath);
        var arr = breakpoints.OrderBy(b => b.Line).ToArray();
        _breakpoints[norm] = arr;
        return arr.Select(b => b.Line).ToArray();
    }

    public void PushFrame(string functionName, string sourcePath, int line, IReadOnlyDictionary<string, object?>? locals = null)
    {
        string norm = NormalizePath(sourcePath);
        var demangled = DemangleLocals(norm, locals);
        lock (_sync)
        {
            _frames.Add(new EraStackFrame(Interlocked.Increment(ref _nextFrameId), functionName, norm, line, demangled));
        }
    }

    public void PopFrame()
    {
        lock (_sync)
        {
            if (_frames.Count > 0) _frames.RemoveAt(_frames.Count - 1);
        }
    }

    public IReadOnlyList<EraStackFrame> GetCallStack()
    {
        lock (_sync)
        {
            // DAP 栈顶在前（逆序返回）
            return _frames.AsEnumerable().Reverse().ToArray();
        }
    }

    /// <summary>
    /// 在源码行（或通过 <see cref="EraSourceMap"/> 还原后的 Lua 行）执行位点检查是否需要暂停。
    /// 未附加客户端或客户端已断连时立即以零分配返回。
    /// </summary>
    public async ValueTask OnLineAsync(
        string filePath,
        int line,
        bool isLuaLine = false,
        IReadOnlyDictionary<string, object?>? currentLocals = null,
        CancellationToken ct = default)
    {
        string norm = NormalizePath(filePath);
        if (isLuaLine && _sourceMaps.TryGetValue(norm, out var map) && map.Resolve(line) is { } mapped)
        {
            line = mapped.Line;
        }

        var demangled = DemangleLocals(norm, currentLocals);
        TaskCompletionSource<EraDebugStepMode>? waitTcs = null;
        EraDebugStopEvent? stopEvt = null;

        lock (_sync)
        {
            if (_disposed || !_isAttached)
            {
                // 若曾经连接过客户端但已断开（或从未连接），直接放行降级为 no-op
                if (_hadAttachedClient || !_isAttached) return;
            }

            if (_frames.Count > 0)
            {
                var top = _frames[^1];
                _frames[^1] = top with { SourcePath = norm, Line = line, Locals = demangled };
            }
            else
            {
                _frames.Add(new EraStackFrame(Interlocked.Increment(ref _nextFrameId), "<main>", norm, line, demangled));
            }

            int depth = _frames.Count;
            string? stopReason = null;

            if (_stepMode == EraDebugStepMode.Pause)
            {
                stopReason = "pause";
            }
            else if (_stepMode == EraDebugStepMode.StepIn)
            {
                stopReason = "step";
            }
            else if (_stepMode == EraDebugStepMode.StepOver && depth <= _stepTargetDepth)
            {
                stopReason = "step";
            }
            else if (_stepMode == EraDebugStepMode.StepOut && depth < _stepTargetDepth)
            {
                stopReason = "step";
            }
            else if (ShouldHitBreakpoint(norm, line, demangled))
            {
                stopReason = "breakpoint";
            }

            if (stopReason is null) return;

            waitTcs = new TaskCompletionSource<EraDebugStepMode>(TaskCreationOptions.RunContinuationsAsynchronously);
            _parkedVm = waitTcs;
            stopEvt = new EraDebugStopEvent(stopReason, norm, line, _frames.AsEnumerable().Reverse().ToArray());
        }

        Stopped?.Invoke(stopEvt!);

        using var reg = ct.CanBeCanceled
            ? ct.Register(static s => ((TaskCompletionSource<EraDebugStepMode>)s!).TrySetCanceled(), waitTcs)
            : default;

        var nextMode = await waitTcs.Task.ConfigureAwait(false);
        lock (_sync)
        {
            if (_isAttached)
            {
                _stepMode = nextMode;
            }
        }
    }

    public void Continue() => ResumeWith(EraDebugStepMode.Continue, 0);
    public void StepIn() => ResumeWith(EraDebugStepMode.StepIn, 0);
    public void StepOver() => ResumeWith(EraDebugStepMode.StepOver, CurrentDepth());
    public void StepOut() => ResumeWith(EraDebugStepMode.StepOut, CurrentDepth());

    public void RequestPause()
    {
        lock (_sync)
        {
            if (_isAttached) _stepMode = EraDebugStepMode.Pause;
        }
    }

    private int CurrentDepth()
    {
        lock (_sync) return Math.Max(1, _frames.Count);
    }

    private void ResumeWith(EraDebugStepMode mode, int targetDepth)
    {
        TaskCompletionSource<EraDebugStepMode>? toWake;
        lock (_sync)
        {
            _stepMode = mode;
            _stepTargetDepth = targetDepth;
            // 先清空槽位再结算 TaskCompletionSource，杜绝同步续体立即命中下一行重挂竞态
            toWake = _parkedVm;
            _parkedVm = null;
        }

        toWake?.TrySetResult(mode);
    }

    private bool ShouldHitBreakpoint(string normPath, int line, IReadOnlyDictionary<string, object?> locals)
    {
        if (!_breakpoints.TryGetValue(normPath, out var list) || list.Length == 0)
        {
            // 同时尝试文件名后缀匹配（兼容 IDE 传入绝对路径而运行时注册相对路径）
            string fileName = Path.GetFileName(normPath);
            var fallback = _breakpoints.FirstOrDefault(kv =>
                kv.Key.EndsWith("/" + fileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(kv.Key), fileName, StringComparison.OrdinalIgnoreCase));
            list = fallback.Value ?? [];
        }

        foreach (var bp in list)
        {
            if (bp.Line != line) continue;
            if (string.IsNullOrWhiteSpace(bp.Condition)) return true;
            if (ConditionEvaluator is null) return true;
            try
            {
                if (ConditionEvaluator(bp.Condition, locals)) return true;
            }
            catch
            {
            }
        }

        return false;
    }

    private IReadOnlyDictionary<string, object?> DemangleLocals(string normPath, IReadOnlyDictionary<string, object?>? raw)
    {
        if (raw is null || raw.Count == 0) return new Dictionary<string, object?>(StringComparer.Ordinal);
        _sourceMaps.TryGetValue(normPath, out var map);

        var res = new Dictionary<string, object?>(raw.Count, StringComparer.Ordinal);
        foreach (var (k, v) in raw)
        {
            string cleanKey = map?.TryDemangleIdentifier(k) ?? k;
            res[cleanKey] = v;
        }

        return res;
    }

    internal static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim();

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        DetachClient();
    }
}
