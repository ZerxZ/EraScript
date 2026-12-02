using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.LuaInterop;
using EraScript.Semantics;

namespace EraScript.Workspace;

public sealed partial class EraWorkspace
{
    private static (List<int> OrderedIndices, Dictionary<string, List<EraDiagnostic>> CycleDiagsByPath)
        OrderBatchByDependencies(
            List<(BuildInput Input, EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> ParseDiags)> nodes,
            HashSet<string> batchPathSet,
            HashSet<string> knownPaths,
            bool autoIncludeConfigDefaults = false)
    {
        int n = nodes.Count;
        var pathToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < n; i++)
        {
            pathToIndex[nodes[i].Input.VirtualPath] = i;
        }

        // deps[u] = u 依赖的同批节点列表（附带原始声明 Span 供循环依赖精确报错）
        var deps = new List<(int Target, SourceSpan Span)>[n];
        for (int i = 0; i < n; i++) deps[i] = [];

        for (int i = 0; i < n; i++)
        {
            var ast = nodes[i].Ast;
            if (ast is null) continue;
            string curPath = nodes[i].Input.VirtualPath;

            if (autoIncludeConfigDefaults && !HasResetInheritedDefaults(ast))
            {
                var syntheticSpan = new SourceSpan(curPath, 1, 1, 0);
                foreach (string autoPath in FindAncestorAutoDefaultPaths(curPath, batchPathSet))
                {
                    if (pathToIndex.TryGetValue(autoPath, out int depIdx) && depIdx != i)
                    {
                        deps[i].Add((depIdx, syntheticSpan));
                    }
                }
            }

            foreach (var decl in ast.Declarations)
            {
                string? rawRef = decl switch
                {
                    ImportDecl imp => imp.ModulePath,
                    IncludeDecl inc => inc.Path,
                    _ => null,
                };
                if (rawRef is null) continue;

                string? resolved = ResolveModuleVirtualPath(curPath, rawRef, knownPaths);
                if (resolved is not null && batchPathSet.Contains(resolved) && pathToIndex.TryGetValue(resolved, out int depIdx))
                {
                    deps[i].Add((depIdx, decl.Span));
                }
            }
        }

        // 1. DFS 三色检测循环依赖（ERA220），同时标记回边避免拓扑排序死锁
        var state = new int[n]; // 0=未访问, 1=访问中, 2=已完成
        var stack = new List<int>();
        var brokenEdges = new HashSet<(int From, int To)>();
        var cycleDiagsByPath = new Dictionary<string, List<EraDiagnostic>>(StringComparer.OrdinalIgnoreCase);

