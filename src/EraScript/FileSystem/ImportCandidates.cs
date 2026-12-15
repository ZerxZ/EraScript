namespace EraScript.FileSystem;

/// <summary>同一份候选顺序供工作台、VFS 和编辑器使用。枚举在首个命中处停止。</summary>
internal static class ImportCandidates
{
    private static readonly string[] Extensions = [".ers", ".lua", ".erc", ".erk"];

    public static IEnumerable<string> ForFileSystem(IEraFileSystem fileSystem, string specifier, string? from)
    {
        string normalized = fileSystem.NormalizePath(specifier, from);
        return Enumerate(normalized, specifier, from, mapBaseToRoot: false);
    }

    public static string? FindInProject(string specifier, string from, IReadOnlySet<string> files)
    {
        try
        {
            // 批次只能查找已登记的源码。未挂载的 @base 也可以指向同一批次的本体文件。
            string path = NormalizeProjectPath(specifier, from);
            return Enumerate(path, specifier, from, mapBaseToRoot: true).FirstOrDefault(files.Contains);
        }
        catch (EraSecurityException)
        {
            // 不为非法路径创建依赖边。类型检查器会在声明处报告诊断。
            return null;
        }
    }

    private static string NormalizeProjectPath(string specifier, string from)
    {
        if (EraVirtualPath.TryParseExternalModulePath(specifier, out var alias, out var inner))
            return $"@{alias}/{inner}";

        return EraVirtualPath.NormalizeMountedRelativePath(specifier, from)
            ?? EraVirtualPath.NormalizeWithinRoot(specifier, from);
    }

    public static bool IsRelative(string specifier)
    {
        string path = specifier.Replace('\\', '/').Trim();
        return path == ".." || path.StartsWith("./", StringComparison.Ordinal) ||
            path.StartsWith("../", StringComparison.Ordinal);
    }

    private static IEnumerable<string> Enumerate(string path, string specifier, string? from, bool mapBaseToRoot)
    {
        if (path.Length == 0) yield break;
        foreach (var candidate in WithExtensions(path)) yield return candidate;

        if (path.StartsWith('@'))
        {
            if (mapBaseToRoot && path.StartsWith("@base/", StringComparison.OrdinalIgnoreCase))
                foreach (var candidate in WithExtensions(path["@base/".Length..])) yield return candidate;
            yield break;
        }

        // ./ 和 ../ 已经相对于来源目录规范化，不能再次拼接目录。
        if (IsRelative(specifier) || string.IsNullOrEmpty(from)) yield break;
        string source = from.Replace('\\', '/').TrimStart('/');
        int slash = source.LastIndexOf('/');
        if (slash < 0) yield break;
        foreach (var candidate in WithExtensions(source[..(slash + 1)] + path)) yield return candidate;
    }

    public static IEnumerable<string> WithExtensions(string path)
    {
        yield return path;
        foreach (var extension in Extensions) yield return path + extension;
    }
}
