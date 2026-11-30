using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;

namespace EraScript.Workspace;

/// <summary>
/// Xmake 风格文件路径通配符匹配器：支持 <c>**</c>（跨任意层目录）、<c>*</c>（单层通配）与 <c>?</c>（单字符），
/// 统一使用 <c>/</c> 分隔符并自动过滤 EraScript 支持的源码后缀（<c>.erc</c> / <c>.ers</c> / <c>.erk</c>）。
/// </summary>
public static class EraGlobMatcher
{
    public static Regex CompileGlob(string pattern)
    {
        string norm = NormalizePattern(pattern);
        var sb = new StringBuilder(norm.Length * 2 + 4);
        sb.Append('^');

        int i = 0;
        while (i < norm.Length)
        {
            if (norm[i] == '/' && i + 3 < norm.Length && norm[i + 1] == '*' && norm[i + 2] == '*' && norm[i + 3] == '/')
            {
                sb.Append("(?:/|/.+/)");
                i += 4;
                continue;
            }

            if (i == 0 && norm.Length >= 3 && norm[0] == '*' && norm[1] == '*' && norm[2] == '/')
            {
                sb.Append("(?:.+/)?");
                i += 3;
                continue;
            }

            if (norm[i] == '/' && i + 2 == norm.Length - 1 && norm[i + 1] == '*' && norm[i + 2] == '*')
            {
                sb.Append("(?:/.*)?");
                i += 3;
                continue;
            }

            if (norm[i] == '*' && i + 1 < norm.Length && norm[i + 1] == '*')
            {
                sb.Append(".*");
                i += 2;
                continue;
            }

            if (norm[i] == '*')
            {
                sb.Append("[^/]*");
                i++;
                continue;
            }

            if (norm[i] == '?')
            {
                sb.Append("[^/]");
                i++;
                continue;
            }

            sb.Append(Regex.Escape(norm[i].ToString()));
            i++;
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static bool IsMatch(string relativePath, string pattern)
    {
        string normPath = NormalizePattern(relativePath);
        return CompileGlob(pattern).IsMatch(normPath);
    }

    public static bool HasWildcard(string pattern) =>
        pattern.IndexOfAny(['*', '?']) >= 0;

    /// <summary>
    /// 按声明顺序求值一组 <c>add_files</c> / <c>remove_files</c> 规则，返回最终命中的（完整路径, 相对虚拟路径）有序列表。
    /// </summary>
    public static IReadOnlyList<(string FullPath, string VirtualPath)> ResolveFiles(
        string baseDirectory,
        IEnumerable<(bool IsRemove, string Pattern, string OriginDirectory)> operations)
    {
        string rootDir = Path.GetFullPath(baseDirectory);
        var selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // virtualPath -> fullPath
        List<(string FullPath, string VirtualPath)>? allFilesCache = null;

        List<(string FullPath, string VirtualPath)> GetAllSupportedFiles()
        {
            if (allFilesCache is not null) return allFilesCache;
            allFilesCache = [];
            if (!Directory.Exists(rootDir)) return allFilesCache;

            foreach (string full in Directory.EnumerateFiles(rootDir, "*.*", SearchOption.AllDirectories))
            {
                if (!EraFileKindExtensions.IsSupportedExtension(full)) continue;
                string rel = Path.GetRelativePath(rootDir, full).Replace('\\', '/');
                allFilesCache.Add((full, rel));
            }

            allFilesCache.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.VirtualPath, b.VirtualPath));
            return allFilesCache;
        }

        foreach (var (isRemove, rawPattern, originDir) in operations)
        {
            string pattern = rawPattern.Trim();
            if (string.IsNullOrEmpty(pattern)) continue;

            // 将相对于 originDir 的模式换算到 rootDir 相对路径空间
            string effectivePattern = RebasePattern(rootDir, originDir, pattern);

            if (!isRemove && !HasWildcard(pattern))
            {
                string candidate = Path.IsPathRooted(pattern)
                    ? Path.GetFullPath(pattern)
                    : Path.GetFullPath(Path.Combine(originDir, pattern));

                if (File.Exists(candidate))
                {
                    string rel = Path.GetRelativePath(rootDir, candidate).Replace('\\', '/');
                    selected[rel] = candidate;
                    continue;
                }

                if (Directory.Exists(candidate))
                {
                    effectivePattern = NormalizePattern(Path.GetRelativePath(rootDir, candidate)) + "/**/*";
                }
            }

            var regex = CompileGlob(effectivePattern);
            if (!isRemove)
            {
                foreach (var (full, rel) in GetAllSupportedFiles())
                {
                    if (regex.IsMatch(rel))
                    {
                        selected[rel] = full;
                    }
                }
            }
            else
            {
                var toRemove = selected.Keys.Where(rel => regex.IsMatch(rel)).ToList();
                foreach (string key in toRemove)
                {
                    selected.Remove(key);
                }
            }
        }

        return selected
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Value, kv.Key))
            .ToList();
    }

    private static string RebasePattern(string rootDir, string originDir, string pattern)
    {
        string norm = NormalizePattern(pattern);
        string fullOrigin = Path.GetFullPath(originDir);
        if (string.Equals(rootDir, fullOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return norm;
        }

        string relPrefix = NormalizePattern(Path.GetRelativePath(rootDir, fullOrigin));
        if (string.IsNullOrEmpty(relPrefix) || relPrefix == ".")
        {
            return norm;
        }

        return $"{relPrefix}/{norm}";
    }

    private static string NormalizePattern(string path)
    {
        string s = path.Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal))
        {
            s = s[2..];
        }

        return s.TrimEnd('/');
    }
}
