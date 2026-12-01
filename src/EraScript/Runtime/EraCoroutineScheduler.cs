using System.Collections.Concurrent;

namespace EraScript.Runtime;

/// <summary>
/// 一次性（One-Shot）协程续体句柄基接口，支持原子结算与生命周期追踪。
/// </summary>
public interface IEraContinuation
{
    long Id { get; }
    string? Tag { get; }
    bool IsSettled { get; }
    bool TryCancel();
    bool TryFault(Exception exception);
}

/// <summary>
/// 带返回值的一次性（One-Shot）协程续体：
/// 内部通过 <see cref="Interlocked.CompareExchange(ref int, int, int)"/> 保证严格单次结算，
/// 且在触发 <see cref="TaskCompletionSource{TResult}"/> 前先移除挂起槽位，彻底杜绝同步续体立刻重挂（re-park）竞态。
/// </summary>
public sealed class EraContinuation<T> : IEraContinuation
{
    private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<long> _onUnregister;
    private readonly CancellationTokenSource? _linkedCts;
    private readonly CancellationTokenRegistration _ctRegistration;
    private int _settled;

    internal EraContinuation(
        long id,
        string? tag,
        Action<long> onUnregister,
        CancellationToken cancellationToken,
        CancellationTokenSource? linkedCts = null)
    {
        Id = id;
        Tag = tag;
        _onUnregister = onUnregister;
        _linkedCts = linkedCts;
        if (cancellationToken.CanBeCanceled)
        {
            _ctRegistration = cancellationToken.Register(static state => ((EraContinuation<T>)state!).TryCancel(), this);
        }
    }

    public long Id { get; }
    public string? Tag { get; }
    public bool IsSettled => Volatile.Read(ref _settled) != 0;
    public Task<T> Task => _tcs.Task;

    public bool TryResume(T value)
    {
        if (Interlocked.CompareExchange(ref _settled, 1, 0) != 0) return false;
        CleanupSlot();
        return _tcs.TrySetResult(value);
    }

    public bool TryCancel()
    {
        if (Interlocked.CompareExchange(ref _settled, 1, 0) != 0) return false;
        CleanupSlot();
        return _tcs.TrySetCanceled();
    }

    public bool TryFault(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (Interlocked.CompareExchange(ref _settled, 1, 0) != 0) return false;
        CleanupSlot();
        return _tcs.TrySetException(exception);
    }

    private void CleanupSlot()
    {
        _onUnregister(Id);
        _ctRegistration.Dispose();
        _linkedCts?.Dispose();
    }
}

/// <summary>
/// 无返回值的一次性（One-Shot）协程续体。
/// </summary>
public sealed class EraContinuation : IEraContinuation
{
    private readonly EraContinuation<bool> _inner;

    internal EraContinuation(EraContinuation<bool> inner) => _inner = inner;

    public long Id => _inner.Id;
    public string? Tag => _inner.Tag;
    public bool IsSettled => _inner.IsSettled;
    public Task Task => _inner.Task;

    public bool TryResume() => _inner.TryResume(true);
    public bool TryCancel() => _inner.TryCancel();
    public bool TryFault(Exception exception) => _inner.TryFault(exception);
}

/// <summary>
/// 一等协程挂起与调度器：
/// 为宿主演出、等待用户输入、切场景或热重载提供原子 One-Shot 续体管理、
/// <see cref="DisposalToken"/> 统一取消边界以及零闭包 <see cref="AwaitAsync{TState, TResult}"/> 热路径。
/// </summary>
public sealed class EraCoroutineScheduler : IDisposable
{
    private readonly ConcurrentDictionary<long, IEraContinuation> _pending = new();
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly CancellationToken _disposalToken;
    private long _nextId;
    private int _disposed;

    public EraCoroutineScheduler()
    {
        _disposalToken = _disposalCts.Token;
    }

    /// <summary>
    /// 运行时销毁时自动触发的取消令牌，可传递给异步宿主任务以确保切场/销毁安全退出（销毁后仍可安全读取且为已取消状态）。
    /// </summary>
    public CancellationToken DisposalToken => _disposalToken;

    /// <summary>当前处于挂起状态的协程数量。</summary>
    public int ActiveCount => _pending.Count;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// 挂起当前协程并返回一次性续体句柄（可由宿主在 UI 点击、动画播完或定时到达时调用 <see cref="EraContinuation{T}.TryResume"/>）。
    /// </summary>
    public EraContinuation<T> Suspend<T>(string? tag = null, CancellationToken ct = default)
    {
        if (IsDisposed)
        {
            var cancelled = new EraContinuation<T>(Interlocked.Increment(ref _nextId), tag, static _ => { }, CancellationToken.None);
            cancelled.TryCancel();
            return cancelled;
        }

        long id = Interlocked.Increment(ref _nextId);
        CancellationTokenSource? linkedCts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_disposalCts.Token, ct)
            : null;
        CancellationToken effectiveCt = linkedCts?.Token ?? _disposalCts.Token;

        var cont = new EraContinuation<T>(id, tag, UnregisterSlot, effectiveCt, linkedCts);
        _pending[id] = cont;

        if (IsDisposed || effectiveCt.IsCancellationRequested)
        {
            cont.TryCancel();
        }

        return cont;
    }

    /// <summary>挂起一个无返回值的一次性协程续体。</summary>
    public EraContinuation Suspend(string? tag = null, CancellationToken ct = default) =>
        new(Suspend<bool>(tag, ct));

    /// <summary>
    /// 零闭包热路径挂起：通过显式 <typeparamref name="TState"/> 传递上下文，避免高频演出挂起产生闭包分配。
    /// </summary>
    public Task<TResult> AwaitAsync<TState, TResult>(
        TState state,
        Action<TState, EraContinuation<TResult>> onPark,
        string? tag = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onPark);
        var cont = Suspend<TResult>(tag, ct);
        if (!cont.IsSettled)
        {
            try
            {
                onPark(state, cont);
            }
            catch (Exception ex)
            {
                cont.TryFault(ex);
            }
        }

        return cont.Task;
    }

    /// <summary>零闭包无返回值热路径挂起。</summary>
    public Task AwaitAsync<TState>(
        TState state,
        Action<TState, EraContinuation> onPark,
        string? tag = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onPark);
        var cont = Suspend(tag, ct);
        if (!cont.IsSettled)
        {
            try
            {
                onPark(state, cont);
            }
            catch (Exception ex)
            {
                cont.TryFault(ex);
            }
        }

        return cont.Task;
    }

    /// <summary>
    /// 安全取消全部（或匹配 <paramref name="tagFilter"/> 的）挂起协程，返回实际取消数量。
    /// 适用于切场景、热重载单个剧本文件或重置演出队列。
    /// </summary>
    public int CancelAll(string? tagFilter = null)
    {
        int cancelled = 0;
        foreach (var kv in _pending)
        {
            if (tagFilter is not null && !string.Equals(kv.Value.Tag, tagFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (kv.Value.TryCancel())
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    private void UnregisterSlot(long id) => _pending.TryRemove(id, out _);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _disposalCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CancelAll();
        _disposalCts.Dispose();
    }
}
