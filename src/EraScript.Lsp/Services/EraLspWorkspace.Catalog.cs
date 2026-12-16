using System.Text.RegularExpressions;
using EraScript.Kojo;
using EraScript.LuaInterop;
using EraScript.Modding;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private (HostTypeCatalog Catalog, bool IsBuildScript) BuildCatalogForFile(string filePath, string source)
    {
        var catalog = HostTypeCatalog.CreateDefault();

        // 1. 零反射注册 CoreStd（Math / Str / Rng）
        EraMathModule.RegisterToCatalog(catalog);
        EraStrModule.RegisterToCatalog(catalog);
        EraRngModule.RegisterToCatalog(catalog);

        // 角色使用配置声明的表情集合，素質使用声明的值类型。
        Entities.RegisterSymbols(catalog);

        // 3. 注入工作区 C# [EraModule] / [EraGlobal] / [EraHostType] 绑定
        _project.Host.RegisterMissing(catalog);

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
        foreach (string metaPath in _project.MetaLuaFiles)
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
        bool isBuildScript = LooksLikeBuildOrGeneratorScript(filePath, source);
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
        _project.ConfigureHostCatalog(catalog, _project.ConfigSchema(filePath, _externalModules, _openDocuments));
        Entities.RegisterInferredKinds(filePath, catalog);

        // 7. 按需补齐通用舞台全局函数签名（由 [EraKojoLibrary] EraCommonStageCommands 单点真源提供）
        EraBuiltInKojo.RegisterCommonStageGlobalsIfMissing(catalog);

        return (catalog, isBuildScript);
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

            if (_project.Roots.Any(r => dir.Equals(r, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }
}
