using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

/// <summary>
/// <c>partial</c> 分部类型合并器（同时支持单文件与 <c>EraWorkspace</c> 跨文件合并）：
/// 将同名 <c>partial class</c>、<c>partial interface</c> 与 <c>partial enum</c>（含源代码生成器产出的 <c>.g.ers</c>）
/// 在类型检查与 Lua 代码生成前合并为单一完整 AST 声明，保留每个成员原始 <see cref="SourceSpan"/> 以便精确定位诊断；
/// 若同名类型未全部标记 <c>partial</c>、存在多个主构造函数或存在重名成员，统一报 <c>ERA224</c>。
/// </summary>
public static class EraPartialMerger
{
    public sealed record PartialMergeResult(
        IReadOnlyList<EraScriptFile> Files,
        IReadOnlyList<EraDiagnostic> Diagnostics,
        IReadOnlyDictionary<string, string> MergedTypeOwners);

    public static (EraScriptFile Merged, IReadOnlyList<EraDiagnostic> Diagnostics) MergeSingleFile(EraScriptFile file)
    {
        var res = MergeFiles([file]);
        return (res.Files[0], res.Diagnostics);
    }

    public static PartialMergeResult MergeFiles(IReadOnlyList<EraScriptFile> files) => MergeFiles(files, null);

