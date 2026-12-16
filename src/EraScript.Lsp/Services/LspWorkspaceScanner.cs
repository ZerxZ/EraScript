namespace EraScript.Lsp.Services;

/// <summary>项目索引与查找引用使用相同的目录范围。遍历过程中不跟随目录链接。</summary>
internal static class LspWorkspaceScanner
{
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "node_modules", "bin", "obj", ".external", "dist", "out",
    };

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public static IEnumerable<string> Files(IEnumerable<string> roots, CancellationToken cancellationToken = default)
    {
        var pending = new Stack<DirectoryInfo>(roots.Select(root => new DirectoryInfo(root)));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(directory.FullName)) continue;
            foreach (var entry in Entries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is FileInfo)
                {
                    yield return entry.FullName;
                    continue;
                }

                if (entry is not DirectoryInfo child) continue;
                if (!IgnoredDirectoryNames.Contains(child.Name))
                {
                    pending.Push(child);
                    continue;
                }

                if (child.Name.Equals("dist", StringComparison.OrdinalIgnoreCase))
                    foreach (string file in GeneratedMetadata(child)) yield return file;
            }
        }
    }

    // dist 中只读工作台导出的顶层声明，不索引产物内的 Era 源文件。
    private static IEnumerable<string> GeneratedMetadata(DirectoryInfo output) =>
        Entries(output).OfType<DirectoryInfo>()
            .Where(directory => directory.Name.Equals("meta", StringComparison.OrdinalIgnoreCase))
            .SelectMany(Entries).OfType<FileInfo>()
            .Where(file => file.Name.EndsWith(".meta.lua", StringComparison.OrdinalIgnoreCase))
            .Select(file => file.FullName);

    private static FileSystemInfo[] Entries(DirectoryInfo directory)
    {
        try
        {
            return directory.GetFileSystemInfos("*", Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件监听事件与扫描可能交错，单个已删除或不可访问的目录不影响其他目录。
            return [];
        }
    }

    public static bool IsHostSource(string path)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        string normalized = path.Replace('\\', '/');
        return !normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("/src/EraScript/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("/src/EraScript.Generators/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("/src/EraScript.Lsp/", StringComparison.OrdinalIgnoreCase);
    }
}
