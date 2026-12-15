using System.Text;
using EraScript.CodeGen;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Semantics;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class LanguageEvolutionTests
{
    [Fact]
    public async Task MatchSyntax_And_ConstantDispatchTable_ExecuteAcrossTargets()
    {
        const string code = """
            // 确认上下文关键字 match 仍可作为普通变量与函数名使用
            function match(v: int): int { return v * 10 }
            let direct_call: int = match(3)

            function rank_label(code: int): string {
                return match (code) {
                    1 => "bronze",
                    2 => "silver",
                    3 => "gold",
                    4 | 5 => "platinum",
                    _ => "unknown",
                }
            }

            let log: string = ""
            function run_cmd(cmd: string): void {
                match (cmd) {
                    case "atk":
                        log += "A"
                    case "def":
                        log += "D"
                    case "heal":
                        log += "H"
                    case "run":
                        log += "R"
                    case _:
                        log += "?"
                }
            }

            run_cmd("atk")
            run_cmd("heal")
            run_cmd("other")

            export let r1: int = direct_call
            export let r2: string = rank_label(4)
            export let r3: string = rank_label(99)
            export let r4: string = log
            """;

        var rt = EraRuntime.CreateStandalone();
        var (compiled, res) = await rt.ExecuteAsync(code, "match_dispatch.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        // 验证 4+ 常量分支自动降级为 O(1) Lua 跳表，而非线性 elseif 链
        Assert.Contains("_dt_", compiled.LuaCode);
        Assert.DoesNotContain("elseif", compiled.LuaCode);

        var exports = res[0].Read<LuaTable>();
        Assert.Equal(30, exports["r1"].Read<int>());
        Assert.Equal("platinum", exports["r2"].Read<string>());
        Assert.Equal("unknown", exports["r3"].Read<string>());
        Assert.Equal("AH?", exports["r4"].Read<string>());

        // 同时验证 Lua 5.1 (MoonSharp) 与 Lua 5.4 (NLua) 后端一致性
        using var nluaEngine = EraEngine.CreateStandalone(new NLuaBackend(LuaTarget.Lua54));
        var (nluaRes, nluaVals) = await nluaEngine.ExecuteAsync(code, "match_nlua.ers");
        Assert.True(nluaRes.Success);
        var nluaDict = nluaEngine.Backend.ReadDictionary(nluaVals[0]!);
        Assert.Equal("platinum", nluaDict["r2"]);
        Assert.Equal("AH?", nluaDict["r4"]);

        using var moonEngine = EraEngine.CreateStandalone(new MoonSharpBackend(LuaTarget.Lua51));
        var (moonRes, moonVals) = await moonEngine.ExecuteAsync(code, "match_moon.ers");
        Assert.True(moonRes.Success);
        var moonDict = moonEngine.Backend.ReadDictionary(moonVals[0]!);
        Assert.Equal("platinum", moonDict["r2"]);
        Assert.Equal("AH?", moonDict["r4"]);
    }

    [Fact]
    public async Task VariadicParams_TypeChecksAndExecutesAcrossFunctionsMethodsAndArrows()
    {
        const string code = """
            function sum_with_base(base_val: int, ...nums: int[]): int {
                let total: int = base_val
                for (n of nums) {
                    total += n
                }
                return total
            }

            class Accumulator {
                public total: int = 0
                public add_all(...items: int[]): int {
                    for (x of items) {
                        this.total += x
                    }
                    return this.total
                }
            }

            let count_any = (...xs: int[]) => xs.length

            let acc = new Accumulator()
            export let s0: int = sum_with_base(10)
            export let s3: int = sum_with_base(10, 1, 2, 3)
            export let c2: int = acc.add_all(5, 7, 8)
            export let a4: int = count_any(1, 2, 3, 4)
            """;

        var rt = EraRuntime.CreateStandalone();
        var (compiled, res) = await rt.ExecuteAsync(code, "variadic.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var exports = res[0].Read<LuaTable>();
        Assert.Equal(10, exports["s0"].Read<int>());
        Assert.Equal(16, exports["s3"].Read<int>());
        Assert.Equal(20, exports["c2"].Read<int>());
        Assert.Equal(4, exports["a4"].Read<int>());

        // 负向校验 1：变参元素类型不匹配报 ERA204
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        var badArg = compiler.Compile("""
            function sum(...nums: int[]): int { return nums.length }
            let x = sum(1, "oops")
            """, "bad_vararg.ers");
        Assert.False(badArg.Success);
        Assert.Contains(badArg.Diagnostics, d => d.Code == "ERA204");

        // 负向校验 2：可变参数不在末尾报 ERA227
        var badPos = compiler.Compile("""
            function bad(...nums: int[], tail: int): int { return tail }
            """, "bad_varpos.ers");
        Assert.False(badPos.Success);
        Assert.Contains(badPos.Diagnostics, d => d.Code == "ERA227");
    }

    [Fact]
    public async Task StaticLocalVariable_PersistsAcrossCallsAndRespectsLexicalShadowing()
    {
        const string code = """
            function next_id(): int {
                static let seq: int = 0
                seq += 1
                if (true) {
                    let seq: int = 999
                    let ignored: int = seq
                }
                return seq
            }

            class Counter {
                public bump(): int {
                    static let hits: int = 10
                    hits += 5
                    return hits
                }
            }

            let c = new Counter()
            export let a: int = next_id()
            export let b: int = next_id()
            export let d: int = next_id()
            export let m1: int = c.bump()
            export let m2: int = c.bump()
            """;

        var rt = EraRuntime.CreateStandalone();
        var (compiled, res) = await rt.ExecuteAsync(code, "static_let.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var exports = res[0].Read<LuaTable>();
        Assert.Equal(1, exports["a"].Read<int>());
        Assert.Equal(2, exports["b"].Read<int>());
        Assert.Equal(3, exports["d"].Read<int>());
        Assert.Equal(15, exports["m1"].Read<int>());
        Assert.Equal(20, exports["m2"].Read<int>());
    }

    [Fact]
    public async Task LocalVariableSpillToTable_AvoidsLua200LocalLimitAcrossRealLuaVMs()
    {
        var sb = new StringBuilder();
        sb.AppendLine("function compute_many_locals(): int {");
        for (int i = 0; i < 240; i++)
        {
            sb.AppendLine($"    let v{i}: int = {i + 1}");
        }

        sb.AppendLine("    let sum: int = 0");
        for (int i = 0; i < 240; i++)
        {
            sb.AppendLine($"    sum += v{i}");
        }

        sb.AppendLine("    return sum");
        sb.AppendLine("}");
        sb.AppendLine("export let total: int = compute_many_locals()");

        string source = sb.ToString();
        int expected = 240 * 241 / 2;

        // 1. LuaCSharp
        var rt = EraRuntime.CreateStandalone();
        var (compiled, res) = await rt.ExecuteAsync(source, "many_locals.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        Assert.Contains("__era_locals_", compiled.LuaCode);
        Assert.Equal(expected, res[0].Read<LuaTable>()["total"].Read<int>());

        // 2. 真实 C Lua 5.4 (NLua) — 原生严格执行 200 local 上限，不溢出保护必炸！
        using var nluaEngine = EraEngine.CreateStandalone(new NLuaBackend(LuaTarget.Lua54));
        var (nluaRes, nluaVals) = await nluaEngine.ExecuteAsync(source, "many_locals_nlua.ers");
        Assert.True(nluaRes.Success);
        Assert.Equal((double)expected, Convert.ToDouble(nluaEngine.Backend.ReadDictionary(nluaVals[0]!)["total"]));

        // 3. MoonSharp (Lua 5.2)
        using var moonEngine = EraEngine.CreateStandalone(new MoonSharpBackend(LuaTarget.Lua52));
        var (moonRes, moonVals) = await moonEngine.ExecuteAsync(source, "many_locals_moon.ers");
        Assert.True(moonRes.Success);
        Assert.Equal((double)expected, Convert.ToDouble(moonEngine.Backend.ReadDictionary(moonVals[0]!)["total"]));
    }

    [Fact]
    public async Task SourceMap_DemanglesUnicodeIdentifiersInRuntimeErrors()
    {
        const string buggy = """
            const 角色状态: any = null
            const 数值 = 角色状态.生命值.当前
            """;

        var rt = EraRuntime.CreateStandalone();
        var ex = await Assert.ThrowsAsync<EraRuntimeException>(async () =>
            await rt.ExecuteAsync(buggy, "unicode_err.ers"));

        Assert.Contains("unicode_err.ers:2", ex.Message);
        Assert.Contains("角色状态", ex.Message);
        Assert.DoesNotContain("_u_", ex.Message);
    }

    [Fact]
    public async Task ErcSchema_ExportsTypedSymbolsAndHydratesRuntimeGlobals()
    {
        const string erc = """
            game()
                set_title("Starlight Chronicles")
                set_version(2)

            item("potion")
                set_name("生命药水")
                set_price(150)

            flag("chapter")
                set_default(1)
            """;

        const string ers = """
            export let title: string = Game.title
            export let doubled_price: int = Items.potion.price * 2
            export let initial_chapter: int = Flags.chapter.default
            """;

        var ws = EraWorkspace.Create("schema_demo");
        ws.AddBuildString("config/world.erc", erc);
        ws.AddBuildString("scripts/shop.ers", ers);
        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));

        // 拼写错误在编译期被强类型 Schema 拦截（ERA206）
        var badWs = EraWorkspace.Create("schema_bad");
        badWs.AddBuildString("config/world.erc", erc);
        badWs.AddBuildString("scripts/bad.ers", "let x = Items.potino_typo");
        var badBuild = await badWs.BuildAsync();
        Assert.False(badBuild.Success);
        Assert.Contains(badBuild.Diagnostics, d => d.Code == "ERA206");

        // 运行期水合验证（LuaCSharp）
        var rt = new EraRuntime(ws.Compiler.Catalog);
        await rt.LoadConfigAsync(erc, "config/world.erc");
        var (_, res) = await rt.ExecuteAsync(ers, "scripts/shop.ers");
        var exports = res[0].Read<LuaTable>();
        Assert.Equal("Starlight Chronicles", exports["title"].Read<string>());
        Assert.Equal(300, exports["doubled_price"].Read<int>());
        Assert.Equal(1, exports["initial_chapter"].Read<int>());

        // 运行期水合验证（NLua Lua 5.4）
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54), ws.Compiler.Catalog);
        await engine.LoadConfigAsync(erc, "config/world.erc");
        var (_, eRes) = await engine.ExecuteAsync(ers, "scripts/shop.ers");
        var eDict = engine.Backend.ReadDictionary(eRes[0]!);
        Assert.Equal("Starlight Chronicles", eDict["title"]);
        Assert.Equal(300.0, Convert.ToDouble(eDict["doubled_price"]));
    }

    [Fact]
    public async Task FirstClassResultType_WorksAcrossAllVmBackends()
    {
        const string code = """
            function safe_div(a: int, b: int): Result<int, string> {
                if (b == 0) {
                    return Err("div_by_zero")
                }
                return Ok(a / b)
            }

            let ok_res = safe_div(20, 4).map(v => v + 5)
            let err_res = safe_div(10, 0).map(v => v * 2).map_err(e => `err:${e}`)
            let chained = safe_div(40, 2).and_then(v => safe_div(v, 5))

            export let v_ok: int = ok_res.unwrap()
            export let v_fallback: int = err_res.unwrap_or(-1)
            export let v_err_msg: string = err_res.error ?? ""
            export let v_chain: int = chained.unwrap()
            export let v_is_ok: bool = ok_res.is_ok
            export let v_is_err: bool = err_res.is_err
            """;

        // 1. LuaCSharp
        var rt = EraRuntime.CreateStandalone();
        var (compiled, res) = await rt.ExecuteAsync(code, "result_test.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        var exports = res[0].Read<LuaTable>();
        Assert.Equal(10, exports["v_ok"].Read<int>());
        Assert.Equal(-1, exports["v_fallback"].Read<int>());
        Assert.Equal("err:div_by_zero", exports["v_err_msg"].Read<string>());
        Assert.Equal(4, exports["v_chain"].Read<int>());
        Assert.True(exports["v_is_ok"].Read<bool>());
        Assert.True(exports["v_is_err"].Read<bool>());

        // unwrap on Err 抛出受控运行时异常
        var panicEx = await Assert.ThrowsAsync<EraRuntimeException>(async () =>
            await rt.ExecuteAsync("let r: Result<int> = Err(\"boom\"); let x = r.unwrap()", "panic_res.ers"));
        Assert.Contains("boom", panicEx.Message);

        // 类型错误校验：返回 Result<int> 时不能返回 Ok("str")
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        var bad = compiler.Compile("""
            function f(): Result<int> { return Ok("not_an_int") }
            """, "bad_res.ers");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA204");

        // 2. 跨 VM 验证：NLua (Lua 5.4) + MoonSharp (Lua 5.2) + NuLua (Lua 5.4 & Luau)
        IEraLuaBackend[] backends =
        [
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(LuaTarget.Lua52),
            NuLuaBackend.CreateLua54(),
            NuLuaBackend.CreateLuau(),
        ];

        foreach (var backend in backends)
        {
            using var engine = EraEngine.CreateStandalone(backend);
            var (er, vals) = await engine.ExecuteAsync(code, $"result_{backend.BackendName}.ers");
            Assert.True(er.Success, $"{backend.BackendName}: {string.Join("\n", er.Diagnostics)}");
            var dict = engine.Backend.ReadDictionary(vals[0]!);
            Assert.Equal(10.0, Convert.ToDouble(dict["v_ok"]));
            Assert.Equal(-1.0, Convert.ToDouble(dict["v_fallback"]));
            Assert.Equal("err:div_by_zero", dict["v_err_msg"]);
            Assert.Equal(4.0, Convert.ToDouble(dict["v_chain"]));
        }
    }

    [Fact]
    public async Task FlowPrimitives_SupportAsyncSuspendResumeAndStageTransitions()
    {
        var flow = new EraFlowController();
        var rt = EraRuntime.CreateStandalone().UseFlow(flow);
        var log = new List<string>();

        const string titleScript = """
            let choice = Flow.suspend("choice", "欢迎来到星光咖啡馆", ["进入商店", "退出"])
            if (choice == "进入商店") {
                Flow.transition("shop", "from_title")
            }
            """;

        const string shopScript = """
            let stage = Flow.current_stage()
            let cmd = Flow.suspend("choice", `当前阶段:${stage}`, ["结束"])
            if (cmd == "结束") {
                Flow.transition("end")
            }
            """;

        var loopTask = rt.RunStageLoopAsync("title", async (stage, payload, ct) =>
        {
            log.Add($"{stage}:{payload}");
            if (stage == "title")
            {
                await rt.ExecuteAsync(titleScript, "title.ers", ct: ct);
                return false;
            }

            if (stage == "shop")
            {
                await rt.ExecuteAsync(shopScript, "shop.ers", ct: ct);
                return false;
            }

            return false;
        }).AsTask();

        // 第 1 次挂起（title 阶段）
        var req1 = await flow.WaitForSuspendAsync();
        Assert.Equal("choice", req1.Kind);
        Assert.Equal(2, req1.Choices.Count);
        Assert.True(flow.Resume("进入商店"));

        // 第 2 次挂起（shop 阶段）
        var req2 = await flow.WaitForSuspendAsync();
        Assert.Equal("当前阶段:shop", req2.Prompt);
        Assert.True(flow.Resume("结束"));

        var visited = await loopTask;
        Assert.Equal(["title", "shop", "end"], visited);
        Assert.Equal(["title:", "shop:from_title", "end:"], log);
    }

    [Fact]
    public async Task WorkspaceCheckAsync_ProducesCoverageAndDiagnosticReportWithoutWritingDisk()
    {
        string tmpOut = Path.Combine(Path.GetTempPath(), "erascript_check_" + Guid.NewGuid().ToString("N")[..8]);
        var ws = EraWorkspace.Create("check_demo", new EraWorkspaceOptions
        {
            OutputDirectory = tmpOut,
            EmitLuaFiles = true,
            EmitMetaLuaFile = true,
        });

        ws.AddBuildString("config/items.erc", """
            item("coffee")
                set_name("拿铁")
                set_price(30)
            flag("opened")
                set_default(true)
            """);
        ws.AddBuildString("scripts/calc.ers", """
            export function price_with_tax(): int {
                return Items.coffee.price + 3
            }
            """);
        ws.AddBuildString("kojo/opening.erk", """
            @TALK(PRIORITY: 100)
            @KOJO opening
                aria: 欢迎光临！[WAIT 0.25]
            """);

        var report = await ws.CheckAsync();
        Assert.True(report.Success, report.FormatSummary());
        Assert.Equal(3, report.TotalFiles);
        Assert.Equal(3, report.PassedFiles);
        Assert.Equal(0, report.FailedFiles);
        Assert.Equal(1.0, report.PassRate);
        Assert.Equal(1, report.ConfigFileCount);
        Assert.Equal(1, report.ScriptFileCount);
        Assert.Equal(1, report.KojoFileCount);
        Assert.True(report.ExportedSymbolCount >= 1);
        Assert.Equal(1, report.RegisteredConfigCounts["item"]);
        Assert.Equal(1, report.RegisteredConfigCounts["flag"]);
        Assert.Contains("PASS (3/3 passed", report.FormatSummary());
        Assert.False(Directory.Exists(tmpOut));

        // 失败工作台报告校验
        var badWs = EraWorkspace.Create("check_bad");
        badWs.AddBuildString("scripts/broken.ers", "let x: int = \"bad\"");
        var badReport = await badWs.CheckAsync();
        Assert.False(badReport.Success);
        Assert.Equal(1, badReport.FailedFiles);
        Assert.Contains("scripts/broken.ers", badReport.FailedFilePaths);
        Assert.True(badReport.DiagnosticsByCode.TryGetValue("ERA204", out int era204Count) && era204Count >= 1);
    }
}
