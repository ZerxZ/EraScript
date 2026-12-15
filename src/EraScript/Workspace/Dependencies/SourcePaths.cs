using EraScript.Ast;
using EraScript.FileSystem;

namespace EraScript.Workspace.Dependencies;

/// <summary>已知项目文件之间的虚拟路径匹配。实际读取和挂载授权仍由 VFS 负责。</summary>
internal static class SourcePaths
{
    private static bool IsAutoDefaultsConfigFile(string virtualPath)
    {
        string fileName = Path.GetFileName(virtualPath.Replace('\\', '/'));
        return fileName.Equals("_defaults.erc", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("defaults.erc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasResetInheritedDefaults(EraScriptFile ast) =>
        ast.Declarations.Any(d => d is DefaultsDecl { ResetInherited: true });

    /// <summary>
    /// 按由外向内（根目录 → 祖先目录 → 当前目录）顺序查找适用于 <paramref name="virtualPath"/> 的约定默认文件
    /// （<c>_defaults.erc</c> / <c>defaults.erc</c>）。若当前文件本身就是默认文件，则只继承严格更外层的祖先目录默认文件，天然无环。
    /// </summary>
    public static List<string> FindAncestorAutoDefaultPaths(string virtualPath, IReadOnlySet<string> knownPaths)
    {
        var result = new List<string>();
        string normalized = Normalize(virtualPath);
        string? fileDir = Path.GetDirectoryName(normalized)?.Replace('\\', '/');
        if (string.IsNullOrEmpty(fileDir) || fileDir == ".") fileDir = "";
        bool selfIsAutoDefault = IsAutoDefaultsConfigFile(normalized);

        // 构造由外向内的目录前缀链："" -> "data" -> "data/chara"
        var dirChain = new List<string> { "" };
        if (!string.IsNullOrEmpty(fileDir))
        {
            string[] parts = fileDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string acc = "";
            for (int i = 0; i < parts.Length; i++)
            {
                acc = i == 0 ? parts[i] : $"{acc}/{parts[i]}";
                dirChain.Add(acc);
            }
        }

        // 若自身是 _defaults.erc / defaults.erc，仅继承严格更浅的祖先目录（排除同目录，避免 _defaults.erc 与 defaults.erc 互环）
        int maxDirCount = selfIsAutoDefault ? dirChain.Count - 1 : dirChain.Count;
        for (int d = 0; d < maxDirCount; d++)
        {
            string dir = dirChain[d];
            foreach (string name in new[] { "_defaults.erc", "defaults.erc" })
            {
                string candidate = string.IsNullOrEmpty(dir) ? name : $"{dir}/{name}";
                if (!candidate.Equals(normalized, StringComparison.OrdinalIgnoreCase) && knownPaths.Contains(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    public static string? Resolve(string fromVirtualPath, string rawSpecifier, IReadOnlySet<string> knownPaths) =>
        ImportCandidates.FindInProject(rawSpecifier, fromVirtualPath, knownPaths);

    public static string Normalize(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(seg);
        }

        return string.Join('/', stack);
    }
}
