using EraScript.CodeGen;
using EraScript.FileSystem;
using EraScript.Packaging;
using EraScript.Runtime.Abstractions;

namespace EraScript.Runtime;

/// <summary>执行一段已编译代码。入口提供原生调用与异常类型，运行边界负责配额、控制流和错误定位。</summary>
internal sealed class RuntimeExecution<TValue>(
    IEraLuaBackend backend,
    Func<string, string, CancellationToken, ValueTask<TValue[]>> execute,
    Func<string, string, string, Exception, Exception> makeError)
{
    internal RuntimeSources Sources { get; } = new();
    internal EraSandboxGuard Sandbox { get; } = new();
    internal EraFlowController? Flow { get; set; }

    internal async ValueTask<TValue[]> RunAsync(string code, string file, EraSourceMap? map,
        CancellationToken ct, EraBundle? bundle = null)
    {
        ct.ThrowIfCancellationRequested();
        var caller = Sources.CurrentFile;
        using var scope = Sources.Enter(file, map, bundle);
        // 嵌套模块共享本次执行的步数与时间配额，只切换诊断文件。
        if (caller == null) Sandbox.BeginExecution(file, ct);
        else Sandbox.SwitchSource(file);

        try
        {
            return await execute(code, file, ct);
        }
        catch (EraStageTransitionException) { throw; }
        catch (Exception ex) when (Flow?.TryConsumeTransition(ex) is { } transition)
        {
            throw new EraStageTransitionException(transition);
        }
        catch (EraSandboxLimitException) { throw; }
        catch (EraSecurityException) { throw; }
        catch (Exception ex) when (ex.InnerException is EraSecurityException security)
        {
            throw security;
        }
        catch (Exception ex) when (Sandbox.LastViolation is { } violation)
        {
            throw new EraSandboxLimitException(violation.Kind, violation.SourceFile, violation.SourceLine,
                violation.StepsExecuted, violation.Message, ex);
        }
        catch (Exception ex) when (backend.TryExtractRuntimeError(ex) is { } raw)
        {
            throw makeError(file, Sources.MapError(file, raw), raw, ex);
        }
        finally
        {
            if (caller != null) Sandbox.SwitchSource(caller);
        }
    }
}