        void Dfs(int u)
        {
            state[u] = 1;
            stack.Add(u);
            foreach (var (v, span) in deps[u])
            {
                if (state[v] == 1)
                {
                    brokenEdges.Add((u, v));
                    int startIdx = stack.IndexOf(v);
                    var cycleNames = stack.Skip(startIdx).Select(i => nodes[i].Input.VirtualPath).Append(nodes[v].Input.VirtualPath);
                    string fromPath = nodes[u].Input.VirtualPath;
                    if (!cycleDiagsByPath.TryGetValue(fromPath, out var list))
                    {
                        list = [];
                        cycleDiagsByPath[fromPath] = list;
                    }

                    list.Add(new EraDiagnostic(
                        "ERA220",
                        DiagnosticSeverity.Error,
                        $"检测到循环模块依赖：{string.Join(" -> ", cycleNames)}。",
                        span));
                }
                else if (state[v] == 0)
                {
                    Dfs(v);
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[u] = 2;
        }

        for (int i = 0; i < n; i++)
        {
            if (state[i] == 0) Dfs(i);
        }

        // 2. Kahn 拓扑排序（依赖在前、使用方在后，平局时严格保持原始入队顺序）
        var inDegree = new int[n];
        var dependents = new List<int>[n];
        for (int i = 0; i < n; i++) dependents[i] = [];

        for (int u = 0; u < n; u++)
        {
            var seen = new HashSet<int>();
            foreach (var (v, _) in deps[u])
            {
                if (brokenEdges.Contains((u, v)) || !seen.Add(v)) continue;
                dependents[v].Add(u);
                inDegree[u]++;
            }
        }

        var ready = new PriorityQueue<int, int>();
        for (int i = 0; i < n; i++)
        {
            if (inDegree[i] == 0) ready.Enqueue(i, i);
        }

        var ordered = new List<int>(n);
        while (ready.Count > 0)
        {
            int cur = ready.Dequeue();
            ordered.Add(cur);
            foreach (int next in dependents[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0) ready.Enqueue(next, next);
            }
        }

        if (ordered.Count < n)
        {
            var emitted = new HashSet<int>(ordered);
            for (int i = 0; i < n; i++)
            {
                if (!emitted.Contains(i)) ordered.Add(i);
            }
        }

        return (ordered, cycleDiagsByPath);
    }

    private Dictionary<string, EraModuleExports> BuildFileImportMap(
        string currentVirtualPath,
        string boundaryVirtualPath,
        EraScriptFile ast,
        Dictionary<string, EraModuleExports> compiledExports,
        IEraFileSystem? fileSystem)
    {
        var map = new Dictionary<string, EraModuleExports>(StringComparer.OrdinalIgnoreCase);
        var knownKeys = new HashSet<string>(compiledExports.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (var decl in ast.Declarations)
        {
            if (decl is not ImportDecl imp) continue;
            string? resolved = ResolveModuleVirtualPath(currentVirtualPath, imp.ModulePath, knownKeys);
            if (resolved is not null && compiledExports.TryGetValue(resolved, out var mod))
            {
                map[imp.ModulePath] = mod;
                map[resolved] = mod;
                continue;
            }

            // 未在工作台编译队列中的工作区内 .lua 或已挂载外部模块（@alias/...）：通过沙箱 VFS 自动推导/编译导出！
            if (fileSystem is not null)
            {
                try
                {
                    string? vfsResolved = fileSystem.ResolveImportPath(imp.ModulePath, boundaryVirtualPath);
                    if (vfsResolved is null) continue;

                    if (compiledExports.TryGetValue(vfsResolved, out var cachedMod))
                    {
                        map[imp.ModulePath] = cachedMod;
                        map[vfsResolved] = cachedMod;
                        continue;
                    }

                    if (vfsResolved.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                    {
                        string luaSrc = fileSystem.ReadAllText(vfsResolved);
                        var luaExports = LuaAnnotationLoader.AnalyzeModule(luaSrc, vfsResolved, Compiler.Catalog);
                        compiledExports[vfsResolved] = luaExports;
                        map[imp.ModulePath] = luaExports;
                        map[vfsResolved] = luaExports;
                    }
                    else if (vfsResolved.StartsWith('@') &&
                             vfsResolved.EndsWith(".ers", StringComparison.OrdinalIgnoreCase))
                    {
                        string extSrc = fileSystem.ReadAllText(vfsResolved);
                        var extCompiled = Compiler.Compile(
                            extSrc,
                            vfsResolved,
                            useCache: false,
                            fileSystem: fileSystem,
                            enforceWorkspaceBoundary: Options.EnforceWorkspaceImportBoundary);
                        if (extCompiled.TypeInfo is not null)
                        {
                            compiledExports[vfsResolved] = extCompiled.TypeInfo.Exports;
                            map[imp.ModulePath] = extCompiled.TypeInfo.Exports;
                            map[vfsResolved] = extCompiled.TypeInfo.Exports;
                        }
                    }
                }
                catch (EraSecurityException)
                {
                    // 越界或未授权外部模块交由 EraTypeChecker 统一产出 ERA226 诊断
                }
            }
        }

        return map;
    }


    private static string? ResolveModuleVirtualPath(string fromVirtualPath, string rawSpecifier, HashSet<string> knownPaths)
    {
        string spec = rawSpecifier.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(spec)) return null;

        var candidates = new List<string>();
        if (spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
        {
            string? dir = Path.GetDirectoryName(fromVirtualPath.Replace('\\', '/'))?.Replace('\\', '/');
            string combined = string.IsNullOrEmpty(dir) ? spec : $"{dir}/{spec}";
            candidates.Add(NormalizeVirtualPath(combined));
        }
        else
        {
            string normalized = NormalizeVirtualPath(spec);
            candidates.Add(normalized);

            // @base/<path> 映射到本体工作区根路径 <path>，确保 Mod 导入 @base/... 时正确参与拓扑排序并复用已链接的本体导出
            if (normalized.StartsWith("@base/", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(normalized["@base/".Length..]);
            }

            // 也支持同目录下无 "./" 前缀的相对引用（如 include "base_defaults.erc"）
            string? dir = Path.GetDirectoryName(fromVirtualPath.Replace('\\', '/'))?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(dir))
            {
                candidates.Add(NormalizeVirtualPath($"{dir}/{spec}"));
            }
        }

        foreach (string cand in candidates)
        {
            if (knownPaths.Contains(cand)) return cand;
            foreach (string ext in new[] { ".ers", ".erc", ".erk" })
            {
                string withExt = cand + ext;
                if (knownPaths.Contains(withExt)) return withExt;
            }
        }

        return null;
    }

    private static string NormalizeVirtualPath(string path)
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
