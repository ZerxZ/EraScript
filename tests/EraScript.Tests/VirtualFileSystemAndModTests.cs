using EraScript.FileSystem;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.LuaInterop;
using EraScript.Modding;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Semantics;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class VirtualFileSystemAndModTests
{
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "EraScript.sln"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? "";
        }

        throw new InvalidOperationException("Cannot locate EraScript.sln.");
    }

    // ------------------------------------------------------------------
    // 1. 免注解原生 Lua 内容自动推导
    // ------------------------------------------------------------------

    [Fact]
    public void LuaAutoInference_ZeroAnnotations_MultiLineTables_AnonymousReturn_Params_And_MultiReturn()
    {
        // 1a. 多行表 + 局部函数/常量传播 + 函数赋值 + 方括号键 + 参数用法推导
        const string richModule = """
            local BASE_RATE = 0.15

            local function scale(x)
                local adjusted = x * BASE_RATE
                return adjusted
            end

            local M = {
                VERSION = "2.0",
                nested = {
                    enabled = true,
                    limit = 10,
                },
                format_badge = function(prefix, name)
                    return prefix .. ":" .. name
                end,
            }

            M["label"] = "starlight"
            M.calc = scale
            M.maybe_title = function(flag)
                if not flag then
                    return nil
                end
                return "Captain"
            end

            function M.round_int(v)
                local r = v - (v % 1)
                return r
            end

            return M
            """;

        var exports = LuaAnnotationLoader.AnalyzeModule(richModule, "lua/rich_module.lua");

        Assert.Equal(EraType.String, exports.Values["VERSION"]);
        Assert.Equal(EraType.String, exports.Values["label"]);
        Assert.IsType<ObjectShapeType>(exports.Values["nested"]);
        var nested = (ObjectShapeType)exports.Values["nested"];
        Assert.Equal(EraType.Bool, nested.Fields["enabled"]);
        Assert.Equal(EraType.Int, nested.Fields["limit"]);

        var fmtFn = Assert.IsType<FunctionType>(exports.Values["format_badge"]);
        Assert.Equal(EraType.String, fmtFn.ReturnType);
        Assert.Equal(EraType.String, fmtFn.Parameters[0].Type);
        Assert.Equal(EraType.String, fmtFn.Parameters[1].Type);

        var calcFn = Assert.IsType<FunctionType>(exports.Values["calc"]);
        Assert.Equal(EraType.Float, calcFn.ReturnType);
        Assert.Equal(EraType.Float, calcFn.Parameters[0].Type);

        var maybeFn = Assert.IsType<FunctionType>(exports.Values["maybe_title"]);
        Assert.Equal(EraType.String.MakeNullable(), maybeFn.ReturnType);
        Assert.Equal(EraType.Bool, maybeFn.Parameters[0].Type);

        var roundFn = Assert.IsType<FunctionType>(exports.Values["round_int"]);
        Assert.Equal(EraType.Float, roundFn.ReturnType);
        Assert.Equal(EraType.Float, roundFn.Parameters[0].Type);

        // 函数体内部局部变量（adjusted / r）绝不能污染模块导出！
        Assert.DoesNotContain("adjusted", exports.Values.Keys);
        Assert.DoesNotContain("r", exports.Values.Keys);

        // 1b. 匿名 return { ... } 模块推导
        const string anonModule = """
            return {
                sep = " | ",
                join = function(a, b)
                    return a .. " | " .. b
                end,
                is_empty = function(items)
                    return #items == 0
                end,
            }
            """;

        var anonExports = LuaAnnotationLoader.AnalyzeModule(anonModule, "lua/anon.lua");
        Assert.Equal(EraType.String, anonExports.Values["sep"]);
        var joinFn = Assert.IsType<FunctionType>(anonExports.Values["join"]);
        Assert.Equal(EraType.String, joinFn.ReturnType);
        Assert.Equal(EraType.String, joinFn.Parameters[0].Type);
        Assert.Equal(EraType.String, joinFn.Parameters[1].Type);

        var emptyFn = Assert.IsType<FunctionType>(anonExports.Values["is_empty"]);
        Assert.Equal(EraType.Bool, emptyFn.ReturnType);
        Assert.IsType<ArrayType>(emptyFn.Parameters[0].Type);
    }

    [Fact]
    public void Lsp_OrderService_Imports_LegacyPricing_And_PlainUtils_With_ZeroErrors_And_InferredTypes()
    {
        string repoRoot = FindRepoRoot();
        string interopRoot = Path.Combine(repoRoot, "example", "content", "lua_interop");
        string orderServicePath = Path.Combine(interopRoot, "scripts", "order_service.ers");

        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([interopRoot]);
        var features = new EraLspFeatures(ws);

        var doc = ws.AnalyzeDocument(EraLspWorkspace.FilePathToUri(orderServicePath))!;
        var errors = features.GetDiagnostics(doc).Where(d => d.Severity == LspDiagnosticSeverity.Error).ToList();
        Assert.Empty(errors);

        // Hover 校验：有注解与无注解 .lua 导入符号均拿到精确函数类型（绝不是 any！）
        var fmtHover = features.GetHover(doc, new LspPosition(4, 28)); // format_tag
        Assert.NotNull(fmtHover);
        Assert.Contains("string", fmtHover!.Contents.Value);
        Assert.DoesNotContain("format_tag: any", fmtHover.Contents.Value);

        var roundHover = features.GetHover(doc, new LspPosition(5, 12)); // round_int
        Assert.NotNull(roundHover);
        Assert.Contains("float", roundHover!.Contents.Value);

        var joinHover = features.GetHover(doc, new LspPosition(5, 22)); // join_two
        Assert.NotNull(joinHover);
        Assert.Contains("string", joinHover!.Contents.Value);

        // 悬停在 legacy_pricing.lua 导入路径上可跳转定义
        var def = features.GetDefinition(doc, new LspPosition(4, 55));
        Assert.NotNull(def);
        Assert.EndsWith("legacy_pricing.lua", EraLspWorkspace.UriToFilePath(def!.Uri), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // 2. 虚拟文件系统安全防线与工作区边界限制
    // ------------------------------------------------------------------

    [Fact]
    public void VirtualFileSystem_Blocks_Traversal_Absolute_SensitiveExt_And_Allows_MountedExternal()
    {
        var memRoot = new EraMemoryFileSystem(readOnly: true)
            .AddFile("scripts/main.ers", "import { add } from \"@shared/math.ers\"\nexport const R = add(2, 3)")
            .AddFile("lua/util.lua", "local M = {}\nfunction M.double(n) return n * 2 end\nreturn M");

        var extLib = new EraMemoryFileSystem(readOnly: true)
            .AddFile("math.ers", "export function add(a: int, b: int): int { return a + b }");

        var vfs = new EraVirtualFileSystem(memRoot)
            .MountExternal("shared", extLib);

        // 1. 合法路径与挂载外部模块正常读取
        Assert.Equal("scripts/main.ers", vfs.NormalizePath("./main.ers", "scripts/other.ers"));
        Assert.Equal("lua/util.lua", vfs.NormalizePath("../lua/util.lua", "scripts/main.ers"));
        Assert.Equal("@shared/math.ers", vfs.NormalizePath("@shared/math.ers", "scripts/main.ers"));
        Assert.Contains("export function add", vfs.ReadAllText("@shared/math.ers"));

        // 2. 各种恶意路径全部触发 ERA226
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath("../../../etc/passwd", "scripts/main.ers")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath(@"C:\Windows\System32\cmd.exe")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath("/etc/passwd")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath(@"\\server\share\evil.ers")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath("scripts/CON.ers")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath("scripts/evil.ers:ads")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.NormalizePath("@unmounted/secret.ers")).Code);

        // 3. 只读与敏感扩展名拦截
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.WriteAllText("scripts/hack.ers", "x")).Code);
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.WriteAllText("@shared/hack.ers", "x")).Code);
        memRoot.AddFile("secrets/.env", "API_KEY=123");
        Assert.Equal("ERA226", Assert.Throws<EraSecurityException>(() => vfs.ReadAllText("secrets/.env")).Code);
    }

    [Fact]
    public async Task Workspace_And_Runtime_Enforce_Boundary_And_AutoInfer_Lua_Via_Vfs()
    {
        var memRoot = new EraMemoryFileSystem(readOnly: true)
            .AddFile("lua/calc.lua", """
                local M = {}
                function M.triple(v)
                    return v * 3
                end
                return M
                """)
            .AddFile("scripts/ok.ers", """
                import { triple } from "../lua/calc.lua"
                import { bonus } from "@ext/lib.ers"
                export function compute(x: float): float {
                    return triple(x) + bonus()
                }
                """)
            .AddFile("scripts/escape.ers", """
                import { secret } from "../../outside.ers"
                export const X = secret
                """)
            .AddFile("scripts/unmounted.ers", """
                import { leak } from "@evil/steal.ers"
                export const Y = leak
                """);

        var extFs = new EraMemoryFileSystem(readOnly: true)
            .AddFile("lib.ers", "export function bonus(): float { return 5.0 }");

        var vfs = new EraVirtualFileSystem(memRoot).MountExternal("ext", extFs);

        // 1. EraWorkspace：合法 .lua 自动推导 + 合法 @ext 外部模块编译通过（零 .luarc.json！）
        var okWs = EraWorkspace.Create("ok_vfs_ws").UseFileSystem(vfs);
        okWs.AddBuildFile("scripts/ok.ers");
        var okBuild = await okWs.BuildAsync();
        Assert.True(okBuild.Success, string.Join("; ", okBuild.Diagnostics));

        // 2. EraWorkspace：路径逃逸与未挂载外部模块报 ERA226
        var badWs = EraWorkspace.Create("bad_vfs_ws").UseFileSystem(vfs);
        badWs.AddBuildFile("scripts/escape.ers");
        badWs.AddBuildFile("scripts/unmounted.ers");
        var badBuild = await badWs.BuildAsync();
        Assert.False(badBuild.Success);
        Assert.Equal(2, badBuild.Diagnostics.Count(d => d.Code == "ERA226"));

        // 3. EraRuntime：运行期通过 VFS 正常导入工作区内 .lua 与授权外部模块 @ext/lib.ers
        using var rt = new EraRuntime().UseCoreStd().UseFileSystem(vfs);
        var (compile, values) = await rt.ExecuteAsync("""
            import { compute } from "./ok.ers"
            return compute(10)
            """, "scripts/entry.ers");
        Assert.True(compile.Success);
        Assert.Equal(35.0, values[0].Read<double>());

        // 4. EraRuntime：运行期恶意导入工作区外路径直接被拦截（ERA226）
        var badCompile = await rt.ExecuteAsync("""
            import { pwn } from "../../../../etc/passwd"
            return pwn
            """, "scripts/evil.ers", throwOnCompileErrors: false);
        Assert.False(badCompile.CompileResult.Success);
        Assert.Contains(badCompile.CompileResult.Diagnostics, d => d.Code == "ERA226");
    }

    [Fact]
    public async Task BuildDsl_Includes_Blocks_Escape_Outside_WorkspaceRoot()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_vfs_build_{Guid.NewGuid():N}");
        string wsDir = Path.Combine(tempRoot, "project");
        string outsideFile = Path.Combine(tempRoot, "outside.ers");
        try
        {
            Directory.CreateDirectory(wsDir);
            File.WriteAllText(outsideFile, "set_project(\"hijacked\")");

            using var rt = new EraRuntime().UseCoreStd().UseWorkspace(wsDir);
            await Assert.ThrowsAsync<EraSecurityException>(async () =>
            {
                await rt.ExecuteAsync("includes(\"../outside.ers\")", "build.ers");
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Lsp_Blocks_OutsideWorkspaceImports_With_ERA226_Unless_ExternalModuleMounted()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_lsp_vfs_{Guid.NewGuid():N}");
        string wsDir = Path.Combine(tempRoot, "workspace");
        string extDir = Path.Combine(tempRoot, "external_pkg");
        try
        {
            Directory.CreateDirectory(Path.Combine(wsDir, "scripts"));
            Directory.CreateDirectory(extDir);
            File.WriteAllText(Path.Combine(tempRoot, "outside.ers"), "export const SECRET = 1");
            File.WriteAllText(Path.Combine(extDir, "helper.ers"), "export function greet(n: string): string { return `hi ${n}` }");

            string scriptPath = Path.Combine(wsDir, "scripts", "main.ers");
            string scriptUri = EraLspWorkspace.FilePathToUri(scriptPath);
            const string src = """
                import { SECRET } from "../../outside.ers"
                import { greet } from "@ext/helper.ers"
                export const MSG = greet("aria")
                """;

            var ws = new EraLspWorkspace();
            ws.SetWorkspaceRoots([wsDir]);
            ws.OpenDocument(scriptUri, src);
            var features = new EraLspFeatures(ws);

            // 未挂载 @ext 前：两条导入均报 ERA226
            var docBefore = ws.AnalyzeDocument(scriptUri)!;
            var era226Before = features.GetDiagnostics(docBefore).Where(d => d.Code == "ERA226").ToList();
            Assert.Equal(2, era226Before.Count);

            // 显式挂载 @ext 后：@ext/helper.ers 通过并具备类型提示，../../outside.ers 仍被 ERA226 拦截！
            ws.SetExternalModules(new Dictionary<string, string> { ["ext"] = extDir });
            var docAfter = ws.AnalyzeDocument(scriptUri)!;
            var era226After = features.GetDiagnostics(docAfter).Where(d => d.Code == "ERA226").ToList();
            Assert.Single(era226After);
            Assert.Contains("outside.ers", era226After[0].Message);

            var greetHover = features.GetHover(docAfter, new LspPosition(1, 10));
            Assert.NotNull(greetHover);
            Assert.Contains("string", greetHover!.Contents.Value);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // 3. Steam 创意工坊与沙箱 Mod 体系
    // ------------------------------------------------------------------

    [Fact]
    public async Task ModSystem_SteamWorkshopDiscovery_LoadOrder_Conflicts_And_SandboxedLayeredWorkspace()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_steam_mods_{Guid.NewGuid():N}");
        string baseDir = Path.Combine(tempRoot, "base_game");
        string workshopRoot = Path.Combine(tempRoot, "steamapps", "workshop", "content");
        const ulong appId = 1234560;
        string appWorkshopDir = Path.Combine(workshopRoot, appId.ToString());
        try
        {
            // 1. 本体游戏文件
            Directory.CreateDirectory(Path.Combine(baseDir, "data"));
            Directory.CreateDirectory(Path.Combine(baseDir, "scripts"));
            File.WriteAllText(Path.Combine(baseDir, "data", "world.erc"), """
                game(starlight)
                    set_name("星光咖啡馆")
                chara(aria)
                    set_name("艾莉娅")
                    set_favor(10)
                """);
            File.WriteAllText(Path.Combine(baseDir, "scripts", "pricing.ers"), """
                export function base_price(): int { return 100 }
                """);

            // 2. Steam 创意工坊 Mod #1（mod.json，基础扩展库，不允许覆盖本体）
            string mod1Dir = Path.Combine(appWorkshopDir, "2900001");
            Directory.CreateDirectory(Path.Combine(mod1Dir, "scripts"));
            File.WriteAllText(Path.Combine(mod1Dir, "mod.json"), """
                {
                  "id": "core_drinks",
                  "name": "饮品扩展核心",
                  "version": "1.2.0",
                  "minGameVersion": "0.2.0",
                  "allowOverrideBaseFiles": false
                }
                """);
            File.WriteAllText(Path.Combine(mod1Dir, "scripts", "drinks.ers"), """
                import { base_price } from "@base/scripts/pricing.ers"
                export function latte_price(): int { return base_price() + 20 }
                """);
            // 即使 Mod #1 放了同名 scripts/pricing.ers，因为 allowOverrideBaseFiles=false，也绝不能覆盖本体！
            File.WriteAllText(Path.Combine(mod1Dir, "scripts", "pricing.ers"), """
                export function base_price(): int { return 9999 }
                """);

            // 3. Steam 创意工坊 Mod #2（mod.erc，依赖 core_drinks 并显式允许覆盖本体 scripts/pricing.ers）
            string mod2Dir = Path.Combine(appWorkshopDir, "2900002");
            Directory.CreateDirectory(Path.Combine(mod2Dir, "scripts"));
            File.WriteAllText(Path.Combine(mod2Dir, "mod.erc"), """
                mod(special_menu)
                    set_name("限定菜单扩展")
                    set_version("1.0.0")
                    set_min_game_version("0.2.0")
                    set_allow_override_base(true)
                    add_dependencies("core_drinks")
                """);
            File.WriteAllText(Path.Combine(mod2Dir, "scripts", "pricing.ers"), """
                export function base_price(): int { return 150 }
                """);
            File.WriteAllText(Path.Combine(mod2Dir, "scripts", "combo.ers"), """
                import { latte_price } from "@core_drinks/scripts/drinks.ers"
                export function combo_price(): int { return latte_price() + 30 }
                """);

            // 发现 Steam 创意工坊目录（自动解析 WorkshopId）
            var discovered = EraModManager.DiscoverSteamWorkshopMods(workshopRoot, appId);
            Assert.Equal(2, discovered.Count);
            Assert.Contains(discovered, m => m.Manifest.Id == "core_drinks" && m.Manifest.WorkshopId == 2900001UL);
            Assert.Contains(discovered, m => m.Manifest.Id == "special_menu" && m.Manifest.WorkshopId == 2900002UL);

            // 构建分层沙箱工作台并验证加载顺序与覆盖隔离
            var baseFs = new EraPhysicalFileSystem(baseDir, readOnly: true);
            var (ws, resolution, layeredFs) = EraModManager.CreateWorkspaceWithMods(
                "starlight_modded",
                baseFs,
                discovered,
                new EraModLoadOptions { CurrentGameVersion = "0.2.5" });

            Assert.True(resolution.Success, string.Join("; ", resolution.Diagnostics));
            Assert.Equal(["core_drinks", "special_menu"], resolution.OrderedMods.Select(m => m.Manifest.Id).ToArray());

            // 覆盖策略校验：special_menu 允许覆盖 -> 根路径 pricing.ers 被覆盖为 150，而 @base/scripts/pricing.ers 仍保持本体 100！
            Assert.Contains("return 150", layeredFs.ReadAllText("scripts/pricing.ers"));
            Assert.Contains("return 100", layeredFs.ReadAllText("@base/scripts/pricing.ers"));
            Assert.Throws<EraSecurityException>(() => layeredFs.WriteAllText("scripts/pricing.ers", "hack"));
            Assert.Throws<EraSecurityException>(() => layeredFs.ReadAllText("../../../outside.ers"));

            var build = await ws.BuildAsync();
            Assert.True(build.Success, string.Join("; ", build.Diagnostics));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ModLoadOrderResolver_Detects_MissingDep_Cycle_Conflict_And_VersionMismatch()
    {
        var emptyFs = new EraMemoryFileSystem(readOnly: true);
        var mods = new[]
        {
            new EraModPackage(new EraModManifest
            {
                Id = "mod_a",
                Version = "1.0.0",
                MinGameVersion = "2.0.0",
                Dependencies = [new EraModDependency("missing_core")],
                IncompatibleWith = ["mod_b"],
            }, emptyFs),
            new EraModPackage(new EraModManifest
            {
                Id = "mod_b",
                Version = "1.0.0",
                Dependencies = [new EraModDependency("mod_c")],
            }, emptyFs),
            new EraModPackage(new EraModManifest
            {
                Id = "mod_c",
                Version = "1.0.0",
                Dependencies = [new EraModDependency("mod_b")],
            }, emptyFs),
            new EraModPackage(new EraModManifest
            {
                Id = "../evil_id",
                Version = "1.0.0",
            }, emptyFs),
        };

        var res = EraModLoadOrderResolver.Resolve(mods, currentGameVersion: "1.0.0");
        Assert.False(res.Success);
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA230"); // 缺失依赖
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA231"); // 循环依赖
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA232"); // 不兼容冲突
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA233"); // 游戏版本过低
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA235"); // 非法 Mod ID
    }

    [Fact]
    public async Task ExampleMods_DiscoverResolveCompileAndExecute_EndToEndWithDeduplicationAndHookPriority()
    {
        string repoRoot = FindRepoRoot();
        string contentRoot = Path.Combine(repoRoot, "example", "content");
        string modsRoot = Path.Combine(repoRoot, "example", "mods");

        var discovered = EraModManager.DiscoverModsFromDirectory(modsRoot);
        Assert.Equal(2, discovered.Count);

        using var rt = new EraRuntime()
            .UseCoreStd(rngSeed: 2026)
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(5)));

        // 注册 example/content 中引用的宿主全局符号签名（与 HostBindings 对齐，纯类型目录声明）
        rt.Compiler.Catalog.RegisterGlobal("bgm", new FunctionType([("track", EraType.String, false)], EraType.Void));
        rt.Compiler.Catalog.RegisterGlobal("sfx", new FunctionType([("sound", EraType.String, false)], EraType.Void));
        rt.Compiler.Catalog.RegisterGlobal("camera_zoom", new FunctionType([("zoom", EraType.Float, false)], EraType.Void));
        rt.Compiler.Catalog.RegisterGlobal("debug_log", new FunctionType([("msg", EraType.String, false)], EraType.Void));
        var cafeApiType = new HostObjectType("CafeApi", new Dictionary<string, EraType>
        {
            ["calc_drink_score"] = new FunctionType(
                [("base_score", EraType.Int, false), ("skill_bonus", EraType.Int, false), ("mood_multiplier", EraType.Float, true)],
                EraType.Int),
            ["brew_drink"] = new FunctionType(
                [("drink_name", EraType.String, false), ("aroma_level", EraType.Int, false)],
                EraType.String),
        });
        rt.Compiler.Catalog.RegisterGlobal("CafeApi", cafeApiType);
        var guestType = new HostObjectType("GuestProfile", new Dictionary<string, EraType>
        {
            ["name"] = EraType.String,
            ["coins"] = EraType.Int,
            ["reputation"] = EraType.Int,
            ["visits"] = EraType.Int,
            ["earn_reputation"] = new FunctionType([("delta", EraType.Int, false)], EraType.Int),
            ["spend_coins"] = new FunctionType([("amount", EraType.Int, false)], EraType.Bool),
        });
        rt.Compiler.Catalog.RegisterType("GuestProfile", guestType);
        rt.Compiler.Catalog.RegisterGlobal("guest", guestType);

        var baseFs = new EraPhysicalFileSystem(contentRoot, readOnly: true);
        var (ws, resolution, layeredFs) = EraModManager.CreateWorkspaceWithMods(
            "example_mods_test",
            baseFs,
            discovered,
            new EraModLoadOptions
            {
                CurrentGameVersion = "0.2.0",
                AllowModOverrides = true,
                BaseFileFilter = vpath =>
                    vpath.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
                    vpath.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase) ||
                    vpath.StartsWith("kojo/", StringComparison.OrdinalIgnoreCase),
                WorkspaceOptions = new EraWorkspaceOptions
                {
                    Catalog = rt.Compiler.Catalog,
                    StrictFileSeparation = true,
                },
            });

        Assert.True(resolution.Success, string.Join("; ", resolution.Diagnostics));
        Assert.Equal(["starlight_tea_pack", "festival_event"], resolution.OrderedMods.Select(m => m.Manifest.Id).ToArray());

        ws.AddGenerator(new AutoSummaryGenerator());
        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("; ", build.Diagnostics));

        // 验证 allowOverrideBaseFiles=true 的 Mod 新增文件不会在根路径与 @festival_event/ 下被重复编译！
        Assert.Single(build.Units, u => u.VirtualPath.EndsWith("festival_opening.erk", StringComparison.OrdinalIgnoreCase));
        Assert.Single(build.Units, u => u.VirtualPath.EndsWith("festival_logic.ers", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(build.Units, u => u.VirtualPath == "@festival_event/kojo/festival_opening.erk");
        Assert.Contains(build.Units, u => u.VirtualPath == "@starlight_tea_pack/data/chara/mika.erc");

        // 执行 .erc 数据并校验：覆盖生效（star_beans=100）+ 原版 @base 完好（120）+ mika 继承 aria
        rt.UseFileSystem(layeredFs);
        foreach (var cfg in build.Units.Where(u => u.FileKind == EraScript.Ast.EraFileKind.Config))
        {
            await rt.State.DoStringAsync(cfg.CompileResult.LuaCode, cfg.VirtualPath);
        }

        Assert.Contains("set_price(120)", layeredFs.ReadAllText("@base/data/items.erc"));
        Assert.Equal(100.0, rt.Configs.Find("item", "star_beans")!.Data["price"].Read<double>());
        Assert.NotNull(rt.Configs.Find("item", "autumn_star_beans"));
        Assert.NotNull(rt.Configs.Find("item", "uji_matcha"));
        Assert.NotNull(rt.Configs.Find("chara", "mika"));

        var mikaData = rt.Configs.Find("chara", "mika")!.Data;
        var mika = new Lua.LuaTable
        {
            ["name"] = mikaData["name"],
            ["call_name"] = mikaData["call_name"],
            ["favor"] = mikaData["favor"],
            ["talents"] = new Lua.LuaTable { ["tea_master"] = true },
            ["flags"] = new Lua.LuaTable(),
        };
        var aria = new Lua.LuaTable
        {
            ["name"] = "艾莉娅",
            ["call_name"] = "艾莉娅",
            ["favor"] = 45,
            ["talents"] = new Lua.LuaTable { ["barista_ace"] = true },
            ["flags"] = new Lua.LuaTable(),
        };
        var leo = new Lua.LuaTable
        {
            ["name"] = "雷欧",
            ["call_name"] = "雷欧",
            ["favor"] = 20,
            ["talents"] = new Lua.LuaTable(),
            ["flags"] = new Lua.LuaTable(),
        };
        var world = new Lua.LuaTable
        {
            ["day"] = 1,
            ["dp"] = 200,
            ["flags"] = new Lua.LuaTable { ["vip_guest"] = true },
        };

        rt.SetCharacter("aria", aria);
        rt.SetCharacter("leo", leo);
        rt.SetCharacter("mika", mika);
        rt.SetCharacter("self", mika);
        rt.SetGlobal("world", world);

        var spoken = new List<string>();
        rt.UseSayHandler((req, _) =>
        {
            spoken.Add(req.Text);
            return ValueTask.CompletedTask;
        });
        rt.RegisterFunction("nar", (ctx, _) => { spoken.Add(ctx.GetArgument<string>(0)); return ValueTask.FromResult(0); });
        rt.RegisterFunction("trans", (_, _) => ValueTask.FromResult(0));
        rt.RegisterFunction("bgm", (_, _) => ValueTask.FromResult(0));
        var stage = new List<string>();
        new RecordingCast(stage).InstallToBackend(rt.Backend);
        new EraScript.Kojo.EraSceneCommands(cue => stage.Add($"{cue.Effect}:{cue.Target}:{cue.Preset}")).InstallToBackend(rt.Backend);
        new RecordingCaptions(stage).InstallToBackend(rt.Backend);
        rt.RegisterFunction("ask", (ctx, _) =>
        {
            var opts = ctx.GetArgument<Lua.LuaTable>(0);
            var first = opts[1].Read<Lua.LuaTable>();
            ctx.Return(first["id"].Read<string>());
            return ValueTask.FromResult(1);
        });

        // 按 EraWorkspace 拓扑顺序执行已编译的本体与 Mod 脚本（零重复编译）并调用 @festival_event/scripts/festival_logic.ers
        var moduleExports = new Dictionary<string, LuaTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var scriptUnit in build.Units.Where(u =>
            u.FileKind == EraScript.Ast.EraFileKind.Script &&
            !u.VirtualPath.StartsWith("generated/", StringComparison.OrdinalIgnoreCase)))
        {
            var scriptOut = await rt.ExecuteCompiledAsync(scriptUnit.CompileResult, scriptUnit.VirtualPath);
            if (scriptOut.Length > 0)
            {
                rt.RegisterModule(scriptUnit.VirtualPath, scriptOut[0]);
                if (!scriptUnit.VirtualPath.StartsWith('@'))
                {
                    rt.RegisterModule($"@base/{scriptUnit.VirtualPath}", scriptOut[0]);
                }

                if (scriptOut[0].TryRead<LuaTable>(out var tbl))
                {
                    moduleExports[scriptUnit.VirtualPath] = tbl;
                }
            }
        }

        var runFest = moduleExports["@festival_event/scripts/festival_logic.ers"]["run_festival_event"].Read<LuaFunction>();
        var outVals = await rt.CallAsync(runFest, [mika, aria], "@festival_event/scripts/festival_logic.ers");
        var report = outVals[0].Read<Lua.LuaTable>();
        Assert.Equal("午后茶歇", report["phase"].Read<string>());
        Assert.Equal(255.0, report["total_price"].Read<double>()); // 120 + 35 + 40 + 60
        Assert.Equal(50.0, report["mika_favor"].Read<double>());   // 40 + 10
        Assert.Equal(53.0, report["aria_favor"].Read<double>());   // 45 + 8

        // 加载全部 .erk 并触发 Talk：验证高优先级秋日茶会(500) -> 美嘉茶席(260) -> 本体开店(250) -> 夜间打烊(200)
        foreach (var kojo in build.Units.Where(u => u.FileKind == EraScript.Ast.EraFileKind.Kojo))
        {
            if (kojo.CompileResult.Ast is not { IsFragmentLibrary: true })
                await rt.ExecuteCompiledAsync(kojo.CompileResult, kojo.VirtualPath);
        }

        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [], stopOnHandled: false);
        Assert.Equal(4, fired);
        Assert.Contains("秋日茶会", spoken[0]);
        Assert.Equal(["ChangeScene:starlight_counter:fade", "hide all", "第一幕 开店前的风铃", "aria:smile:center",
            "ChangeAppearance:aria:apron", "MoveCharacter:aria:left", "FrameCamera:left:1.12", "清晨，星光咖啡馆",
            "MoveCharacter:leo:right", "FrameCamera:right:1.12", "ChangeExpression:leo:normal", "FrameCamera:center:1"], stage);
    }
}
