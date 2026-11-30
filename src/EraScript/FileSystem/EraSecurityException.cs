namespace EraScript.FileSystem;

/// <summary>
/// 虚拟文件系统安全沙箱异常（统一对应诊断码 <c>ERA226</c>）：
/// 当脚本或构建清单试图通过路径穿越（<c>..</c>）、绝对 OS 路径、UNC 路径、符号链接逃逸、
/// 非法设备名、受限扩展名或越权写盘访问工作区边界之外的文件时抛出。
/// </summary>
public sealed class EraSecurityException : UnauthorizedAccessException
{
    public string Code { get; }
    public string AttemptedPath { get; }

    public EraSecurityException(string attemptedPath, string message, string code = "ERA226")
        : base($"[{code}] {message}")
    {
        Code = code;
        AttemptedPath = attemptedPath;
    }
}
