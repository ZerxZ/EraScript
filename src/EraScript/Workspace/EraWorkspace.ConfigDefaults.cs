using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Workspace;

public sealed partial class EraWorkspace
{
    private static bool IsAutoDefaultsConfigFile(string virtualPath)
    {
        string fileName = Path.GetFileName(virtualPath.Replace('\\', '/'));
        return fileName.Equals("_defaults.erc", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("defaults.erc", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasResetInheritedDefaults(EraScriptFile ast) =>
        ast.Declarations.Any(d => d is DefaultsDecl { ResetInherited: true });

    private static void AppendDefaultsEntries(List<ConfigEntry> target, DefaultsDecl def)
    {
        if (def.ResetInherited) target.Clear();
        foreach (var e in def.Entries)
        {
            target.Add(def.TargetKind is not null && e.TargetKind is null
                ? e with { TargetKind = def.TargetKind }
                : e);
        }
    }

    /// <summary>
    /// 按由外向内（根目录 → 祖先目录 → 当前目录）顺序查找适用于 <paramref name="virtualPath"/> 的约定默认文件
    /// （<c>_defaults.erc</c> / <c>defaults.erc</c>）。若当前文件本身就是默认文件，则只继承严格更外层的祖先目录默认文件，天然无环。
    /// </summary>
    private static List<string> FindAncestorAutoDefaultPaths(string virtualPath, IReadOnlySet<string> knownPaths)
    {
        var result = new List<string>();
        string normalized = NormalizeVirtualPath(virtualPath);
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

    private static (List<ConfigEntry> AllInherited, List<ConfigEntry> ExplicitInherited) CollectInheritedDefaults(
        string currentVirtualPath,
        EraScriptFile ast,
        Dictionary<string, List<ConfigEntry>> resolvedConfigDefaults,
        Dictionary<string, List<ConfigEntry>> ownConfigDefaults,
        HashSet<string> resetConfigDefaultsPaths,
        bool autoIncludeConfigDefaults)
    {
        var inherited = new List<ConfigEntry>();
        var explicitInherited = new List<ConfigEntry>();
        var knownKeys = new HashSet<string>(resolvedConfigDefaults.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string k in ownConfigDefaults.Keys) knownKeys.Add(k);
        foreach (string r in resetConfigDefaultsPaths) knownKeys.Add(r);

        var mergedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 若未在当前文件内显式调用 no_auto_defaults()，先按祖先 → 子目录自动继承 _defaults.erc / defaults.erc
        //    每个祖先仅取其自身声明（含其显式 includes），确保多级目录叠加时绝不重复应用外层条目。
        if (autoIncludeConfigDefaults && !HasResetInheritedDefaults(ast))
        {
            foreach (string autoPath in FindAncestorAutoDefaultPaths(currentVirtualPath, knownKeys))
            {
                if (resetConfigDefaultsPaths.Contains(autoPath))
                {
                    inherited.Clear();
                }

                if (mergedPaths.Add(autoPath) && ownConfigDefaults.TryGetValue(autoPath, out var autoEntries))
                {
                    inherited.AddRange(autoEntries);
                }
            }
        }

        // 2. 合并显式 includes(...) / include "..."（自动跳过已在祖先继承中合入的重复路径）
        foreach (var decl in ast.Declarations)
        {
            if (decl is not IncludeDecl inc) continue;
            string? resolved = ResolveModuleVirtualPath(currentVirtualPath, inc.Path, knownKeys);
            if (resolved is not null && mergedPaths.Add(resolved) && resolvedConfigDefaults.TryGetValue(resolved, out var entries))
            {
                inherited.AddRange(entries);
                explicitInherited.AddRange(entries);
            }
        }

        return (inherited, explicitInherited);
    }


    private static Dictionary<string, EraType> CollectFileConstTypes(EraScriptFile ast)
    {
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var d in ast.Declarations)
        {
            if (d is TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v })
            {
                map[v.Name] = HostTypeCatalog.InferStaticConfigExprType(v.Initializer, map);
            }
        }

        return map;
    }

    private static List<ConfigEntry> ResolveEntityExtendsEntries(
        (string Kind, string Key) target,
        Dictionary<(string Kind, string Key), (ConfigDecl Decl, string Path, List<ConfigEntry> Defaults)> allEntities,
        Dictionary<string, List<EraDiagnostic>> diagsByPath)
    {
        var result = new List<ConfigEntry>();
        var visited = new HashSet<(string Kind, string Key)> { target };
        var cur = allEntities[target];

        while (true)
        {
            var extEntry = cur.Decl.Entries.LastOrDefault(e => e.Key == "extends" && e.Value is StringLiteralExpr);
            if (extEntry?.Value is not StringLiteralExpr baseKeyLit) break;

            var baseKey = (target.Kind, baseKeyLit.Value);
            if (!visited.Add(baseKey))
            {
                AddWorkspaceDiag(diagsByPath, cur.Path, new EraDiagnostic(
                    "ERA229",
                    DiagnosticSeverity.Error,
                    $"配置实体 {target.Kind}(\"{target.Key}\") 检测到循环继承 extends(\"{baseKeyLit.Value}\")。",
                    extEntry.Span));
                break;
            }

            if (!allEntities.TryGetValue(baseKey, out var baseInfo))
            {
                AddWorkspaceDiag(diagsByPath, cur.Path, new EraDiagnostic(
                    "ERA229",
                    DiagnosticSeverity.Error,
                    $"配置实体 {target.Kind}(\"{target.Key}\") 继承了不存在的基类 {target.Kind}(\"{baseKeyLit.Value}\")。",
                    extEntry.Span));
                break;
            }

            // 基类条目插在前面，使子类条目优先覆盖基类
            var baseOwn = baseInfo.Decl.Entries.Where(e => e.Key != "extends").ToList();
            result.InsertRange(0, baseOwn);
            cur = baseInfo;
        }

        return result;
    }

    private static void ValidateWorkspaceConfigIntegrity(
        List<int> orderedIndices,
        List<(BuildInput Input, EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> ParseDiags)> parsedNodes,
        HostTypeCatalog catalog,
        Dictionary<string, List<EraDiagnostic>> diagsByPath)
    {
        var seenEntityKeys = new Dictionary<(string Kind, string Key), string>();
        var seenEntityIds = new Dictionary<(string Kind, int Id), string>();
        var knownCharas = catalog.GetConfigKeys("chara");
        var knownLocations = catalog.GetConfigKeys("location");

        foreach (int idx in orderedIndices)
        {
            var (input, ast, parseDiags) = parsedNodes[idx];
            if (ast is null || parseDiags.Count > 0) continue;

            foreach (var decl in ast.Declarations)
            {
                if (decl is DefaultsDecl def)
                {
                    ValidateConfigEntryCrossRefs(input.VirtualPath, "defaults", def.Entries, knownCharas, knownLocations, diagsByPath);
                    continue;
                }

                if (decl is not ConfigDecl cfg) continue;
                string kindLower = cfg.Kind.ToLowerInvariant();

                if (!string.IsNullOrWhiteSpace(cfg.Key))
                {
                    var entityKey = (kindLower, cfg.Key);
                    if (seenEntityKeys.TryGetValue(entityKey, out var firstPath))
                    {
                        AddWorkspaceDiag(diagsByPath, input.VirtualPath, new EraDiagnostic(
                            "ERA228",
                            DiagnosticSeverity.Error,
                            $"重复声明的配置实体 {cfg.Kind}(\"{cfg.Key}\")（已在 '{firstPath}' 中定义）。",
                            cfg.Span));
                    }
                    else
                    {
                        seenEntityKeys[entityKey] = input.VirtualPath;
                    }
                }

                foreach (var entry in cfg.Entries)
                {
                    if (entry.Key == "extends" && entry.Value is StringLiteralExpr baseLit)
                    {
                        var knownOfKind = catalog.GetConfigKeys(kindLower);
                        if (!knownOfKind.Contains(baseLit.Value))
                        {
                            // 仅在 ResolveEntityExtendsEntries 未报过该精确 Span 时补报（例如重复键实体上的悬空 extends）
                            bool alreadyReported = diagsByPath.TryGetValue(input.VirtualPath, out var existing) &&
                                existing.Any(d => d.Code == "ERA229" && d.Span == entry.Span);
                            if (!alreadyReported)
                            {
                                AddWorkspaceDiag(diagsByPath, input.VirtualPath, new EraDiagnostic(
                                    "ERA229",
                                    DiagnosticSeverity.Error,
                                    $"配置实体 {cfg.Kind}(\"{cfg.Key}\") 继承了不存在的基类 {cfg.Kind}(\"{baseLit.Value}\")。",
                                    entry.Span));
                            }
                        }
                    }
                    else if (entry.Key == "id" && HostTypeCatalog.TryReadConstInt(entry.Value, out int numId))
                    {
                        var idKey = (kindLower, numId);
                        if (seenEntityIds.TryGetValue(idKey, out var firstOwner))
                        {
                            AddWorkspaceDiag(diagsByPath, input.VirtualPath, new EraDiagnostic(
                                "ERA228",
                                DiagnosticSeverity.Error,
                                $"重复的 {cfg.Kind} 数值 ID ({numId})（已在 '{firstOwner}' 中占用）。",
                                entry.Span));
                        }
                        else
                        {
                            seenEntityIds[idKey] = $"{cfg.Kind}(\"{cfg.Key}\")@{input.VirtualPath}";
                        }
                    }
                }

                ValidateConfigEntryCrossRefs(input.VirtualPath, $"{cfg.Kind}(\"{cfg.Key}\")", cfg.Entries, knownCharas, knownLocations, diagsByPath);
            }
        }
    }

    private static void ValidateConfigEntryCrossRefs(
        string virtualPath,
        string ownerLabel,
        IReadOnlyList<ConfigEntry> entries,
        IReadOnlySet<string> knownCharas,
        IReadOnlySet<string> knownLocations,
        Dictionary<string, List<EraDiagnostic>> diagsByPath)
    {
        foreach (var entry in entries)
        {
            if (knownCharas.Count > 0 && entry.Key is "relations" or "add_relations" && entry.Value is ObjectLiteralExpr relObj)
            {
                foreach (var re in relObj.Entries)
                {
                    if (!re.IsSpread && !string.IsNullOrWhiteSpace(re.Key) && !knownCharas.Contains(re.Key))
                    {
                        AddWorkspaceDiag(diagsByPath, virtualPath, new EraDiagnostic(
                            "ERA229",
                            DiagnosticSeverity.Error,
                            $"{ownerLabel} 的 relations 引用了未声明的角色 '{re.Key}'。",
                            re.Span));
                    }
                }
            }
            else if (knownLocations.Count > 0 && entry.Key is "schedule" or "add_schedule" && entry.Value is ObjectLiteralExpr schObj)
            {
                foreach (var se in schObj.Entries)
                {
                    if (!se.IsSpread && se.Value is StringLiteralExpr locLit && !knownLocations.Contains(locLit.Value))
                    {
                        AddWorkspaceDiag(diagsByPath, virtualPath, new EraDiagnostic(
                            "ERA229",
                            DiagnosticSeverity.Error,
                            $"{ownerLabel} 的 schedule 引用了未声明的地点 '{locLit.Value}'。",
                            locLit.Span));
                    }
                }
            }
            else if (knownLocations.Count > 0 && entry.Key is "connections" or "add_connections" && entry.Value is ArrayLiteralExpr connArr)
            {
                foreach (var el in connArr.Elements)
                {
                    if (!el.IsSpread && el.Expression is StringLiteralExpr locLit && !knownLocations.Contains(locLit.Value))
                    {
                        AddWorkspaceDiag(diagsByPath, virtualPath, new EraDiagnostic(
                            "ERA229",
                            DiagnosticSeverity.Error,
                            $"{ownerLabel} 的 connections 引用了未声明的地点 '{locLit.Value}'。",
                            locLit.Span));
                    }
                }
            }
        }
    }

    private static void AddWorkspaceDiag(Dictionary<string, List<EraDiagnostic>> map, string path, EraDiagnostic diag)
    {
        if (!map.TryGetValue(path, out var list))
        {
            list = [];
            map[path] = list;
        }

        list.Add(diag);
    }

    private static void RegisterConfigSymbolsToCatalog(EraScriptFile ast, HostTypeCatalog catalog)
    {
        var constTypes = CollectFileConstTypes(ast);
        foreach (var decl in ast.Declarations)
        {
            if (decl is ConfigDecl cfg)
            {
                catalog.RegisterConfigSchema(cfg, constTypes: constTypes);
            }
        }
    }

}
