using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.Modding;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Workspace;
using Lua;

namespace EraScript.Example;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        bool interactive = args.Any(a => a.Equals("--interactive", StringComparison.OrdinalIgnoreCase) || a == "-i");

        string contentRoot = ResolveContentRoot();
        string distRoot = Path.Combine(Path.GetDirectoryName(contentRoot)!, "dist");

        Console.WriteLine("============================================================");
        Console.WriteLine("  EraScript 综合项目示例：星光咖啡馆 (Starlight Cafe)");
        Console.WriteLine($"  模式: {(interactive ? "交互游玩 (--interactive)" : "自动全链路演示（传入 --interactive 可手动选择口上选项）")}");
        Console.WriteLine("============================================================\n");

        // ------------------------------------------------------------------
        // 1. Jai 风格 build.ers 元编程工作台构建（.erc -> .ers -> .erk）
        // ------------------------------------------------------------------
        await RunWorkspaceBuildAsync(contentRoot, distRoot);

        // ------------------------------------------------------------------
        // 2. Roslyn 零反射宿主绑定 + 加载 .erc / .ers / .erk 完整运行
        // ------------------------------------------------------------------
        await RunLiveCafeDemoAsync(contentRoot, interactive);

        // ------------------------------------------------------------------
        // 3. 同一份独立 .ers 脚本在三大零标准库 Lua VM 后端上一致执行
        // ------------------------------------------------------------------
        await RunCrossBackendVerificationAsync();

        // ------------------------------------------------------------------
        // 4. Lua 与 .ers 完整双向混用场景（.luarc.json + 有/无注解 .lua + 渐进迁移 .ers + Lua 反向调用 .ers）
        // ------------------------------------------------------------------
        await RunLuaErsHybridScenarioAsync(contentRoot, Path.Combine(distRoot, "lua_interop"));

        // ------------------------------------------------------------------
        // 5. 社区 Mod 系统全链路演示（mod.json / mod.erc + 依赖拓扑 + 分层只读沙箱 + 跨 Mod 联动与高优先级口上）
        // ------------------------------------------------------------------
        await RunCommunityModDemoAsync(contentRoot, ResolveModsRoot(), interactive);

        Console.WriteLine("\n============================================================");
        Console.WriteLine("  全部示例环节运行完成（0 错误）！");
        Console.WriteLine("============================================================");
        return 0;
    }

    private static async Task RunWorkspaceBuildAsync(string contentRoot, string distRoot)
    {
        Console.WriteLine("【1/5】运行 content/build.ers Xmake 风格声明式工作台（自动执行 build_all + 源代码生成器）...");

        using var buildRt = new EraRuntime()
            .UseCoreStd()
            .UseWorkspace(contentRoot);

        string buildScriptPath = Path.Combine(contentRoot, "build.ers");
        var (compiled, report) = await buildRt.RunBuildScriptAsync(buildScriptPath, distRoot);
        if (!compiled.Success)
        {
            throw new InvalidOperationException($"build.ers 编译失败: {string.Join("; ", compiled.Diagnostics)}");
        }

        bool ok = report["success"].Read<bool>();
        Console.WriteLine($"  工作台: {report["workspace"].Read<string>()} (v{report["version"].Read<string>()}) | 成功: {ok}");
        Console.WriteLine(
            $"  编译单元: 共 {(int)report["file_count"].Read<double>()} 个 " +
            $"(.erc={(int)report["config_count"].Read<double>()}, " +
            $".ers={(int)report["script_count"].Read<double>()}, " +
            $".erk={(int)report["kojo_count"].Read<double>()}) | " +
            $"错误={(int)report["error_count"].Read<double>()}, 警告={(int)report["warning_count"].Read<double>()}");

        var genFiles = new List<string>();
        if (report["generated_files"].TryRead<LuaTable>(out var gfTbl))
        {
            for (int i = 1; i <= gfTbl.ArrayLength; i++) genFiles.Add(gfTbl[i].Read<string>());
        }

        Console.WriteLine($"  源代码生成器产出 ({(int)report["generated_count"].Read<double>()} 个): [{string.Join(", ", genFiles)}]");
        Console.WriteLine($"  AST 本地化词条提取: {(int)report["paratranz_count"].Read<double>()} 条");
        Console.WriteLine($"  产物目录: {distRoot}");

        if (!ok && report["diagnostics"].TryRead<LuaTable>(out var diagTbl))
        {
            for (int i = 1; i <= diagTbl.ArrayLength; i++)
            {
                Console.WriteLine($"  [诊断] {diagTbl[i]}");
            }
        }

        if (report["meta_lua_path"].TryRead<string>(out var metaPath))
        {
            Console.WriteLine($"  EmmyLua 声明: {metaPath}");
        }

        if (report["luarc_path"].TryRead<string>(out var rcPath))
        {
            Console.WriteLine($"  LuaLS 配置:   {rcPath}");
        }

        if (report["localization_paths"].TryRead<LuaTable>(out var locPaths))
        {
            foreach (var kv in locPaths)
            {
                Console.WriteLine($"  本地化导出 [{kv.Key}]: {kv.Value}");
            }
        }

        // 演示多格式本地化反序列化与占位符一致性校验
        string ptJsonPath = Path.Combine(distRoot, "starlight_cafe.paratranz.json");
        if (File.Exists(ptJsonPath))
        {
            var entries = LocalizationCodec.Deserialize(
                await File.ReadAllTextAsync(ptJsonPath),
                LocalizationFormat.ParaTranzJson);

            var sample = entries.First(e => e.Original.Contains("{player}"));
            var simulated = new[]
            {
                sample with { Translation = "Welcome! You're up early today, {player}." },
            };
            var validationDiags = LocalizationCodec.ValidateTranslations(simulated);
            Console.WriteLine($"  译文占位符校验示例 ({sample.Key}): {(validationDiags.Count == 0 ? "通过 (0 警告)" : string.Join("; ", validationDiags))}");
        }

        Console.WriteLine();
    }

    private static async Task RunLiveCafeDemoAsync(string contentRoot, bool interactive)
    {
        Console.WriteLine("【2/5】运行 Roslyn 零反射宿主绑定 + .erc / .ers / .erk 实时联动...");

        using var rt = new EraRuntime()
            .UseCoreStd(rngSeed: 2026)
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(5)));

        // A. 安装 Roslyn 源生成器零反射生成的 C# 模块、全局函数与宿主类型
        var cafeApi = new CafeApiModule();
        cafeApi.InstallToLua(rt.State);
        CafeApiModule.RegisterToCatalog(rt.Compiler.Catalog);

        var stage = new CafeStageGlobals();
        stage.InstallToLua(rt.State);
        CafeStageGlobals.RegisterToCatalog(rt.Compiler.Catalog);

        GuestProfile.RegisterToCatalog(rt.Compiler.Catalog);
        var guest = new GuestProfile { Name = "星野", Coins = 300, Reputation = 10 };
        rt.SetGlobal("guest", guest.ToLuaTable());
        rt.Compiler.Catalog.RegisterGlobal("guest", rt.Compiler.Catalog.NamedTypes["GuestProfile"]);

        // B. 配置脚本模块解析器（支持 ./models.ers 等跨文件模块引用）
        string scriptsDir = Path.Combine(contentRoot, "scripts");
        string dataDir = Path.Combine(contentRoot, "data");
        string charaDir = Path.Combine(dataDir, "chara");
        rt.UseModuleResolver(spec =>
        {
            string normalized = spec.Replace('/', Path.DirectorySeparatorChar);
            string[] candidates =
            [
                Path.GetFullPath(Path.Combine(scriptsDir, normalized)),
                Path.GetFullPath(Path.Combine(charaDir, normalized)),
                Path.GetFullPath(Path.Combine(dataDir, normalized)),
                Path.GetFullPath(Path.Combine(contentRoot, normalized)),
            ];

            foreach (string path in candidates)
            {
                if (File.Exists(path)) return File.ReadAllText(path);
            }

            return null;
        });

        // C. 配置演出回调（角色台词 / 旁白 / 过场 / 交互选项）
        rt.UseSayHandler((req, _) =>
        {
            string speaker = req.Speaker.TryRead<LuaTable>(out var tbl) && tbl["call_name"].TryRead<string>(out var cn)
                ? cn
                : (tbl is not null && tbl["name"].TryRead<string>(out var n) ? n : "???");
            string rendered = req.Text.Replace("{player}", guest.Name, StringComparison.Ordinal);
            if (req.Options is not null)
            {
                foreach (var kv in req.Options)
                {
                    rendered = rendered.Replace($"{{{kv.Key}}}", kv.Value.ToString(), StringComparison.Ordinal);
                }
            }

            Console.WriteLine($"  [{speaker}({req.Expression})] {rendered}");
            return ValueTask.CompletedTask;
        });

        rt.RegisterFunction("nar", (ctx, _) =>
        {
            Console.WriteLine($"  [旁白] {ctx.GetArgument<string>(0)}");
            return ValueTask.FromResult(0);
        });

        rt.RegisterFunction("trans", (ctx, _) =>
        {
            string kind = ctx.GetArgument<string>(0);
            var opts = ctx.GetArgument<LuaTable>(1);
            string bg = opts["bg"].TryRead<string>(out var b) ? b : "default";
            stage.Timeline.Add($"TRANS({kind}) => bg:{bg}");
            return ValueTask.FromResult(0);
        });

        rt.RegisterFunction("debug_log", (ctx, _) =>
        {
            Console.WriteLine($"  [脚本日志] {ctx.GetArgument<string>(0)}");
            return ValueTask.FromResult(0);
        });

        rt.RegisterFunction("ask", (ctx, _) =>
        {
            var opts = ctx.GetArgument<LuaTable>(0);
            string picked = PickChoice(opts, interactive);
            ctx.Return(picked);
            return ValueTask.FromResult(1);
        });

        // D. 使用 EraWorkspace（共享当前已注册 Roslyn 宿主绑定的 Catalog）按 .erc -> .ers -> .erk 拓扑编译与跨文件类型链接
        var liveWs = EraWorkspace.Create("starlight_cafe_live", new EraWorkspaceOptions
        {
            BaseDirectory = contentRoot,
            Catalog = rt.Compiler.Catalog,
            TargetLua = LuaTarget.Lua52,
            StrictFileSeparation = true,
        })
            .AddGenerator(new AutoSummaryGenerator())
            .AddDataDirectory("data")
            .AddScriptDirectory("scripts")
            .AddKojoDirectory("kojo");

        var liveBuild = await liveWs.BuildAsync();
        if (!liveBuild.Success)
        {
            throw new InvalidOperationException($"实时工作台编译失败:\n{string.Join('\n', liveBuild.Diagnostics)}");
        }

        // 先执行所有 .erc 编译产物，填充 rt.Configs
        foreach (var cfgUnit in liveBuild.Units.Where(u => u.FileKind == EraFileKind.Config))
        {
            await rt.State.DoStringAsync(cfgUnit.CompileResult.LuaCode, cfgUnit.VirtualPath);
        }

        Console.WriteLine(
            $"  已加载 .erc 数据: game={rt.Configs.GetByKind("game").Count}, " +
            $"talent={rt.Configs.GetByKind("talent").Count}, " +
            $"flag={rt.Configs.GetByKind("flag").Count}, " +
            $"item={rt.Configs.GetByKind("item").Count}, " +
            $"location={rt.Configs.GetByKind("location").Count}, " +
            $"chara={rt.Configs.GetByKind("chara").Count}");

        // 从 .erc 角色数据初始化运行时角色与世界对象
        var aria = BuildCharacterTable(rt.Configs.Find("chara", "aria")!.Data);
        var leo = BuildCharacterTable(rt.Configs.Find("chara", "leo")!.Data);
        var world = new LuaTable
        {
            ["day"] = 1,
            ["dp"] = 200,
            ["slot"] = "morning",
            ["location"] = "counter",
            ["flags"] = new LuaTable { ["vip_guest"] = true },
        };
        rt.SetCharacter("aria", aria);
        rt.SetCharacter("leo", leo);
        rt.SetCharacter("self", aria);
        rt.SetGlobal("world", world);

        // E. 执行已链接的 .ers 业务逻辑（预加载经 EraWorkspace + 源代码生成器合并后的 models.ers，再运行 cafe_logic.ers）
        var modelsUnit = liveBuild.Units.Single(u => u.VirtualPath == "models.ers");
        var modelsRes = await rt.State.DoStringAsync(modelsUnit.CompileResult.LuaCode, modelsUnit.VirtualPath);
        rt.RegisterModule("./models.ers", modelsRes[0]);

        var cafeLogicUnit = liveBuild.Units.Single(u => u.VirtualPath == "cafe_logic.ers");
        var logicRes = await rt.State.DoStringAsync(cafeLogicUnit.CompileResult.LuaCode, cafeLogicUnit.VirtualPath);
        var logicExports = logicRes[0].Read<LuaTable>();
        var runShiftFn = logicExports["run_shift_service"].Read<LuaFunction>();

        // ShiftPhase.Evening 枚举值 = 2
        var shiftOut = await rt.CallAsync(runShiftFn, [aria, 2], cafeLogicUnit.VirtualPath);
        var shiftSummary = shiftOut[0].Read<LuaTable>();
        var perksTbl = shiftSummary["perks"].Read<LuaTable>();
        var perks = Enumerable.Range(1, perksTbl.ArrayLength).Select(i => perksTbl[i].Read<string>()).ToArray();
        Console.WriteLine(
            $"  营业结算: 时段={shiftSummary["phase"]}, 咖啡师={shiftSummary["barista"]}, " +
            $"收入={shiftSummary["revenue"]}, 最高分={shiftSummary["best_score"]} (评级 {shiftSummary["tier"]})");
        Console.WriteLine($"  #through 档位奖励: [{string.Join(", ", perks)}]");
        Console.WriteLine($"  OrderTracker: {shiftSummary["summary"]}");
        Console.WriteLine($"  C# GuestProfile 实时写回后: Name={guest.Name}, Coins={guest.Coins}, Reputation={guest.Reputation}, Visits={guest.Visits}");

        // F. 加载并触发两份 .erk 口上（按优先级 250 -> 200 依次触发）
        Console.WriteLine("\n  --- 触发 .erk 角色口上演出 ---");
        foreach (var kojoUnit in liveBuild.Units.Where(u => u.FileKind == EraFileKind.Kojo))
        {
            await rt.State.DoStringAsync(kojoUnit.CompileResult.LuaCode, kojoUnit.VirtualPath);
        }

        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [], stopOnHandled: false);
        Console.WriteLine($"  口上钩子触发次数: {fired} | 艾莉娅最终好感: {aria["favor"]} | 世界 DP: {world["dp"]}");
        Console.WriteLine($"  舞台事件轨: {string.Join(" -> ", stage.Timeline)}\n");
    }

    private static async Task RunCrossBackendVerificationAsync()
    {
        Console.WriteLine("【3/5】验证同一份独立 .ers 脚本跨五大零内置库 Lua VM 一致执行...");

        const string standaloneScript = """
            interface IScorable {
                score(): int
            }

            record DrinkMetric(name: string, total: int)

            class BeanBatch(public label = "House", public score_base = 30) : IScorable {
                public score() {
                    return this.score_base * 2 + 15
                }
            }

            function pick_best(items: BeanBatch[]): BeanBatch? {
                let best: BeanBatch? = null
                for (items) {
                    if (best is null) {
                        best = it
                    } else if (it.score() > best.score()) {
                        best = it
                    }
                }
                return best
            }

            const batches = [new BeanBatch("清晨拼配", 32), new BeanBatch("星尘单品", 41)]
            const winner = pick_best(batches)
            if (winner is null) return "none"

            const metric = DrinkMetric(winner.label, winner.score())
            return `${metric.name}:${metric.total}`
            """;

        (string Name, Func<IEraLuaBackend> Factory)[] backends =
        [
            ("LuaCSharp (Lua 5.2 纯 C#)", () => new LuaCSharpBackend(LuaTarget.Lua52)),
            ("NLua      (Lua 5.4 原生 C)", () => new NLuaBackend(LuaTarget.Lua54)),
            ("MoonSharp (Lua 5.1 纯 C#)", () => new MoonSharpBackend(LuaTarget.Lua51)),
            ("NuLua     (Lua 5.4 原生 C)", () => NuLuaBackend.CreateLua54()),
            ("NuLua     (Luau    原生 C)", () => NuLuaBackend.CreateLuau()),
        ];

        foreach (var (name, factory) in backends)
        {
            using var engine = EraEngine.CreateStandalone(factory());
            var (compiled, res) = await engine.ExecuteAsync(standaloneScript, "bean_ranking.ers");
            bool hasConstAttr = compiled.LuaCode.Contains("<const>", StringComparison.Ordinal);
            bool osBlocked = engine.Backend.GetGlobal("os") is null;
            Console.WriteLine($"  [{name}] 返回=\"{res[0]}\" | Lua5.4 <const>={hasConstAttr} | 零标准库沙箱(os==nil)={osBlocked}");
        }

        Console.WriteLine();
    }

    private static async Task RunLuaErsHybridScenarioAsync(string contentRoot, string interopDistRoot)
    {
        Console.WriteLine("【4/5】运行 Lua 与 .ers 完整双向混用场景（.luarc.json + 原生 .lua + 混合迁移 .ers）...");

        string interopRoot = Path.Combine(contentRoot, "lua_interop");
        string scriptsDir = Path.Combine(interopRoot, "scripts");
        string luaDir = Path.Combine(interopRoot, "lua");

        // 1) 通过 EraWorkspace.UseLuaRc 自动读取 .luarc.json，加载有注解的 legacy_pricing.lua 与无注解的 plain_utils.lua
        var ws = EraWorkspace.Create("lua_ers_hybrid", new EraWorkspaceOptions
        {
            BaseDirectory = interopRoot,
            OutputDirectory = interopDistRoot,
            EmitLuaFiles = true,
            EmitLuaAnnotations = true,
            EmitMetaLuaFile = true,
            EmitLuaRcJson = true,
        })
            .UseLuaRc(".luarc.json", loadStdLib: false)
            .AddScriptDirectory("scripts");

        var buildReport = await ws.BuildAsync();
        if (!buildReport.Success)
        {
            throw new InvalidOperationException($"Lua+ERS 混用工作台编译失败:\n{string.Join('\n', buildReport.Diagnostics)}");
        }

        int era401Count = buildReport.Diagnostics.Count(d => d.Code == "ERA401");
        Console.WriteLine(
            $"  工作台构建成功 (目标={ws.Options.TargetLua}) | 编译单元={buildReport.Units.Count} " +
            $"| 同文件 Lua 迁移提示 (ERA401 Info)={era401Count}");
        Console.WriteLine($"  已导出带内联 EmmyLua 注解产物至: {interopDistRoot}");

        // 2) 在三大零标准库 Lua VM 后端上跑通全链路：
        //    report_consumer.lua -> __era_import("./order_service.ers") -> legacy_pricing.lua + plain_utils.lua + hybrid_migration.ers
        string consumerLua = await File.ReadAllTextAsync(Path.Combine(interopRoot, "report_consumer.lua"));

        (string Name, Func<IEraLuaBackend> Factory)[] backends =
        [
            ("LuaCSharp (Lua 5.2)", () => new LuaCSharpBackend(LuaTarget.Lua52)),
            ("NLua      (Lua 5.4)", () => new NLuaBackend(LuaTarget.Lua54)),
            ("MoonSharp (Lua 5.1)", () => new MoonSharpBackend(LuaTarget.Lua51)),
        ];

        foreach (var (name, factory) in backends)
        {
            using var engine = EraEngine.CreateStandalone(factory());
            engine.Compiler.Catalog.LoadFromLuaRc(Path.Combine(interopRoot, ".luarc.json"), loadStdLib: false);
            engine.UseModuleResolver(spec =>
            {
                string normalized = spec.Replace('/', Path.DirectorySeparatorChar);
                string[] candidates =
                [
                    Path.GetFullPath(Path.Combine(scriptsDir, normalized)),
                    Path.GetFullPath(Path.Combine(luaDir, normalized)),
                    Path.GetFullPath(Path.Combine(interopRoot, normalized)),
                ];
                foreach (string path in candidates)
                {
                    if (File.Exists(path)) return File.ReadAllText(path);
                }

                return null;
            });

            // 触发一次最小引导后，直接执行原生 Lua 消费端脚本（内部反向 __era_import("./order_service.ers")！）
            await engine.ExecuteAsync("const _boot = true", "boot.ers");
            var luaRes = await engine.Backend.ExecuteLuaAsync(consumerLua, "report_consumer.lua");
            var summaryMap = engine.Backend.ReadDictionary(luaRes[0]!);
            Console.WriteLine(
                $"  [{name}] tag={summaryMap["tag"]}, final_price={summaryMap["final_price"]}, " +
                $"is_paid={summaryMap["is_paid"]}, points={summaryMap["points"]}({summaryMap["badge"]}), " +
                $"summary=\"{summaryMap["summary"]}\"");
        }

        Console.WriteLine();
    }

    private static async Task RunCommunityModDemoAsync(string contentRoot, string modsRoot, bool interactive)
    {
        Console.WriteLine("【5/5】运行社区 Mod 系统全链路演示（发现 -> 依赖拓扑 -> 分层沙箱 -> 跨 Mod 联动与高优先级口上）...");

        // 1. 扫描 example/mods/ 目录，自动解析 mod.json 与 Xmake 风格 mod.erc
        var discovered = EraModManager.DiscoverModsFromDirectory(modsRoot);
        Console.WriteLine(
            $"  已发现 Mod ({discovered.Count} 个): " +
            string.Join(", ", discovered.Select(m => $"{m.Manifest.Id}@{m.Manifest.Version} (override={m.Manifest.AllowOverrideBaseFiles})")));

        using var rt = new EraRuntime()
            .UseCoreStd(rngSeed: 2026)
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(5)));

        // 安装宿主绑定（与本体一致）
        var cafeApi = new CafeApiModule();
        cafeApi.InstallToLua(rt.State);
        CafeApiModule.RegisterToCatalog(rt.Compiler.Catalog);

        var stage = new CafeStageGlobals();
        stage.InstallToLua(rt.State);
        CafeStageGlobals.RegisterToCatalog(rt.Compiler.Catalog);

        GuestProfile.RegisterToCatalog(rt.Compiler.Catalog);
        var guest = new GuestProfile { Name = "星野", Coins = 300, Reputation = 10 };
        rt.SetGlobal("guest", guest.ToLuaTable());
        rt.Compiler.Catalog.RegisterGlobal("guest", rt.Compiler.Catalog.NamedTypes["GuestProfile"]);

        // 2. 构建「本体 + Mod 栈」的分层只读沙箱工作台（过滤掉 build.ers / generators / lua_interop）
        var baseFs = new EraPhysicalFileSystem(contentRoot, readOnly: true);
        var (modWs, resolution, layeredFs) = EraModManager.CreateWorkspaceWithMods(
            "starlight_cafe_modded",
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
                    TargetLua = LuaTarget.Lua52,
                    StrictFileSeparation = true,
                },
            });

        if (!resolution.Success)
        {
            throw new InvalidOperationException($"Mod 依赖解析失败:\n{string.Join('\n', resolution.Diagnostics)}");
        }

        Console.WriteLine($"  拓扑加载顺序: {string.Join(" -> ", resolution.OrderedMods.Select(m => m.Manifest.Id))}");

        // 验证只读分层沙箱隔离：本体 @base/data/items.erc 保持原价 120，而根路径 data/items.erc 已由授权 Mod 覆写为 100
        bool baseIntact = layeredFs.ReadAllText("@base/data/items.erc").Contains("set_price(120)", StringComparison.Ordinal);
        bool overrideApplied = layeredFs.ReadAllText("data/items.erc").Contains("set_price(100)", StringComparison.Ordinal);
        bool escapeBlocked = false;
        try
        {
            layeredFs.ReadAllText("../../../outside.ers");
        }
        catch (EraSecurityException ex) when (ex.Code == "ERA226")
        {
            escapeBlocked = true;
        }

        Console.WriteLine($"  分层沙箱校验: @base 原版完好={baseIntact} | 授权覆写生效={overrideApplied} | 路径穿越拦截(ERA226)={escapeBlocked}");

        modWs.AddGenerator(new AutoSummaryGenerator());

        var modBuild = await modWs.BuildAsync();
        if (!modBuild.Success)
        {
            throw new InvalidOperationException($"Mod 工作台编译失败:\n{string.Join('\n', modBuild.Diagnostics)}");
        }

        Console.WriteLine(
            $"  Mod 工作台编译通过: 共 {modBuild.Units.Count} 个单元 " +
            $"(.erc={modBuild.Units.Count(u => u.FileKind == EraFileKind.Config)}, " +
            $".ers={modBuild.Units.Count(u => u.FileKind == EraFileKind.Script)}, " +
            $".erk={modBuild.Units.Count(u => u.FileKind == EraFileKind.Kojo)}) | 错误=0");

        // 3. 将分层沙箱 VFS 绑定到运行期，执行 .erc / .ers / .erk 全链路
        rt.UseFileSystem(layeredFs);
        rt.UseSayHandler((req, _) =>
        {
            string speaker = req.Speaker.TryRead<LuaTable>(out var tbl) && tbl["call_name"].TryRead<string>(out var cn)
                ? cn
                : (tbl is not null && tbl["name"].TryRead<string>(out var n) ? n : "???");
            string rendered = req.Text.Replace("{player}", guest.Name, StringComparison.Ordinal);
            Console.WriteLine($"  [{speaker}({req.Expression})] {rendered}");
            return ValueTask.CompletedTask;
        });

        rt.RegisterFunction("nar", (ctx, _) =>
        {
            Console.WriteLine($"  [旁白] {ctx.GetArgument<string>(0)}");
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("trans", (ctx, _) =>
        {
            string kind = ctx.GetArgument<string>(0);
            var opts = ctx.GetArgument<LuaTable>(1);
            string bg = opts["bg"].TryRead<string>(out var b) ? b : "default";
            stage.Timeline.Add($"TRANS({kind}) => bg:{bg}");
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("debug_log", (ctx, _) =>
        {
            Console.WriteLine($"  [Mod日志] {ctx.GetArgument<string>(0)}");
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("ask", (ctx, _) =>
        {
            var opts = ctx.GetArgument<LuaTable>(0);
            string picked = PickChoice(opts, interactive);
            ctx.Return(picked);
            return ValueTask.FromResult(1);
        });

        foreach (var cfgUnit in modBuild.Units.Where(u => u.FileKind == EraFileKind.Config))
        {
            await rt.State.DoStringAsync(cfgUnit.CompileResult.LuaCode, cfgUnit.VirtualPath);
        }

        Console.WriteLine(
            $"  叠加后 .erc 数据: chara={rt.Configs.GetByKind("chara").Count} " +
            $"[{string.Join(", ", rt.Configs.GetByKind("chara").Select(c => c.Key))}], " +
            $"talent={rt.Configs.GetByKind("talent").Count}, " +
            $"item={rt.Configs.GetByKind("item").Count} (star_beans 活动价={rt.Configs.Find("item", "star_beans")!.Data["price"]})");

        var aria = BuildCharacterTable(rt.Configs.Find("chara", "aria")!.Data);
        var leo = BuildCharacterTable(rt.Configs.Find("chara", "leo")!.Data);
        var mika = BuildCharacterTable(rt.Configs.Find("chara", "mika")!.Data);
        var world = new LuaTable
        {
            ["day"] = 1,
            ["dp"] = 200,
            ["slot"] = "afternoon",
            ["location"] = "terrace",
            ["flags"] = new LuaTable { ["vip_guest"] = true },
        };
        rt.SetCharacter("aria", aria);
        rt.SetCharacter("leo", leo);
        rt.SetCharacter("mika", mika);
        rt.SetCharacter("self", aria);
        rt.SetGlobal("world", world);

        // 4. 按 EraWorkspace 拓扑顺序执行已编译的本体与 Mod 脚本（零重复编译，完整保留跨文件 enum/record 与源代码生成器产物）
        var moduleExports = new Dictionary<string, LuaTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var scriptUnit in modBuild.Units.Where(u =>
            u.FileKind == EraFileKind.Script &&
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

        var festExports = moduleExports["@festival_event/scripts/festival_logic.ers"];
        var runFestFn = festExports["run_festival_event"].Read<LuaFunction>();
        var festOut = await rt.CallAsync(runFestFn, [mika, aria], "@festival_event/scripts/festival_logic.ers");
        var festReport = festOut[0].Read<LuaTable>();
        Console.WriteLine(
            $"  跨 Mod 联动结算: 时段={festReport["phase"]}, 饮品={festReport["tea_summary"]}, " +
            $"套餐总价={festReport["total_price"]}G, 美嘉好感={festReport["mika_favor"]}, 艾莉娅好感={festReport["aria_favor"]}");

        // 5. 加载本体 + 双 Mod 的全部 .erk 口上，展示按优先级自动排程：500 (秋日茶会) -> 260 (美嘉茶席) -> 250 (早间开店) -> 200 (夜间打烊)
        Console.WriteLine("\n  --- 触发「本体 + Mod」按优先级自动排程的 .erk 口上 ---");
        foreach (var kojoUnit in modBuild.Units.Where(u => u.FileKind == EraFileKind.Kojo))
        {
            await rt.State.DoStringAsync(kojoUnit.CompileResult.LuaCode, kojoUnit.VirtualPath);
        }

        int modFired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [], stopOnHandled: false);
        Console.WriteLine($"  口上钩子触发总数: {modFired} | 美嘉最终好感: {mika["favor"]} | 艾莉娅最终好感: {aria["favor"]} | 世界 DP: {world["dp"]}");
    }

    private static string PickChoice(LuaTable options, bool interactive)
    {
        var available = new List<(string Id, string Label, bool Locked, string? Reason)>();
        for (int i = 1; i <= options.ArrayLength; i++)
        {
            if (!options[i].TryRead<LuaTable>(out var opt)) continue;
            if (opt["when"].TryRead<bool>(out var visible) && !visible) continue;

            string id = opt["id"].Read<string>();
            string label = opt["label"].Read<string>();
            bool locked = opt["lock"].TryRead<bool>(out var l) && l;
            string? reason = opt["reason"].TryRead<string>(out var r) ? r : null;
            available.Add((id, label, locked, reason));
        }

        Console.WriteLine("  [选项列表]");
        for (int i = 0; i < available.Count; i++)
        {
            var item = available[i];
            string suffix = item.Locked ? $" [已锁定: {item.Reason}]" : "";
            Console.WriteLine($"    {i + 1}. {item.Label}{suffix}");
        }

        if (interactive)
        {
            while (true)
            {
                Console.Write("  请输入选项编号: ");
                string? raw = Console.ReadLine();
                if (int.TryParse(raw, out int idx) && idx >= 1 && idx <= available.Count && !available[idx - 1].Locked)
                {
                    return available[idx - 1].Id;
                }

                Console.WriteLine("  无效或已锁定的选项，请重新选择。");
            }
        }

        var autoPick = available.FirstOrDefault(x => !x.Locked && x.Id == "special");
        if (string.IsNullOrEmpty(autoPick.Id))
        {
            autoPick = available.First(x => !x.Locked);
        }

        Console.WriteLine($"  [自动选择] -> {autoPick.Label} ({autoPick.Id})");
        return autoPick.Id;
    }

    private static LuaTable BuildCharacterTable(LuaTable cfg)
    {
        var talentsMap = new LuaTable();
        static void MergeTalents(LuaTable target, LuaValue srcVal)
        {
            if (!srcVal.TryRead<LuaTable>(out var tbl)) return;
            foreach (var kv in tbl)
            {
                if (kv.Key.Type == LuaValueType.Number && kv.Value.TryRead<string>(out var tag))
                {
                    target[tag] = true;
                }
                else if (kv.Key.TryRead<string>(out var key))
                {
                    target[key] = kv.Value;
                }
            }
        }

        MergeTalents(talentsMap, cfg["talents"]);
        MergeTalents(talentsMap, cfg["add_talents"]);

        return new LuaTable
        {
            ["name"] = cfg["name"],
            ["call_name"] = cfg["call_name"].Type == LuaValueType.Nil ? cfg["name"] : cfg["call_name"],
            ["favor"] = cfg["favor"].Type == LuaValueType.Nil ? 0 : cfg["favor"],
            ["stamina"] = cfg["stamina"].Type == LuaValueType.Nil ? 1000 : cfg["stamina"],
            ["energy"] = cfg["energy"].Type == LuaValueType.Nil ? 1000 : cfg["energy"],
            ["talents"] = talentsMap,
            ["flags"] = new LuaTable(),
        };
    }

    private static string ResolveContentRoot()
    {
        string fromBase = Path.Combine(AppContext.BaseDirectory, "content");
        if (Directory.Exists(fromBase)) return fromBase;

        string fromCwd = Path.Combine(Environment.CurrentDirectory, "example", "content");
        if (Directory.Exists(fromCwd)) return fromCwd;

        string local = Path.Combine(Environment.CurrentDirectory, "content");
        if (Directory.Exists(local)) return local;

        throw new DirectoryNotFoundException("找不到 example/content 目录。");
    }

    private static string ResolveModsRoot()
    {
        string fromBase = Path.Combine(AppContext.BaseDirectory, "mods");
        if (Directory.Exists(fromBase)) return fromBase;

        string fromCwd = Path.Combine(Environment.CurrentDirectory, "example", "mods");
        if (Directory.Exists(fromCwd)) return fromCwd;

        string local = Path.Combine(Environment.CurrentDirectory, "mods");
        if (Directory.Exists(local)) return local;

        throw new DirectoryNotFoundException("找不到 example/mods 目录。");
    }
}
