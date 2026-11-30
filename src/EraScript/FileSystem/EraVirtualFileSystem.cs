using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace EraScript.FileSystem;

/// <summary>
/// 虚拟文件系统安全策略选项（默认启用严格沙箱防护，防止恶意脚本读取敏感文件或大文件 DoS）。
/// </summary>
public sealed class EraFileSystemOptions
{
    /// <summary>允许读取的脚本/数据/本地化文件扩展名白名单；为空集表示不限制扩展名。</summary>
    public HashSet<string> AllowedReadExtensions { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ers", ".erc", ".erk", ".lua", ".json", ".po", ".csv", ".tsv", ".txt", ".md",
    };

    /// <summary>允许写出的产物文件扩展名白名单；为空集表示不限制扩展名。</summary>
    public HashSet<string> AllowedWriteExtensions { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lua", ".ers", ".erc", ".erk", ".json", ".po", ".csv", ".tsv", ".txt",
    };

    /// <summary>单文件最大允许读取/写入字节数（默认 8 MiB，防止恶意超大文件耗尽内存）。</summary>
    public long MaxFileSizeBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>是否禁止访问符号链接指向工作区外部的文件（默认 <c>true</c>，防止 Symlink Escape 攻击）。</summary>
    public bool BlockSymlinkEscape { get; set; } = true;

    /// <summary>是否强制校验扩展名白名单（默认 <c>true</c>，防止读取 <c>.env</c> / <c>.key</c> / <c>.exe</c> 等敏感文件）。</summary>
    public bool EnforceAllowedExtensions { get; set; } = true;

    public static EraFileSystemOptions CreateDefault() => new();
}