    internal static PartialMergeResult MergeFiles(IReadOnlyList<EraScriptFile> files, Action<string, string>? onDependency)
    {
        void AddGrouped<T>(Dictionary<string, List<(int FileIdx, int DeclIdx, T Decl)>> groups,
            string key, (int FileIdx, int DeclIdx, T Decl) item)
        {
            if (!groups.TryGetValue(key, out var parts))
                groups[key] = parts = [];
            else if (onDependency is not null && parts[0].FileIdx != item.FileIdx)
            {
                var first = files[parts[0].FileIdx].FilePath;
                var next = files[item.FileIdx].FilePath;
                onDependency(first, next);
                onDependency(next, first);
            }

            parts.Add(item);
        }

        if (files.Count == 0)
        {
            return new PartialMergeResult([], [], new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var diagnostics = new List<EraDiagnostic>();
        var mergedOwners = new Dictionary<string, string>(StringComparer.Ordinal);

        // 收集所有 class / interface / enum 声明位置
        var classes = new Dictionary<string, List<(int FileIdx, int DeclIdx, ClassDecl Decl)>>(StringComparer.Ordinal);
        var interfaces = new Dictionary<string, List<(int FileIdx, int DeclIdx, InterfaceDecl Decl)>>(StringComparer.Ordinal);
        var enums = new Dictionary<string, List<(int FileIdx, int DeclIdx, EnumDecl Decl)>>(StringComparer.Ordinal);

        for (int fi = 0; fi < files.Count; fi++)
        {
            var decls = files[fi].Declarations;
            for (int di = 0; di < decls.Count; di++)
            {
                switch (decls[di])
                {
                    case ClassDecl cls:
                        AddGrouped(classes, cls.Name, (fi, di, cls));
                        break;
                    case InterfaceDecl iface:
                        AddGrouped(interfaces, iface.Name, (fi, di, iface));
                        break;
                    case EnumDecl en:
                        AddGrouped(enums, en.Name, (fi, di, en));
                        break;
                }
            }
        }

        var replacements = new Dictionary<(int FileIdx, int DeclIdx), EraDecl?>();
        var extraImportsByFile = new Dictionary<int, List<ImportDecl>>();

        // 1. 合并 partial class
        foreach (var (name, parts) in classes)
        {
            if (parts.Count <= 1) continue;

            if (!ValidateAllPartial("class", name, parts.Select(p => (p.Decl.IsPartial, p.Decl.Span)), diagnostics))
            {
                continue;
            }

            // 校验最多一个分部声明主构造函数
            var ctorParts = parts.Where(p => p.Decl.PrimaryCtorParams.Count > 0).ToList();
            if (ctorParts.Count > 1)
            {
                for (int i = 1; i < ctorParts.Count; i++)
                {
                    diagnostics.Add(new EraDiagnostic(
                        "ERA224",
                        DiagnosticSeverity.Error,
                        $"分部类 'partial class {name}' 只能在一个分部中声明主构造函数参数。",
                        ctorParts[i].Decl.Span));
                }

                continue;
            }

            var primary = ctorParts.Count == 1
                ? ctorParts[0]
                : PickPrimaryPart(parts, p => files[p.FileIdx].FilePath);

            var mergedAttrs = new List<EraAttribute>();
            var mergedIfaces = new List<string>();
            var seenIfaces = new HashSet<string>(StringComparer.Ordinal);
            var mergedIfaceRefs = new List<EraTypeRef>();
            var mergedMembers = new List<ClassMember>();
            var seenMemberNames = new Dictionary<string, SourceSpan>(StringComparer.Ordinal);
            bool anyExport = false;

            // 先登记主构造函数中的公开/私有属性名，防止分部成员与之重名
            foreach (var cp in primary.Decl.PrimaryCtorParams)
            {
                if (cp.AccessModifier is not null)
                {
                    seenMemberNames[cp.Name] = cp.Span;
                }
            }

            foreach (var part in parts)
            {
                var d = part.Decl;
                if (d.IsExport) anyExport = true;
                mergedAttrs.AddRange(d.Attributes);

                for (int i = 0; i < d.ImplementedInterfaces.Count; i++)
                {
                    string ifaceName = d.ImplementedInterfaces[i];
                    if (seenIfaces.Add(ifaceName))
                    {
                        mergedIfaces.Add(ifaceName);
                        if (d.ImplementedInterfaceRefs is not null && i < d.ImplementedInterfaceRefs.Count)
                        {
                            mergedIfaceRefs.Add(d.ImplementedInterfaceRefs[i]);
                        }
                    }
                }

                foreach (var mem in d.Members)
                {
                    string memName = mem switch
                    {
                        ClassFieldMember f => f.Name,
                        ClassPropertyMember p => p.Name,
                        ClassMethodMember m => m.Name,
                        _ => "",
                    };

                    if (!string.IsNullOrEmpty(memName) && !seenMemberNames.TryAdd(memName, mem.Span))
                    {
                        diagnostics.Add(new EraDiagnostic(
                            "ERA224",
                            DiagnosticSeverity.Error,
                            $"分部类 'partial class {name}' 中存在重复成员 '{memName}'。",
                            mem.Span));
                        continue;
                    }

                    mergedMembers.Add(mem);
                }

                if (part.FileIdx != primary.FileIdx)
                {
                    CollectSecondaryImports(files[part.FileIdx], files[primary.FileIdx].FilePath, primary.FileIdx, extraImportsByFile);
                }
            }

            var mergedClass = primary.Decl with
            {
                Attributes = mergedAttrs,
                IsExport = anyExport,
                ImplementedInterfaces = mergedIfaces,
                ImplementedInterfaceRefs = mergedIfaceRefs.Count > 0 ? mergedIfaceRefs : null,
                Members = mergedMembers,
                IsPartial = true,
            };

            replacements[(primary.FileIdx, primary.DeclIdx)] = mergedClass;
            foreach (var part in parts)
            {
                if (part.FileIdx == primary.FileIdx && part.DeclIdx == primary.DeclIdx) continue;
                replacements[(part.FileIdx, part.DeclIdx)] = null;
            }

            mergedOwners[name] = files[primary.FileIdx].FilePath;
        }

        // 2. 合并 partial interface
        foreach (var (name, parts) in interfaces)
        {
            if (parts.Count <= 1) continue;

            if (!ValidateAllPartial("interface", name, parts.Select(p => (p.Decl.IsPartial, p.Decl.Span)), diagnostics))
            {
                continue;
            }

            var primary = PickPrimaryPart(parts, p => files[p.FileIdx].FilePath);
            var mergedMethods = new List<InterfaceMethodSig>();
            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            bool anyExport = false;

            foreach (var part in parts)
            {
                if (part.Decl.IsExport) anyExport = true;
                foreach (var m in part.Decl.Methods)
                {
                    if (!seenMethods.Add(m.Name))
                    {
                        diagnostics.Add(new EraDiagnostic(
                            "ERA224",
                            DiagnosticSeverity.Error,
                            $"分部接口 'partial interface {name}' 中存在重复方法 '{m.Name}'。",
                            m.Span));
                        continue;
                    }

                    mergedMethods.Add(m);
                }
            }

            replacements[(primary.FileIdx, primary.DeclIdx)] = primary.Decl with
            {
                IsExport = anyExport,
                Methods = mergedMethods,
                IsPartial = true,
            };
            foreach (var part in parts)
            {
                if (part.FileIdx == primary.FileIdx && part.DeclIdx == primary.DeclIdx) continue;
                replacements[(part.FileIdx, part.DeclIdx)] = null;
            }

            mergedOwners[name] = files[primary.FileIdx].FilePath;
        }

        // 3. 合并 partial enum
        foreach (var (name, parts) in enums)
        {
            if (parts.Count <= 1) continue;

            if (!ValidateAllPartial("enum", name, parts.Select(p => (p.Decl.IsPartial, p.Decl.Span)), diagnostics))
            {
                continue;
            }

            var primary = PickPrimaryPart(parts, p => files[p.FileIdx].FilePath);
            var mergedMembers = new List<EnumMemberDecl>();
            var seenMembers = new HashSet<string>(StringComparer.Ordinal);
            bool anyExport = false;

            foreach (var part in parts)
            {
                if (part.Decl.IsExport) anyExport = true;
                foreach (var m in part.Decl.Members)
                {
                    if (!seenMembers.Add(m.Name))
                    {
                        diagnostics.Add(new EraDiagnostic(
                            "ERA224",
                            DiagnosticSeverity.Error,
                            $"分部枚举 'partial enum {name}' 中存在重复成员 '{m.Name}'。",
                            m.Span));
                        continue;
                    }

                    mergedMembers.Add(m);
                }
            }

            replacements[(primary.FileIdx, primary.DeclIdx)] = primary.Decl with
            {
                IsExport = anyExport,
                Members = mergedMembers,
                IsPartial = true,
            };
            foreach (var part in parts)
            {
                if (part.FileIdx == primary.FileIdx && part.DeclIdx == primary.DeclIdx) continue;
                replacements[(part.FileIdx, part.DeclIdx)] = null;
            }

            mergedOwners[name] = files[primary.FileIdx].FilePath;
        }

        if (replacements.Count == 0 && extraImportsByFile.Count == 0)
        {
            return new PartialMergeResult(files, diagnostics, mergedOwners);
        }

        var resultFiles = new List<EraScriptFile>(files.Count);
        for (int fi = 0; fi < files.Count; fi++)
        {
            var orig = files[fi];
            var newDecls = new List<EraDecl>(orig.Declarations.Count);

            if (extraImportsByFile.TryGetValue(fi, out var extraImports))
            {
                var existingImports = new HashSet<(string Path, string Name)>();
                foreach (var d in orig.Declarations)
                {
                    if (d is ImportDecl imp)
                    {
                        foreach (string n in imp.Names) existingImports.Add((imp.ModulePath, n));
                    }
                }

                foreach (var imp in extraImports)
                {
                    var needed = imp.Names.Where(n => existingImports.Add((imp.ModulePath, n))).ToArray();
                    if (needed.Length > 0)
                    {
                        newDecls.Add(imp with { Names = needed });
                    }
                }
            }

            for (int di = 0; di < orig.Declarations.Count; di++)
            {
                if (replacements.TryGetValue((fi, di), out var rep))
                {
                    if (rep is not null) newDecls.Add(rep);
                }
                else
                {
                    newDecls.Add(orig.Declarations[di]);
                }
            }

            resultFiles.Add(orig with { Declarations = newDecls });
        }

        return new PartialMergeResult(resultFiles, diagnostics, mergedOwners);
    }

    private static bool ValidateAllPartial(
        string kind,
        string name,
        IEnumerable<(bool IsPartial, SourceSpan Span)> parts,
        List<EraDiagnostic> diagnostics)
    {
        bool allPartial = true;
        foreach (var (isPartial, span) in parts)
        {
            if (!isPartial)
            {
                allPartial = false;
                diagnostics.Add(new EraDiagnostic(
                    "ERA224",
                    DiagnosticSeverity.Error,
                    $"重复声明 {kind} '{name}'；如需拆分为多处定义或配合源代码生成器扩展，请在所有声明处添加 'partial' 修饰符。",
                    span));
            }
        }

        return allPartial;
    }

    private static T PickPrimaryPart<T>(List<T> parts, Func<T, string> getFilePath)
    {
        foreach (var p in parts)
        {
            string fp = getFilePath(p).Replace('\\', '/');
            if (!fp.StartsWith("generated/", StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return parts[0];
    }

    private static void CollectSecondaryImports(
        EraScriptFile secondaryFile,
        string primaryFilePath,
        int primaryFileIdx,
        Dictionary<int, List<ImportDecl>> extraImportsByFile)
    {
        string primaryFileName = Path.GetFileName(primaryFilePath);
        foreach (var decl in secondaryFile.Declarations)
        {
            if (decl is not ImportDecl imp) continue;
            if (imp.ModulePath.EndsWith(primaryFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!extraImportsByFile.TryGetValue(primaryFileIdx, out var list))
            {
                list = [];
                extraImportsByFile[primaryFileIdx] = list;
            }

            list.Add(imp);
        }
    }
}
