using System.Diagnostics;

namespace EraScript.Runtime.Abstractions;

/// <summary>
/// 沙箱执行配额超限类型。
/// </summary>
public enum EraSandboxViolationKind
{
    InstructionLimitExceeded,
    ExecutionTimeoutExceeded,
}

/// <summary>
/// 沙箱执行配额配置（防止不受信任或写错的 Mod 脚本通过死循环 / 无限递归卡死宿主线程）。
/// </summary>
public sealed record EraSandboxLimits(
    long? MaxSteps = null,
    TimeSpan? ExecutionTimeout = null)
{
    public bool IsEnabled => MaxSteps.HasValue || ExecutionTimeout.HasValue;
}

/// <summary>
/// 脚本触发沙箱执行配额限制时抛出的结构化异常（自带原始 <c>.ers</c> 文件名、精确行号与已执行步数）。
/// </summary>
public sealed class EraSandboxLimitException(
    EraSandboxViolationKind kind,
    string sourceFile,
    int sourceLine,
    long stepsExecuted,
    string message,
    Exception? inner = null)
    : Exception(message, inner)
{
    public EraSandboxViolationKind Kind { get; } = kind;
    public string SourceFile { get; } = sourceFile;
    public int SourceLine { get; } = sourceLine;
    public long StepsExecuted { get; } = stepsExecuted;
}

/// <summary>
/// 跨后端通用的运行期沙箱计数器与超时守卫（由编译器插桩 <c>__era_tick(line)</c> 驱动，零线程泄漏）。
/// </summary>
public sealed class EraSandboxGuard
{
    private readonly Stopwatch _stopwatch = new();
    private EraSandboxLimits? _limits;
    private long _steps;
    private string _activeFile = "<eval>.ers";
    private CancellationToken _activeCt;

    public bool IsEnabled => _limits is { IsEnabled: true };
    public EraSandboxLimits? Limits => _limits;
    public long StepsExecuted => _steps;
    public EraSandboxLimitException? LastViolation { get; private set; }

    public void Configure(EraSandboxLimits? limits)
    {
        _limits = limits;
    }

    public void BeginExecution(string filePath, CancellationToken ct)
    {
        _activeFile = filePath;
        _activeCt = ct;
        _steps = 0;
        LastViolation = null;
        if (IsEnabled)
        {
            _stopwatch.Restart();
        }
    }

    internal void SwitchSource(string file) => _activeFile = file;

    public void Tick(int sourceLine)
    {
        if (_activeCt.IsCancellationRequested)
        {
            var ex = new EraSandboxLimitException(
                EraSandboxViolationKind.ExecutionTimeoutExceeded,
                _activeFile,
                sourceLine,
                _steps,
                $"{_activeFile}:{sourceLine}: 脚本执行已被取消或超出时间配额（已执行 {_steps} 步）。");
            LastViolation = ex;
            throw ex;
        }

        if (_limits is not { IsEnabled: true } limits) return;

        _steps++;

        if (limits.MaxSteps is { } maxSteps && _steps > maxSteps)
        {
            var ex = new EraSandboxLimitException(
                EraSandboxViolationKind.InstructionLimitExceeded,
                _activeFile,
                sourceLine,
                _steps,
                $"{_activeFile}:{sourceLine}: 沙箱步数超限（超过上限 {maxSteps} 步，疑似死循环或无限递归）。");
            LastViolation = ex;
            throw ex;
        }

        if (limits.ExecutionTimeout is { } timeout && _stopwatch.Elapsed > timeout)
        {
            var ex = new EraSandboxLimitException(
                EraSandboxViolationKind.ExecutionTimeoutExceeded,
                _activeFile,
                sourceLine,
                _steps,
                $"{_activeFile}:{sourceLine}: 沙箱执行超时（超过上限 {timeout.TotalMilliseconds:F0} ms，已执行 {_steps} 步）。");
            LastViolation = ex;
            throw ex;
        }
    }
}
