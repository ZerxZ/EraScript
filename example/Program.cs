using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Localization;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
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

        Console.WriteLine("\n============================================================");
        Console.WriteLine("  全部示例环节运行完成（0 错误）！");
        Console.WriteLine("============================================================");
        return 0;
    }

    private static async Task RunWorkspaceBuildAsync(string contentRoot, string distRoot)
    {
        Console.WriteLine("【1/3】运行 content/build.ers 元编程工作台（EraWorkspace）...");

        using var buildRt = new EraRuntime()
            .UseCoreStd()
            .UseWorkspace(contentRoot);
        buildRt.SetGlobal("OUTPUT_DIR", distRoot);

        string buildScriptPath = Path.Combine(contentRoot, "build.ers");
        string buildSource = await File.ReadAllTextAsync(buildScriptPath);
        var (compiled, results) = await buildRt.ExecuteAsync(buildSource, "build.ers");
        if (!compiled.Success)
        {
            throw new InvalidOperationException($"build.ers 编译失败: {string.Join("; ", compiled.Diagnostics)}");
        }

        var report = results[0].Read<LuaTable>();
        bool ok = report["success"].Read<bool>();
        Console.WriteLine($"  工作台: {report["workspace"].Read<string>()} | 成功: {ok}");
        Console.WriteLine(
            $"  编译单元: 共 {(int)report["file_count"].Read<double>()} 个 " +
            $"(.erc={(int)report["config_count"].Read<double>()}, " +
            $".ers={(int)report["script_count"].Read<double>()}, " +
            $".erk={(int)report["kojo_count"].Read<double>()}) | " +
            $"错误={(int)report["error_count"].Read<double>()}, 警告={(int)report["warning_count"].Read<double>()}");
        Console.WriteLine($"  消息拦截次数 (FileParsed): {(int)report["parsed_count"].Read<double>()}（含动态注入 generated/build_manifest.ers）");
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
        Console.WriteLine("【2/3】运行 Roslyn 零反射宿主绑定 + .erc / .ers / .erk 实时联动...");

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

        // B. 配置脚本模块解析器（支持 ./models.ers 与 base_defaults.erc）
        string scriptsDir = Path.Combine(contentRoot, "scripts");
        string configDir = Path.Combine(contentRoot, "config");
        rt.UseModuleResolver(spec =>
        {
            string normalized = spec.Replace('/', Path.DirectorySeparatorChar);
            string[] candidates =
            [
                Path.GetFullPath(Path.Combine(scriptsDir, normalized)),
                Path.GetFullPath(Path.Combine(configDir, normalized)),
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
            .AddConfigDirectory("config")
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
            $"  已加载 .erc 配置: game={rt.Configs.GetByKind("game").Count}, " +
            $"trait={rt.Configs.GetByKind("trait").Count}, " +
            $"flag={rt.Configs.GetByKind("flag").Count}, " +
            $"item={rt.Configs.GetByKind("item").Count}, " +
            $"location={rt.Configs.GetByKind("location").Count}, " +
            $"chara={rt.Configs.GetByKind("chara").Count}");

        // 从 .erc 配置初始化运行时角色与世界对象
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

        // E. 执行已链接的 .ers 业务逻辑（跨文件 import + 异步零 await + 双向属性写回）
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
        Console.WriteLine("【3/3】验证同一份独立 .ers 脚本跨三大零内置库 Lua VM 一致执行...");

        const string standaloneScript = """
            interface IScorable {
                score(): int
            }

            record DrinkMetric<T>(name: T, total: int)

            class BeanBatch(public label = "House", public score_base = 30) : IScorable {
                public score() {
                    return this.score_base * 2 + 15
                }
            }

            function pick_best<T: IScorable>(items: T[]): T? {
                let best: T? = null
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
        ];

        foreach (var (name, factory) in backends)
        {
            using var engine = EraEngine.CreateStandalone(factory());
            var (compiled, res) = await engine.ExecuteAsync(standaloneScript, "bean_ranking.ers");
            bool hasConstAttr = compiled.LuaCode.Contains("<const>", StringComparison.Ordinal);
            bool osBlocked = engine.Backend.GetGlobal("os") is null;
            Console.WriteLine($"  [{name}] 返回=\"{res[0]}\" | Lua5.4 <const>={hasConstAttr} | 零标准库沙箱(os==nil)={osBlocked}");
        }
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
        var traitsMap = new LuaTable();
        if (cfg["traits"].TryRead<LuaTable>(out var traitArr))
        {
            for (int i = 1; i <= traitArr.ArrayLength; i++)
            {
                if (traitArr[i].TryRead<string>(out var t))
                {
                    traitsMap[t] = true;
                }
            }
        }

        if (cfg["add_traits"].TryRead<LuaTable>(out var addArr))
        {
            for (int i = 1; i <= addArr.ArrayLength; i++)
            {
                if (addArr[i].TryRead<string>(out var t))
                {
                    traitsMap[t] = true;
                }
            }
        }

        return new LuaTable
        {
            ["name"] = cfg["name"],
            ["call_name"] = cfg["call_name"].Type == LuaValueType.Nil ? cfg["name"] : cfg["call_name"],
            ["favor"] = cfg["favor"].Type == LuaValueType.Nil ? 0 : cfg["favor"],
            ["stamina"] = cfg["stamina"].Type == LuaValueType.Nil ? 1000 : cfg["stamina"],
            ["energy"] = cfg["energy"].Type == LuaValueType.Nil ? 1000 : cfg["energy"],
            ["traits"] = traitsMap,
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
}