/// <summary>
/// 虚拟路径校验与规范化核心工具（独立无状态，供所有 <see cref="IEraFileSystem"/> 实现共享）。
/// </summary>
public static class EraVirtualPath
{
    private static readonly string[] DefaultImportExtensions = [".ers", ".lua", ".erc", ".erk"];

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 判断导入路径是否为显式外部模块命名空间引用（<c>@alias/path/to/mod.ers</c>）。
    /// </summary>
    public static bool TryParseExternalModulePath(string rawPath, out string alias, out string innerRelativePath)
    {
        alias = string.Empty;
        innerRelativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath)) return false;

        string normalized = rawPath.Replace('\\', '/').Trim();
        if (!normalized.StartsWith('@')) return false;

        int slash = normalized.IndexOf('/');
        if (slash <= 1)
        {
            throw new EraSecurityException(
                rawPath,
                $"外部模块路径 '{rawPath}' 格式无效，必须为 '@模块名/子路径'。");
        }

        string candidateAlias = normalized[1..slash];
        if (!IsValidMountAlias(candidateAlias))
        {
            throw new EraSecurityException(
                rawPath,
                $"外部模块命名空间 '@{candidateAlias}' 包含非法字符（仅允许字母、数字、下划线与连字符）。");
        }

        alias = candidateAlias;
        innerRelativePath = NormalizeWithinRoot(normalized[(slash + 1)..], fromVirtualFile: null, rawPath);
        return true;
    }

    public static bool IsValidMountAlias(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return false;
        foreach (char c in alias)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-')) return false;
        }

        return true;
    }

    /// <summary>
    /// 将相对或虚拟路径规约为根目录内的安全相对路径（正斜杠、不含前导 `/`）；
    /// 任何绝对 OS 路径、驱动器盘符、UNC、控制字符、NTFS ADS 流、Windows 保留设备名或穿越根目录的 <c>..</c> 均直接抛出 <see cref="EraSecurityException"/>。
    /// </summary>
    public static string NormalizeWithinRoot(string rawPath, string? fromVirtualFile = null, string? originalAttempt = null)
    {
        string attempt = originalAttempt ?? rawPath;
        if (rawPath is null)
        {
            throw new EraSecurityException("", "文件路径不能为空。");
        }

        ValidateRawPathSafety(rawPath, attempt);

        string spec = rawPath.Replace('\\', '/').Trim();
        if (spec.Length == 0 || spec == ".") return string.Empty;

        // 禁止绝对 OS 路径（/etc/passwd、C:/...、\\server\share）
        if (spec.StartsWith('/') || LooksLikeDriveOrSchemePath(spec))
        {
            throw new EraSecurityException(
                attempt,
                $"禁止使用绝对路径或协议路径 '{attempt}'；脚本与配置仅允许访问工作区内的相对路径或宿主显式挂载的外部模块（@alias/...）。");
        }

        string combined;
        if ((spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal) || spec == "..")
            && !string.IsNullOrWhiteSpace(fromVirtualFile))
        {
            string baseFile = fromVirtualFile.Replace('\\', '/').TrimStart('/');
            int lastSlash = baseFile.LastIndexOf('/');
            string baseDir = lastSlash >= 0 ? baseFile[..lastSlash] : string.Empty;
            combined = string.IsNullOrEmpty(baseDir) ? spec : $"{baseDir}/{spec}";
        }
        else
        {
            combined = spec;
        }

        var stack = new List<string>();
        foreach (string seg in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count == 0)
                {
                    throw new EraSecurityException(
                        attempt,
                        $"路径 '{attempt}' 试图通过 '..' 逃逸工作区根目录，已被虚拟文件系统沙箱拦截。");
                }

                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            ValidateSegmentSafety(seg, attempt);
            stack.Add(seg);
        }

        return string.Join('/', stack);
    }

    internal static void ValidateExtension(string virtualPath, HashSet<string> allowlist, bool enforce, string action)
    {
        if (!enforce || allowlist.Count == 0) return;
        string ext = Path.GetExtension(virtualPath);
        if (string.IsNullOrEmpty(ext) || !allowlist.Contains(ext))
        {
            throw new EraSecurityException(
                virtualPath,
                $"虚拟文件系统禁止{action}不受支持或敏感扩展名文件 '{virtualPath}'（允许扩展名：{string.Join(", ", allowlist.OrderBy(e => e))}）。");
        }
    }

    internal static string? ResolveImportCandidates(
        IEraFileSystem fs,
        string normalizedPath,
        string? fromVirtualFile)
    {
        if (string.IsNullOrEmpty(normalizedPath)) return null;

        if (fs.FileExists(normalizedPath)) return normalizedPath;
        foreach (string ext in DefaultImportExtensions)
        {
            string withExt = normalizedPath + ext;
            if (fs.FileExists(withExt)) return withExt;
        }

        // 若未带 ./ 或 ../ 前缀且在根目录未命中，尝试相对于当前文件所在目录查找（兼容 `include "base.erc"` / `includes("generators/a.ers")`）
        if (!string.IsNullOrWhiteSpace(fromVirtualFile) &&
            !normalizedPath.StartsWith('@'))
        {
            string baseFile = fromVirtualFile.Replace('\\', '/').TrimStart('/');
            int lastSlash = baseFile.LastIndexOf('/');
            if (lastSlash >= 0)
            {
                string dirPrefix = baseFile[..lastSlash];
                string relCandidate = $"{dirPrefix}/{normalizedPath}";
                if (fs.FileExists(relCandidate)) return relCandidate;
                foreach (string ext in DefaultImportExtensions)
                {
                    string withExt = relCandidate + ext;
                    if (fs.FileExists(withExt)) return withExt;
                }
            }
        }

        return null;
    }

    internal static bool MatchesSearchPattern(string fileName, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern is "*" or "*.*") return true;
        string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(fileName, regexPattern, RegexOptions.IgnoreCase);
    }

    private static void ValidateRawPathSafety(string rawPath, string attempt)
    {
        foreach (char c in rawPath)
        {
            if (c == '\0' || char.IsControl(c))
            {
                throw new EraSecurityException(attempt, $"路径 '{attempt}' 包含非法控制字符。");
            }
        }

        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) || rawPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new EraSecurityException(attempt, $"禁止访问 UNC 网络或设备路径 '{attempt}'。");
        }

        if (rawPath.Contains(':'))
        {
            throw new EraSecurityException(attempt, $"路径 '{attempt}' 包含非法盘符、协议头或备用数据流冒号 ':'。");
        }
    }

    private static bool LooksLikeDriveOrSchemePath(string spec) =>
        (spec.Length >= 2 && char.IsLetter(spec[0]) && spec[1] == ':') ||
        spec.Contains("://", StringComparison.Ordinal);

    private static void ValidateSegmentSafety(string seg, string attempt)
    {
        if (seg.EndsWith('.') || seg.EndsWith(' '))
        {
            throw new EraSecurityException(attempt, $"路径段 '{seg}' 包含非法尾随点或空格。");
        }

        string baseName = seg.Contains('.') ? seg[..seg.IndexOf('.')] : seg;
        if (WindowsReservedDeviceNames.Contains(baseName))
        {
            throw new EraSecurityException(attempt, $"路径 '{attempt}' 命中受保护操作系统设备名 '{seg}'，已被沙箱拒绝。");
        }
    }
}

