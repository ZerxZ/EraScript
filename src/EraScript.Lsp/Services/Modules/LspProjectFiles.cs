using System.Text.Json;
using EraScript.FileSystem;
using EraScript.Modding;

namespace EraScript.Lsp.Services.Modules;

/// <summary>物理路径标识编辑器缓冲区，虚拟路径保留相对导入所需的挂载位置。</summary>
internal readonly record struct ModulePath(string Physical, string Virtual);

/// <summary>一次查询只使用一个工作区根和挂载表。磁盘文件与未保存文档都必须先通过 VFS 映射。</summary>
internal sealed class LspProjectFiles
{
    private readonly IReadOnlyDictionary<string, string> _open;

    public string Root { get; }
    public ModulePath Entry { get; }
    public EraVirtualFileSystem FileSystem { get; }

    public LspProjectFiles(string filePath, IEnumerable<string> roots, IReadOnlyDictionary<string, string> mounts,
        IReadOnlyDictionary<string, string> open)
    {
        Root = FindRoot(filePath, roots);
        Entry = new(filePath, Path.GetRelativePath(Root, filePath).Replace('\\', '/'));
        _open = open;
        FileSystem = EraVirtualFileSystem.CreateSandboxedDirectory(Root);
        foreach (var (alias, directory) in mounts)
        {
            string full = Path.GetFullPath(directory, Root);
            if (Directory.Exists(full)) FileSystem.MountExternalDirectory(alias, full);
        }

        string mods = Path.Combine(Root, "mods");
        if (Directory.Exists(mods)) MountMods(mods);
    }

    private static string FindRoot(string file, IEnumerable<string> roots)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? best = null;
        foreach (var root in roots)
        {
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (file.StartsWith(prefix, comparison) && (best is null || root.Length > best.Length))
                best = root;
        }

        return best ?? Path.GetDirectoryName(file)!;
    }

    private void MountMods(string directory)
    {
        try
        {
            foreach (var mod in EraModManager.DiscoverModsFromDirectory(directory))
                if (!FileSystem.HasExternalMount(mod.MountAlias))
                    FileSystem.MountExternal(mod.MountAlias, mod.FileSystem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            // 编辑中的清单可能暂时不完整，保留已经挂载的目录。
        }
    }

    public ModulePath? Resolve(ModulePath from, string specifier, Action<string>? observe = null)
    {
        try
        {
            foreach (string candidate in ImportCandidates.ForFileSystem(FileSystem, specifier, from.Virtual))
            {
                string? path = FileSystem.TryResolvePhysicalPath(candidate);
                if (path is null) continue;
                // 文件创建后，之前未命中的高优先级候选也可能取代当前目标。
                observe?.Invoke(path);
                if (_open.ContainsKey(path) || FileSystem.FileExists(candidate))
                    return new(path, candidate);
            }
        }
        catch (EraSecurityException)
        {
            // 类型检查器负责在原始 import 或 includes 位置产生 ERA226。
        }
        return null;
    }

    public string? Read(ModulePath module)
    {
        if (_open.TryGetValue(module.Physical, out var text)) return text;
        try
        {
            return FileSystem.ReadAllText(module.Virtual);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // 资源和配置目录遵循同一条 VFS 边界，最近的同名清单优先。
    public T? NearestManifest<T>(string name, Dictionary<string, T?> cache,
        Func<string, T> parse) where T : class
    {
        string directory = Path.GetDirectoryName(Entry.Virtual)?.Replace('\\', '/') ?? "";
        while (true)
        {
            string candidate = directory.Length == 0 ? name : $"{directory}/{name}";
            string? path = FileSystem.TryResolvePhysicalPath(candidate);
            if (path == null) return null;
            if (cache.TryGetValue(path, out var cached)) return cached;
            try
            {
                if (_open.ContainsKey(path) || FileSystem.FileExists(candidate))
                {
                    string? json = Read(new(path, candidate));
                    return cache[path] = json == null ? null : parse(json);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                UnauthorizedAccessException)
            {
                // 正在编辑的清单可能暂时无效；不能回退到另一个项目的同名键。
                return cache[path] = null;
            }
            if (directory.Length == 0) return null;
            int slash = directory.LastIndexOf('/');
            directory = slash < 0 ? "" : directory[..slash];
        }
    }

    public IReadOnlyList<string> ListDirectory(string prefix)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string directory = FileSystem.NormalizePath(prefix.Length == 0 ? "./" : prefix, Entry.Virtual);
            string? physical = FileSystem.TryResolvePhysicalPath(directory);
            if (physical is null) return [];

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Directory.Exists(physical))
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(physical))
                    Add(Path.GetFileName(path), Directory.Exists(path));
            }

            string start = Path.EndsInDirectorySeparator(physical) ? physical : physical + Path.DirectorySeparatorChar;
            foreach (string path in _open.Keys)
            {
                if (!path.StartsWith(start, comparison)) continue;
                string relative = path[start.Length..];
                int slash = relative.IndexOf(Path.DirectorySeparatorChar);
                Add(slash < 0 ? relative : relative[..slash], slash >= 0);
            }

            void Add(string name, bool isDirectory)
            {
                string child = directory.Length == 0 ? name : directory.TrimEnd('/') + "/" + name;
                string? path = FileSystem.TryResolvePhysicalPath(child);
                if (path is null || path.Equals(Entry.Physical, comparison)) return;
                names.Add(isDirectory ? name + "/" : name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录已删除或不可访问。
        }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
