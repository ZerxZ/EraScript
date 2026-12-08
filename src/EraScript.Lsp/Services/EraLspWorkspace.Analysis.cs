using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Lexing;
using EraScript.LuaInterop;
using EraScript.Modding;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;
using EraScript.Workspace;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private EraVirtualFileSystem? BuildVirtualFileSystemForFile(string filePath, out string virtualFilePath)
    {
        string full = Path.GetFullPath(filePath);
        string? workspaceRoot = FindOwningWorkspaceRoot(full);
        if (workspaceRoot is null || !Directory.Exists(workspaceRoot))
        {
            virtualFilePath = Path.GetFileName(full);
            return null;
        }

        virtualFilePath = Path.GetRelativePath(workspaceRoot, full).Replace('\\', '/');
        var vfs = EraVirtualFileSystem.CreateSandboxedDirectory(workspaceRoot, readOnly: true);

        // 1. 挂载宿主/VS Code 配置中显式批准的外部只读模块（@alias/...）
        foreach (var (alias, rawDir) in _externalModules)
        {
            string resolvedDir = Path.IsPathRooted(rawDir)
                ? Path.GetFullPath(rawDir)
                : Path.GetFullPath(Path.Combine(workspaceRoot, rawDir));
            if (Directory.Exists(resolvedDir))
            {
                vfs.MountExternalDirectory(alias, resolvedDir);
            }
        }

        // 2. 若工作区下存在 mods/ 目录，自动挂载合法 Mod 包到 @<modAlias>/... 命名空间，方便 Mod 开发者跨 Mod 智能提示
        string modsDir = Path.Combine(workspaceRoot, "mods");
        if (Directory.Exists(modsDir))
        {
            try
            {
                foreach (var mod in EraModManager.DiscoverModsFromDirectory(modsDir))
                {
                    if (!vfs.HasExternalMount(mod.MountAlias))
                    {
                        vfs.MountExternal(mod.MountAlias, mod.FileSystem);
                    }
                }
            }
            catch
            {
                // 忽略个别损坏的 mod.json
            }
        }

        // 3. 将当前工作区内所有已打开但尚未落盘的编辑器缓冲区叠加到 VFS（编辑 .lua/.ers 实时生效）
        var rootJail = new EraPhysicalFileSystem(workspaceRoot, readOnly: true);
        foreach (var (openPath, openText) in _openDocuments)
        {
            if (rootJail.IsPhysicalPathWithinRoot(openPath))
            {
                string rel = Path.GetRelativePath(workspaceRoot, openPath).Replace('\\', '/');
                try
                {
                    vfs.SetOverlayFile(rel, openText);
                }
                catch
                {
                    // 忽略非法虚拟路径
                }
            }
        }

        return vfs;
    }

    private string? FindOwningWorkspaceRoot(string fullFilePath)
    {
        string? best = null;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string root in _rootFolders)
        {
            string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string withSep = normRoot + Path.DirectorySeparatorChar;
            if (fullFilePath.Equals(normRoot, cmp) || fullFilePath.StartsWith(withSep, cmp))
            {
                if (best is null || normRoot.Length > best.Length)
                {
                    best = normRoot;
                }
            }
        }

        return best ?? Path.GetDirectoryName(fullFilePath);
    }

    private AnalyzedDocument AnalyzeDocumentCore(string uri, string filePath, string text)
    {
        var fileKind = EraFileKindExtensions.FromFilePath(filePath);
        var catalog = BuildCatalogForFile(filePath, text, out bool isBuildScript);
        var vfs = BuildVirtualFileSystemForFile(filePath, out string virtualFilePath);

        var (astForImports, _) = EraParser.Parse(text, filePath, catalog);
        var resolvedImportPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var importedModules = new Dictionary<string, EraModuleExports>(StringComparer.Ordinal);

        if (astForImports is not null)
        {
            string? dir = Path.GetDirectoryName(filePath);
            foreach (var decl in astForImports.Declarations)
            {
                if (decl is not ImportDecl imp) continue;

                string? targetPath = null;
                if (vfs is not null)
                {
                    try
                    {
                        string? vfsResolved = vfs.ResolveImportPath(imp.ModulePath, virtualFilePath);
                        if (vfsResolved is not null)
                        {
                            targetPath = vfs.TryResolvePhysicalPath(vfsResolved);
                        }
                    }
                    catch (EraSecurityException)
                    {
                        // 越界或未授权外部模块：绝不读取磁盘，交由 EraTypeChecker 在导入处产出 ERA226 错误
                        continue;
                    }
                }
                else
                {
                    targetPath = ResolveRelativeModulePath(dir, imp.ModulePath);
                }

                if (targetPath is null) continue;

                resolvedImportPaths[imp.ModulePath] = targetPath;
                var exports = LoadModuleExports(targetPath, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { filePath }, vfs);
                if (exports is not null)
                {
                    importedModules[imp.ModulePath] = exports;
                }
            }
        }

        var compiler = new EraCompiler(catalog)
        {
            DiagnosticOptions = new EraDiagnosticOptions
            {
                EnableInfoHints = EnableInfoHints,
            },
        };

        var compileResult = compiler.Compile(
            text,
            filePath,
            useCache: false,
            importedModules: importedModules.Count > 0 ? importedModules : null,
            fileSystem: vfs,
            enforceWorkspaceBoundary: vfs is not null,
            virtualFilePath: virtualFilePath);

        string[] lines = SplitLines(text);
        return new AnalyzedDocument(
            uri,
            filePath,
            text,
            lines,
            fileKind,
            isBuildScript,
            compileResult,
            catalog,
            resolvedImportPaths,
            importedModules);
    }

    private EraModuleExports? LoadModuleExports(
        string modulePath,
        HashSet<string> visiting,
        EraVirtualFileSystem? activeVfs = null)
    {
        string full = Path.GetFullPath(modulePath);
        if (_exportsCache.TryGetValue(full, out var cached))
        {
            return cached;
        }

        if (!visiting.Add(full))
        {
            return null;
        }

        string? src = GetDocumentText(full);
        if (src is null) return null;

        // 原生 .lua 模块：直接复用升级版 LuaAnnotationLoader.AnalyzeModule（单点真源，免注解也能自动推导多行表、参数与返回类型）
        if (full.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
        {
            var luaExports = LuaAnnotationLoader.AnalyzeModule(src, full);
            _exportsCache[full] = luaExports;
            return luaExports;
        }

        var catalog = BuildCatalogForFile(full, src, out _);
        var (ast, _) = EraParser.Parse(src, full, catalog);
        if (ast is null) return null;

        var nestedVfs = activeVfs ?? BuildVirtualFileSystemForFile(full, out _);
        string? nestedVirtual = null;
        string? owningRoot = FindOwningWorkspaceRoot(full);
        if (owningRoot is not null)
        {
            nestedVirtual = Path.GetRelativePath(owningRoot, full).Replace('\\', '/');
        }

        var nestedImports = new Dictionary<string, EraModuleExports>(StringComparer.Ordinal);
        string? dir = Path.GetDirectoryName(full);
        foreach (var decl in ast.Declarations)
        {
            if (decl is ImportDecl imp)
            {
                string? resolved = null;
                if (nestedVfs is not null && nestedVirtual is not null)
                {
                    try
                    {
                        string? vfsRes = nestedVfs.ResolveImportPath(imp.ModulePath, nestedVirtual);
                        if (vfsRes is not null) resolved = nestedVfs.TryResolvePhysicalPath(vfsRes);
                    }
                    catch (EraSecurityException)
                    {
                        continue;
                    }
                }
                else
                {
                    resolved = ResolveRelativeModulePath(dir, imp.ModulePath);
                }

                if (resolved is not null)
                {
                    var nested = LoadModuleExports(resolved, visiting, nestedVfs);
                    if (nested is not null) nestedImports[imp.ModulePath] = nested;
                }
            }
        }

        var compiler = new EraCompiler(catalog);
        var res = compiler.Compile(
            src,
            full,
            useCache: false,
            importedModules: nestedImports.Count > 0 ? nestedImports : null,
            fileSystem: nestedVfs,
            enforceWorkspaceBoundary: nestedVfs is not null,
            virtualFilePath: nestedVirtual);
        if (res.Ast is not null) _astCache[full] = res.Ast;
        if (res.TypeInfo is not null)
        {
            var exports = AugmentGeneratedPartialExports(res.Ast, res.TypeInfo.Exports);
            _exportsCache[full] = exports;
            return exports;
        }

        return null;
    }

    /// <summary>
    /// 为标记了内置 <c>@AutoSummary</c> / 常见 <c>@AutoSnapshot</c> 的 <c>partial class</c>
    /// 补充静态生成的方法签名，避免跨文件调用 <c>tracker.describe()</c> 时缺少补全或误报。
    /// </summary>
    private static EraModuleExports AugmentGeneratedPartialExports(EraScriptFile? ast, EraModuleExports exports)
    {
        if (ast is null) return exports;
        Dictionary<string, EraType>? updatedTypes = null;

        foreach (var cls in ast.Declarations.OfType<ClassDecl>())
        {
            if (!cls.IsPartial || !exports.NamedTypes.TryGetValue(cls.Name, out var existing) || existing is not ClassType ct)
            {
                continue;
            }

            bool hasAutoSummary = cls.Attributes.Any(a => a.Name == "AutoSummary");
            bool hasAutoSnapshot = cls.Attributes.Any(a => a.Name == "AutoSnapshot");
            if (!hasAutoSummary && !hasAutoSnapshot) continue;

            var members = new Dictionary<string, ClassMemberInfo>(ct.Members, StringComparer.Ordinal);
            if (hasAutoSummary)
            {
                members.TryAdd("describe", new ClassMemberInfo("describe", new FunctionType([], EraType.String), true, false, true, false, false));
            }

            if (hasAutoSnapshot)
            {
                members.TryAdd("to_snapshot", new ClassMemberInfo("to_snapshot", new FunctionType([], EraType.Any), true, false, true, false, false));
                members.TryAdd("snapshot_fields", new ClassMemberInfo("snapshot_fields", new FunctionType([], new ArrayType(EraType.String)), true, false, true, false, false));
            }

            updatedTypes ??= new Dictionary<string, EraType>(exports.NamedTypes, StringComparer.Ordinal);
            updatedTypes[cls.Name] = ct with { Members = members };
        }

        return updatedTypes is null
            ? exports
            : new EraModuleExports(exports.VirtualPath, exports.Values, updatedTypes, exports.ClassDecls, exports.FunctionDecls);
    }

    private HostTypeCatalog BuildCatalogForFile(string filePath, string source, out bool isBuildScript)
    {
        var catalog = HostTypeCatalog.CreateDefault();

        // 1. 零反射注册 CoreStd（Math / Str / Rng）
        EraMathModule.RegisterToCatalog(catalog);
        EraStrModule.RegisterToCatalog(catalog);
        EraRngModule.RegisterToCatalog(catalog);

        // 2. 注入工作区 .erc 索引（角色、素質、标志等）
        if (catalog.NamedTypes.TryGetValue("Chara", out var charaType))
        {
            foreach (var (key, _) in _charas)
            {
                catalog.RegisterGlobal(key, charaType);
            }
        }

        foreach (var (_, info) in _talents)
        {
            if (info.TalentDefinition is not null)
            {
                catalog.RegisterTalent(info.TalentDefinition);
            }
        }

        // 3. 注入工作区 C# [EraModule] / [EraGlobal] / [EraHostType] 绑定
        foreach (var (k, v) in _csharpHostTypes)
        {
            if (!catalog.NamedTypes.ContainsKey(k)) catalog.RegisterType(k, v);
        }

        foreach (var (k, v) in _csharpHostGlobals)
        {
            if (!catalog.Globals.ContainsKey(k)) catalog.RegisterGlobal(k, v);
        }

        // 4. 向上查找最近的 .luarc.json 并加载原生 Lua 生态类型（支持 lua_interop 示例等）
        string? nearestLuaRc = FindNearestLuaRc(filePath);
        if (nearestLuaRc is not null)
        {
            try
            {
                catalog.LoadFromLuaRc(nearestLuaRc, loadStdLib: true);
            }
            catch
            {
                // 忽略损坏的 .luarc.json
            }
        }

        // 5. 加载工作区自动生成的 *.meta.lua
        foreach (string metaPath in _workspaceMetaLuaFiles)
        {
            try
            {
                catalog.LoadLuaFile(metaPath);
            }
            catch
            {
                // 忽略个别解析失败
            }
        }

        // 6. 若为 build.ers 或源代码生成器脚本，自动注册 Xmake 构建 DSL 与强类型 GeneratorContext
        isBuildScript = LooksLikeBuildOrGeneratorScript(filePath, source);
        if (isBuildScript)
        {
            RegisterBuildAndGeneratorDsl(catalog);
        }

        // 6.5 若为 mod.erc，自动注册由 [EraConfig("mod")] 源生成器产出的完整 mod 清单描述符，消除 ERA217 并启用完整动词补全与悬停
        if (Path.GetFileName(filePath).Equals("mod.erc", StringComparison.OrdinalIgnoreCase))
        {
            EraModManifest.RegisterToCatalog(catalog);
        }

        // 6.6 应用嵌入式宿主注入的自定义配置块/模块（如 [EraConfig] 生成的 RegisterToCatalog）
        ConfigureCatalog?.Invoke(catalog);

        // 7. 常用舞台演出全局函数补充
        RegisterCommonStageGlobals(catalog);

        return catalog;
    }

    private static void RegisterCommonStageGlobals(HostTypeCatalog catalog)
    {
        void RegisterIfMissing(string name, EraType type)
        {
            if (!catalog.Globals.ContainsKey(name))
            {
                catalog.RegisterGlobal(name, type);
            }
        }

        RegisterIfMissing("bgm", new FunctionType([("track", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("sfx", new FunctionType([("sound", EraType.String, false)], EraType.Void));
        RegisterIfMissing("se", new FunctionType([("clip", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("bg", new FunctionType([("image", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void));
        RegisterIfMissing("camera_zoom", new FunctionType([("scale", EraType.Float, false), ("duration", EraType.Float, true)], EraType.Void));
    }

    private static void RegisterBuildAndGeneratorDsl(HostTypeCatalog catalog)
    {
        EraWorkspaceModule.RegisterToCatalog(catalog);
        EraBuildDslGlobals.RegisterToCatalog(catalog);
        EraBuildDslGlobals.RegisterConstantsToCatalog(catalog);

        var genConfigType = new HostObjectType(
            "GeneratorConfigInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["kind"] = EraType.String,
                ["key"] = EraType.String,
                ["file"] = EraType.String,
                ["fields"] = new HostObjectType("ConfigFields", new Dictionary<string, EraType>(), AllowDynamicMembers: true),
            });

        var genClassType = new HostObjectType(
            "GeneratorClassInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_partial"] = EraType.Bool,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["attributes"] = new ArrayType(EraType.String),
                ["fields"] = new ArrayType(EraType.String),
                ["methods"] = new ArrayType(EraType.String),
            });

        var genEnumType = new HostObjectType(
            "GeneratorEnumInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_partial"] = EraType.Bool,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["members"] = new ArrayType(EraType.String),
            });

        var genFnType = new HostObjectType(
            "GeneratorFunctionInfo",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["name"] = EraType.String,
                ["is_export"] = EraType.Bool,
                ["file"] = EraType.String,
                ["attributes"] = new ArrayType(EraType.String),
            });

        var genContextType = new HostObjectType(
            "GeneratorContext",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["workspace"] = EraType.String,
                ["project"] = EraType.String,
                ["version"] = EraType.String,
                ["add_source"] = new FunctionType([("hint_name", EraType.String, false), ("source", EraType.String, false)], EraType.Void),
                ["report_error"] = new FunctionType([("code", EraType.String, false), ("message", EraType.String, false)], EraType.Void),
                ["report_warning"] = new FunctionType([("code", EraType.String, false), ("message", EraType.String, false)], EraType.Void),
                ["configs"] = new FunctionType([("kind", EraType.String, true)], new ArrayType(genConfigType)),
                ["classes"] = new FunctionType([("attribute", EraType.String, true)], new ArrayType(genClassType)),
                ["enums"] = new FunctionType([], new ArrayType(genEnumType)),
                ["functions"] = new FunctionType([("attribute", EraType.String, true)], new ArrayType(genFnType)),
            });

        catalog
            .RegisterType("GeneratorContext", genContextType)
            .RegisterType("GeneratorConfigInfo", genConfigType)
            .RegisterType("GeneratorClassInfo", genClassType)
            .RegisterType("GeneratorEnumInfo", genEnumType)
            .RegisterType("GeneratorFunctionInfo", genFnType)
            .RegisterGlobal("OUTPUT_DIR", EraType.String.MakeNullable())
            .RegisterGlobal("on_generate", new FunctionType(
                [("callback", new FunctionType([("ctx", genContextType, false)], EraType.Void), false)],
                EraType.Void));
    }

    private static bool LooksLikeBuildOrGeneratorScript(string filePath, string source)
    {
        string fileName = Path.GetFileName(filePath);
        if (fileName.Equals("build.ers", StringComparison.OrdinalIgnoreCase)) return true;

        string normalized = filePath.Replace('\\', '/');
        if (normalized.Contains("/generators/", StringComparison.OrdinalIgnoreCase)) return true;

        return BuildDslHintRegex().IsMatch(source);
    }

    [GeneratedRegex(@"(?m)^\s*(set_project|target|option|rule|generator)\s*\(")]
    private static partial Regex BuildDslHintRegex();

    private string? FindNearestLuaRc(string filePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, ".luarc.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (_rootFolders.Any(r => dir.Equals(r, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    public static string? ResolveRelativeModulePath(string? currentDir, string modulePath)
    {
        if (string.IsNullOrWhiteSpace(currentDir) || string.IsNullOrWhiteSpace(modulePath)) return null;

        string candidate = Path.IsPathRooted(modulePath)
            ? modulePath
            : Path.GetFullPath(Path.Combine(currentDir, modulePath));

        if (File.Exists(candidate)) return candidate;
        if (File.Exists(candidate + ".ers")) return candidate + ".ers";
        if (File.Exists(candidate + ".lua")) return candidate + ".lua";
        if (File.Exists(candidate + ".erc")) return candidate + ".erc";
        return null;
    }

    public static string UriToFilePath(string uriOrPath)
    {
        if (Uri.TryCreate(uriOrPath, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return Path.GetFullPath(uri.LocalPath);
        }

        return Path.GetFullPath(uriOrPath);
    }

    public static string FilePathToUri(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        return new Uri(full).AbsoluteUri;
    }

    public static string[] SplitLines(string text)
    {
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private static string FormatExprSummary(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => s.Value,
        IntLiteralExpr i => i.Value.ToString(),
        FloatLiteralExpr f => f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        BoolLiteralExpr b => b.Value ? "true" : "false",
        UnaryExpr { Operator: "-", Operand: IntLiteralExpr i } => (-i.Value).ToString(),
        ArrayLiteralExpr arr => "[" + string.Join(", ", arr.Elements.Select(e => FormatExprSummary(e.Expression))) + "]",
        ObjectLiteralExpr obj => "{ " + string.Join(", ", obj.Entries.Where(e => e.Key is not null).Select(e => $"{e.Key}: {FormatExprSummary(e.Value)}")) + " }",
        _ => "...",
    };
}