/// <summary>
/// 纯内存虚拟文件系统（100% 零磁盘接触，适合不可信 Mod 沙箱、单元测试、Web/WASM 或嵌入式资源包）。
/// </summary>
public sealed class EraMemoryFileSystem : IEraFileSystem
{
    private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly EraFileSystemOptions _options;

    public bool IsReadOnly { get; set; }

    public EraMemoryFileSystem(bool readOnly = false, EraFileSystemOptions? options = null)
    {
        IsReadOnly = readOnly;
        _options = options ?? EraFileSystemOptions.CreateDefault();
    }

    /// <summary>由宿主预装内存文件（绕过 <see cref="IsReadOnly"/>，用于构建只读沙箱镜像）。</summary>
    public EraMemoryFileSystem AddFile(string virtualPath, string content)
    {
        string normalized = EraVirtualPath.NormalizeWithinRoot(virtualPath);
        _files[normalized] = content;
        return this;
    }

    public bool RemoveFile(string virtualPath)
    {
        string normalized = EraVirtualPath.NormalizeWithinRoot(virtualPath);
        return _files.TryRemove(normalized, out _);
    }

    public string NormalizePath(string path, string? fromVirtualFile = null) =>
        EraVirtualPath.NormalizeWithinRoot(path, fromVirtualFile);

    public string? ResolveImportPath(string specifier, string? fromVirtualFile = null)
    {
        string normalized = NormalizePath(specifier, fromVirtualFile);
        return EraVirtualPath.ResolveImportCandidates(this, normalized, fromVirtualFile);
    }

    public bool FileExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        return _files.ContainsKey(normalized);
    }

    public bool DirectoryExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (string.IsNullOrEmpty(normalized)) return true;
        string prefix = normalized + "/";
        return _files.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public string ReadAllText(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedReadExtensions, _options.EnforceAllowedExtensions, "读取");
        if (!_files.TryGetValue(normalized, out string? content))
        {
            throw new FileNotFoundException($"虚拟文件系统找不到文件: {normalized}", normalized);
        }

        if (Encoding.UTF8.GetByteCount(content) > _options.MaxFileSizeBytes)
        {
            throw new EraSecurityException(normalized, $"文件 '{normalized}' 超过安全大小上限 ({_options.MaxFileSizeBytes} 字节)。");
        }

        return content;
    }

    public ValueTask<string> ReadAllTextAsync(string virtualPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAllText(virtualPath));
    }

    public IEnumerable<string> EnumerateFiles(string virtualDirectory = "", string searchPattern = "*", bool recursive = true)
    {
        string dir = NormalizePath(virtualDirectory);
        string prefix = string.IsNullOrEmpty(dir) ? string.Empty : dir + "/";

        return _files.Keys
            .Where(k =>
            {
                if (prefix.Length > 0 && !k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                string rel = prefix.Length > 0 ? k[prefix.Length..] : k;
                if (!recursive && rel.Contains('/')) return false;
                string fileName = Path.GetFileName(rel);
                return EraVirtualPath.MatchesSearchPattern(fileName, searchPattern);
            })
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void WriteAllText(string virtualPath, string content)
    {
        if (IsReadOnly)
        {
            throw new EraSecurityException(virtualPath, $"虚拟文件系统处于只读模式，禁止写入 '{virtualPath}'。");
        }

        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedWriteExtensions, _options.EnforceAllowedExtensions, "写入");
        if (Encoding.UTF8.GetByteCount(content) > _options.MaxFileSizeBytes)
        {
            throw new EraSecurityException(normalized, $"写入内容超过单文件安全大小上限 ({_options.MaxFileSizeBytes} 字节)。");
        }

        _files[normalized] = content;
    }

    public ValueTask WriteAllTextAsync(string virtualPath, string content, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        WriteAllText(virtualPath, content);
        return ValueTask.CompletedTask;
    }

    public string? TryResolvePhysicalPath(string virtualPath) => null;
}

