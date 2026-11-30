namespace EraScript.FileSystem;

/// <summary>
/// EraScript 沙箱虚拟文件系统抽象（零引擎耦合、纯 .NET）：
/// 所有编译期 <c>import</c>/<c>include</c>、工作台文件加载、运行期模块加载与 LSP 跨文件解析
/// 均统一通过该接口访问虚拟路径，彻底隔离宿主机真实操作系统路径并防御恶意路径穿越攻击。
/// </summary>
public interface IEraFileSystem
{
    /// <summary>当前文件系统是否为只读模式（只读模式下所有写入操作直接抛出 <see cref="EraSecurityException"/>）。</summary>
    bool IsReadOnly { get; }

    /// <summary>
    /// 将任意导入路径（支持 <c>./</c>、<c>../</c>、工作区相对路径或显式挂载的外部模块 <c>@alias/...</c>）
    /// 规约为合法的虚拟路径；若检测到越界逃逸、绝对 OS 路径、非法字符或未授权外部模块，直接抛出 <see cref="EraSecurityException"/>（<c>ERA226</c>）。
    /// </summary>
    string NormalizePath(string path, string? fromVirtualFile = null);

    /// <summary>
    /// 尝试按模块导入规则解析虚拟路径（自动补全 <c>.ers</c> / <c>.lua</c> / <c>.erc</c> / <c>.erk</c> 后缀）。
    /// 若路径越界仍会抛出 <see cref="EraSecurityException"/>；若合法但文件不存在则返回 <c>null</c>。
    /// </summary>
    string? ResolveImportPath(string specifier, string? fromVirtualFile = null);

    /// <summary>检查虚拟路径对应的文件是否存在（非法越界路径抛出 <see cref="EraSecurityException"/>）。</summary>
    bool FileExists(string virtualPath);

    /// <summary>检查虚拟路径对应的目录是否存在（非法越界路径抛出 <see cref="EraSecurityException"/>）。</summary>
    bool DirectoryExists(string virtualPath);

    /// <summary>读取虚拟文件的全部 UTF-8 文本内容。</summary>
    string ReadAllText(string virtualPath);

    /// <summary>异步读取虚拟文件的全部 UTF-8 文本内容。</summary>
    ValueTask<string> ReadAllTextAsync(string virtualPath, CancellationToken ct = default);

    /// <summary>枚举虚拟目录下的合法文件虚拟路径（结果已按正斜杠规范化并排序）。</summary>
    IEnumerable<string> EnumerateFiles(string virtualDirectory = "", string searchPattern = "*", bool recursive = true);

    /// <summary>向允许写入的虚拟路径写出文本（只读或越权路径直接抛出 <see cref="EraSecurityException"/>）。</summary>
    void WriteAllText(string virtualPath, string content);

    /// <summary>异步向允许写入的虚拟路径写出文本。</summary>
    ValueTask WriteAllTextAsync(string virtualPath, string content, CancellationToken ct = default);

    /// <summary>
    /// 仅供宿主工具链（如 LSP 跳转定义 / SourceMap）获取底层物理路径；
    /// 脚本运行期绝不暴露该路径，纯内存文件系统返回 <c>null</c>。
    /// </summary>
    string? TryResolvePhysicalPath(string virtualPath);
}