/// <summary>
/// 物理目录牢笼（chroot 风格）文件系统：
/// 将磁盘访问严格锁死在 <see cref="RootDirectory"/> 内部，拦截所有 <c>..</c> 逃逸、绝对路径、符号链接逃逸、
/// 敏感扩展名与超大文件读取，防止恶意脚本探测或破坏宿主机文件。
/// </summary>
public sealed class EraPhysicalFileSystem : IEraFileSystem
{
    private readonly EraFileSystemOptions _options;

    public string RootDirectory { get; }
    public bool IsReadOnly { get; }

    public EraPhysicalFileSystem(
        string rootDirectory,
        bool readOnly = true,
        EraFileSystemOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("工作区根目录不能为空。", nameof(rootDirectory));
        }

        RootDirectory = EnsureTrailingSeparator(Path.GetFullPath(rootDirectory));
        IsReadOnly = readOnly;
        _options = options ?? EraFileSystemOptions.CreateDefault();
    }

    public string NormalizePath(string path, string? fromVirtualFile = null) =>
        EraVirtualPath.NormalizeWithinRoot(path, fromVirtualFile);

    public string? ResolveImportPath(string specifier, string? fromVirtualFile = null)
    {
        string normalized = NormalizePath(specifier, fromVirtualFile);
        return EraVirtualPath.ResolveImportCandidates(this, normalized, fromVirtualFile);
    }

    public bool FileExists(string virtualPath)
    {
        string full = MapToSafePhysicalPath(virtualPath, checkSymlink: true);
        return File.Exists(full);
    }

    public bool DirectoryExists(string virtualPath)
    {
        string full = MapToSafePhysicalPath(virtualPath, checkSymlink: true);
        return Directory.Exists(full);
    }

    public string ReadAllText(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedReadExtensions, _options.EnforceAllowedExtensions, "读取");
        string full = MapToSafePhysicalPath(normalized, checkSymlink: true);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"工作区找不到文件: {normalized}", normalized);
        }

        ValidateFileSize(full, normalized);
        return File.ReadAllText(full, Encoding.UTF8);
    }

    public async ValueTask<string> ReadAllTextAsync(string virtualPath, CancellationToken ct = default)
    {
        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedReadExtensions, _options.EnforceAllowedExtensions, "读取");
        string full = MapToSafePhysicalPath(normalized, checkSymlink: true);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"工作区找不到文件: {normalized}", normalized);
        }

        ValidateFileSize(full, normalized);
        return await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
    }

    public IEnumerable<string> EnumerateFiles(string virtualDirectory = "", string searchPattern = "*", bool recursive = true)
    {
        string normalizedDir = NormalizePath(virtualDirectory);
        string fullDir = MapToSafePhysicalPath(normalizedDir, checkSymlink: true);
        if (!Directory.Exists(fullDir)) return [];

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var results = new List<string>();
        foreach (string file in Directory.EnumerateFiles(fullDir, searchPattern, option))
        {
            if (_options.BlockSymlinkEscape && IsSymlinkEscapingRoot(file)) continue;
            string rel = Path.GetRelativePath(RootDirectory, file).Replace('\\', '/');
            results.Add(rel);
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    public void WriteAllText(string virtualPath, string content)
    {
        if (IsReadOnly)
        {
            throw new EraSecurityException(virtualPath, $"工作区文件系统处于只读沙箱模式，禁止写入 '{virtualPath}'。");
        }

        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedWriteExtensions, _options.EnforceAllowedExtensions, "写入");
        if (Encoding.UTF8.GetByteCount(content) > _options.MaxFileSizeBytes)
        {
            throw new EraSecurityException(normalized, $"写入内容超过单文件安全大小上限 ({_options.MaxFileSizeBytes} 字节)。");
        }

        string full = MapToSafePhysicalPath(normalized, checkSymlink: true);
        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(full, content, Encoding.UTF8);
    }

    public async ValueTask WriteAllTextAsync(string virtualPath, string content, CancellationToken ct = default)
    {
        if (IsReadOnly)
        {
            throw new EraSecurityException(virtualPath, $"工作区文件系统处于只读沙箱模式，禁止写入 '{virtualPath}'。");
        }

        string normalized = NormalizePath(virtualPath);
        EraVirtualPath.ValidateExtension(normalized, _options.AllowedWriteExtensions, _options.EnforceAllowedExtensions, "写入");
        if (Encoding.UTF8.GetByteCount(content) > _options.MaxFileSizeBytes)
        {
            throw new EraSecurityException(normalized, $"写入内容超过单文件安全大小上限 ({_options.MaxFileSizeBytes} 字节)。");
        }

        string full = MapToSafePhysicalPath(normalized, checkSymlink: true);
        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        await File.WriteAllTextAsync(full, content, Encoding.UTF8, ct);
    }

    public string? TryResolvePhysicalPath(string virtualPath)
    {
        try
        {
            return MapToSafePhysicalPath(virtualPath, checkSymlink: true);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>判断某个宿主机物理路径是否安全位于当前工作区根目录之内。</summary>
    public bool IsPhysicalPathWithinRoot(string physicalPath)
    {
        string full = Path.GetFullPath(physicalPath);
        string rootTrimmed = RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.Equals(rootTrimmed, cmp) || full.StartsWith(RootDirectory, cmp);
    }

    private string MapToSafePhysicalPath(string virtualPath, bool checkSymlink)
    {
        string normalized = NormalizePath(virtualPath);
        string full = string.IsNullOrEmpty(normalized)
            ? RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : Path.GetFullPath(Path.Combine(RootDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsPhysicalPathWithinRoot(full))
        {
            throw new EraSecurityException(
                virtualPath,
                $"路径 '{virtualPath}' 解析后超出工作区根目录边界，已被沙箱拦截。");
        }

        if (checkSymlink && _options.BlockSymlinkEscape && IsSymlinkEscapingRoot(full))
        {
            throw new EraSecurityException(
                virtualPath,
                $"路径 '{virtualPath}' 包含指向工作区外部的符号链接，已被沙箱拦截。");
        }

        return full;
    }

    private bool IsSymlinkEscapingRoot(string physicalPath)
    {
        string rootTrimmed = RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = physicalPath;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        while (!string.IsNullOrEmpty(current) && !current.Equals(rootTrimmed, cmp))
        {
            if (File.Exists(current))
            {
                var info = new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null || !IsPhysicalPathWithinRoot(target.FullName)) return true;
                }
            }
            else if (Directory.Exists(current))
            {
                var info = new DirectoryInfo(current);
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null || !IsPhysicalPathWithinRoot(target.FullName)) return true;
                }
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private void ValidateFileSize(string fullPath, string virtualPath)
    {
        var fi = new FileInfo(fullPath);
        if (fi.Length > _options.MaxFileSizeBytes)
        {
            throw new EraSecurityException(
                virtualPath,
                $"文件 '{virtualPath}' 大小 ({fi.Length} 字节) 超过安全上限 ({_options.MaxFileSizeBytes} 字节)。");
        }
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
}

/// <summary>
/// 可挂载复合虚拟文件系统（工作区沙箱 + 显式授权外部模块挂载 + 可选内存叠加层）：
/// <list type="bullet">
///   <item><description>工作区内路径（如 <c>./utils.ers</c>、<c>../lua/pricing.lua</c>、<c>data/world.erc</c>）严格限制在主工作区根目录内；</description></item>
///   <item><description>未授权的 <c>../../../</c> 逃逸或绝对路径直接抛出 <see cref="EraSecurityException"/>（<c>ERA226</c>）；</description></item>
///   <item><description>需要导入外部库时，宿主通过 <see cref="MountExternal"/> / <see cref="MountExternalDirectory"/> 显式挂载只读命名空间（如 <c>@shared/math.ers</c>）。</description></item>
/// </list>
/// </summary>
public sealed class EraVirtualFileSystem : IEraFileSystem
{
    private readonly IEraFileSystem _root;
    private readonly ConcurrentDictionary<string, IEraFileSystem> _externalMounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _memoryOverlay = new(StringComparer.OrdinalIgnoreCase);

    public bool IsReadOnly => _root.IsReadOnly;

    public IReadOnlyCollection<string> MountedExternalAliases => _externalMounts.Keys.ToArray();

    public EraVirtualFileSystem(IEraFileSystem root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
    }

    /// <summary>创建基于磁盘工作区根目录的只读沙箱虚拟文件系统。</summary>
    public static EraVirtualFileSystem CreateSandboxedDirectory(
        string workspaceRoot,
        bool readOnly = true,
        EraFileSystemOptions? options = null) =>
        new(new EraPhysicalFileSystem(workspaceRoot, readOnly, options));

    /// <summary>创建纯内存沙箱虚拟文件系统（零磁盘访问）。</summary>
    public static EraVirtualFileSystem CreateInMemory(
        bool readOnly = false,
        EraFileSystemOptions? options = null) =>
        new(new EraMemoryFileSystem(readOnly, options));

    /// <summary>显式挂载一个外部只读模块虚拟文件系统到 <c>@alias/...</c> 命名空间。</summary>
    public EraVirtualFileSystem MountExternal(string alias, IEraFileSystem externalFileSystem)
    {
        ArgumentNullException.ThrowIfNull(externalFileSystem);
        string clean = alias.Trim().TrimStart('@');
        if (!EraVirtualPath.IsValidMountAlias(clean))
        {
            throw new ArgumentException($"外部模块别名 '{alias}' 无效（仅允许字母、数字、下划线与连字符）。", nameof(alias));
        }

        _externalMounts[clean] = externalFileSystem;
        return this;
    }

    /// <summary>显式挂载一个物理目录作为只读外部模块（<c>@alias/...</c>），同样受牢笼防穿越与符号链接保护。</summary>
    public EraVirtualFileSystem MountExternalDirectory(
        string alias,
        string physicalDirectory,
        EraFileSystemOptions? options = null) =>
        MountExternal(alias, new EraPhysicalFileSystem(physicalDirectory, readOnly: true, options));

    /// <summary>在工作区上层注入内存叠加文件（例如 LSP 未保存缓冲区或动态生成源码）。</summary>
    public EraVirtualFileSystem SetOverlayFile(string virtualPath, string content)
    {
        string normalized = NormalizePath(virtualPath);
        _memoryOverlay[normalized] = content;
        return this;
    }

    public bool RemoveOverlayFile(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        return _memoryOverlay.TryRemove(normalized, out _);
    }

    public bool HasExternalMount(string alias) =>
        _externalMounts.ContainsKey(alias.Trim().TrimStart('@'));

    public string NormalizePath(string path, string? fromVirtualFile = null)
    {
        if (EraVirtualPath.TryParseExternalModulePath(path, out string alias, out string inner))
        {
            if (!_externalMounts.ContainsKey(alias))
            {
                throw new EraSecurityException(
                    path,
                    $"未授权的外部模块命名空间 '@{alias}'；请在宿主中显式挂载外部模块后方可使用 '{path}'。");
            }

            return $"@{alias}/{inner}";
        }

        // 若当前文件位于某个外部挂载内（@alias/dir/a.ers）且导入了相对路径 ./b.ers，保持在同一个 @alias 牢笼内！
        if (!string.IsNullOrWhiteSpace(fromVirtualFile) &&
            EraVirtualPath.TryParseExternalModulePath(fromVirtualFile, out string fromAlias, out string fromInner) &&
            (path.StartsWith("./", StringComparison.Ordinal) || path.StartsWith("../", StringComparison.Ordinal)))
        {
            string normalizedInner = EraVirtualPath.NormalizeWithinRoot(path, fromInner, path);
            return $"@{fromAlias}/{normalizedInner}";
        }

        return _root.NormalizePath(path, fromVirtualFile);
    }

    public string? ResolveImportPath(string specifier, string? fromVirtualFile = null)
    {
        string normalized = NormalizePath(specifier, fromVirtualFile);
        return EraVirtualPath.ResolveImportCandidates(this, normalized, fromVirtualFile);
    }

    public bool FileExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (_memoryOverlay.ContainsKey(normalized)) return true;
        var (fs, inner) = Route(normalized);
        return fs.FileExists(inner);
    }

    public bool DirectoryExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        var (fs, inner) = Route(normalized);
        return fs.DirectoryExists(inner);
    }

    public string ReadAllText(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (_memoryOverlay.TryGetValue(normalized, out string? overlay)) return overlay;
        var (fs, inner) = Route(normalized);
        return fs.ReadAllText(inner);
    }

    public ValueTask<string> ReadAllTextAsync(string virtualPath, CancellationToken ct = default)
    {
        string normalized = NormalizePath(virtualPath);
        if (_memoryOverlay.TryGetValue(normalized, out string? overlay)) return ValueTask.FromResult(overlay);
        var (fs, inner) = Route(normalized);
        return fs.ReadAllTextAsync(inner, ct);
    }

    public IEnumerable<string> EnumerateFiles(string virtualDirectory = "", string searchPattern = "*", bool recursive = true)
    {
        string normalized = NormalizePath(virtualDirectory);
        if (EraVirtualPath.TryParseExternalModulePath(normalized, out string alias, out string inner))
        {
            var extFs = GetMountOrThrow(alias, normalized);
            return extFs.EnumerateFiles(inner, searchPattern, recursive)
                .Select(p => $"@{alias}/{p}")
                .ToArray();
        }

        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in _root.EnumerateFiles(normalized, searchPattern, recursive))
        {
            set.Add(f);
        }

        string prefix = string.IsNullOrEmpty(normalized) ? string.Empty : normalized + "/";
        foreach (string overlayKey in _memoryOverlay.Keys)
        {
            if (overlayKey.StartsWith('@')) continue;
            if (prefix.Length > 0 && !overlayKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string rel = prefix.Length > 0 ? overlayKey[prefix.Length..] : overlayKey;
            if (!recursive && rel.Contains('/')) continue;
            if (EraVirtualPath.MatchesSearchPattern(Path.GetFileName(rel), searchPattern))
            {
                set.Add(overlayKey);
            }
        }

        return set;
    }

    public void WriteAllText(string virtualPath, string content)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@'))
        {
            throw new EraSecurityException(virtualPath, $"外部挂载模块 '{normalized}' 始终为只读，禁止写入。");
        }

        _root.WriteAllText(normalized, content);
    }

    public ValueTask WriteAllTextAsync(string virtualPath, string content, CancellationToken ct = default)
    {
        string normalized = NormalizePath(virtualPath);
        if (normalized.StartsWith('@'))
        {
            throw new EraSecurityException(virtualPath, $"外部挂载模块 '{normalized}' 始终为只读，禁止写入。");
        }

        return _root.WriteAllTextAsync(normalized, content, ct);
    }

    public string? TryResolvePhysicalPath(string virtualPath)
    {
        try
        {
            string normalized = NormalizePath(virtualPath);
            var (fs, inner) = Route(normalized);
            return fs.TryResolvePhysicalPath(inner);
        }
        catch
        {
            return null;
        }
    }

    private (IEraFileSystem Fs, string InnerPath) Route(string normalizedPath)
    {
        if (EraVirtualPath.TryParseExternalModulePath(normalizedPath, out string alias, out string inner))
        {
            return (GetMountOrThrow(alias, normalizedPath), inner);
        }

        return (_root, normalizedPath);
    }

    private IEraFileSystem GetMountOrThrow(string alias, string attemptedPath)
    {
        if (_externalMounts.TryGetValue(alias, out var fs)) return fs;
        throw new EraSecurityException(
            attemptedPath,
            $"未授权的外部模块命名空间 '@{alias}'；请在宿主中显式挂载外部模块后方可使用 '{attemptedPath}'。");
    }
}
