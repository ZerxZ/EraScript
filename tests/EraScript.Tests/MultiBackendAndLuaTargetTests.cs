using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using Xunit;

namespace EraScript.Tests;

public sealed class MultiBackendAndLuaTargetTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NuLuaCallbacksSurviveCollectionAfterConcurrentRegistration(bool luau)
    {
        var backends = Enumerable.Range(0, 8).Select(_ => luau
            ? (IEraLuaBackend)NuLuaBackend.CreateLuau() : NuLuaBackend.CreateLua54()).ToArray();
        try
        {
            Parallel.For(0, backends.Length, i =>
                backends[i].RegisterFunction("host_id", (_, _) => ValueTask.FromResult<object?>(i)));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            for (int i = 0; i < backends.Length; i++)
            {
                var values = await backends[i].ExecuteLuaAsync("return host_id()", "callbacks.lua");
                Assert.Equal(i, Convert.ToInt32(Assert.Single(values)));
            }
        }
        finally
        {
            foreach (var backend in backends) backend.Dispose();
        }
    }

    [Fact]
    public void LuaTargets_EmitStandardSpecificIdioms_For_Lua51_LuaJIT_Lua52_Lua53_Lua54_And_Luau()
    {
        var compiler = new EraCompiler();
        string code = """
            const limit = 10
            let sum = 0
            for (0..limit) {
                if (it == 2) {
                    continue
                }
                sum += it
            }
            const tag = sum > 20 ? "HIGH" : "LOW"
            return tag
            """;

        // 1. Lua 5.4：const 局部变量原生发射 <const> + goto 实现 continue
        var lua54 = compiler.Compile(code, "t.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua54));
        Assert.True(lua54.Success);
        Assert.Contains("local limit <const> = 10", lua54.LuaCode);
        Assert.Contains("goto __era_cont_", lua54.LuaCode);
        Assert.DoesNotContain("repeat", lua54.LuaCode);

        // 2. Lua 5.1：零 goto、零 <const>，continue 自动降级为 repeat..until true
        var lua51 = compiler.Compile(code, "t.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua51));
        Assert.True(lua51.Success);
        Assert.DoesNotContain("<const>", lua51.LuaCode);
        Assert.DoesNotContain("goto ", lua51.LuaCode);
        Assert.Contains("repeat", lua51.LuaCode);
        Assert.Contains("until true", lua51.LuaCode);

        // 3. LuaJIT / Lua 5.2 / Lua 5.3：使用 goto 实现 continue，无 Lua 5.4 <const>
        foreach (var target in new[] { LuaTarget.LuaJIT, LuaTarget.Lua52, LuaTarget.Lua53 })
        {
            var res = compiler.Compile(code, "t.ers", emitOptions: EraEmitOptions.ForTarget(target));
            Assert.True(res.Success);
            Assert.DoesNotContain("<const>", res.LuaCode);
            Assert.Contains("goto __era_cont_", res.LuaCode);
        }

        // 4. Roblox Luau：原生 continue、原生 += 复合赋值、原生内联 if..then..else 表达式
        var luau = compiler.Compile(code, "t.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Luau));
        Assert.True(luau.Success);
        Assert.Contains("continue", luau.LuaCode);
        Assert.Contains("sum += it", luau.LuaCode);
        Assert.Contains("(if (sum > 20) then \"HIGH\" else \"LOW\")", luau.LuaCode);
        Assert.DoesNotContain("goto ", luau.LuaCode);
    }

    public static IEnumerable<object[]> AllBackends()
    {
        yield return ["LuaCSharp (Lua 5.2)", (Func<IEraLuaBackend>)(() => new LuaCSharpBackend(LuaTarget.Lua52))];
        yield return ["NLua (C Lua 5.4)", (Func<IEraLuaBackend>)(() => new NLuaBackend(LuaTarget.Lua54))];
        yield return ["MoonSharp (Lua 5.2)", (Func<IEraLuaBackend>)(() => new MoonSharpBackend(LuaTarget.Lua52))];
        yield return ["MoonSharp (Lua 5.1 mode)", (Func<IEraLuaBackend>)(() => new MoonSharpBackend(LuaTarget.Lua51))];
        yield return ["NuLua (C Lua 5.4)", (Func<IEraLuaBackend>)(() => NuLuaBackend.CreateLua54())];
        yield return ["NuLua (Luau)", (Func<IEraLuaBackend>)(() => NuLuaBackend.CreateLuau())];
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task AllLuaBackends_RunSameEraScriptSuite_WithIdenticalResults_And_ZeroLuaStdLib(
        string label,
        Func<IEraLuaBackend> backendFactory)
    {
        using var backend = backendFactory();
        using var engine = new EraEngine(backend);

        // 1. 验证裸机沙箱隔离：任何后端都彻底屏蔽 Lua 内置库（os/io/debug/string/table/math/package 全为 nil），
        // 且编译期 ERA223 直接禁止 getmetatable，底层 VM 也防止通过字符串元表逃逸！
        var mtCompile = engine.Compiler.Compile("return getmetatable(\"\")", "mt_blocked.ers");
        Assert.False(mtCompile.Success);
        Assert.Contains(mtCompile.Diagnostics, d => d.Code == "ERA223");

        var (_, sandboxRes) = await engine.ExecuteAsync("""
            const leaked = [os, io, debug, string, table, math, package]
            return leaked.every(x => x is null)
            """, "sandbox.ers");
        Assert.True((bool)sandboxRes[0]!, $"[{label}] 沙箱应屏蔽全部 Lua 内置库");

        // 原生 Lua VM 层确认字符串元表受保护（为 nil 或已被 Luau 锁定为不可写，且无法访问 string.upper）
        var rawCheck = await backend.ExecuteLuaAsync("return getmetatable('')", "raw_mt_check.lua");
        Assert.True(
            rawCheck[0] is null || rawCheck[0] is false || rawCheck[0] is string,
            $"[{label}] 字符串元表不应暴露可写 table，实际: {rawCheck[0]}");

        if (backend is NLuaBackend nluaBackend)
        {
            Assert.Null(rawCheck[0]);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await nluaBackend.ExecuteLuaAsync("return ('abc').upper", "nlua_str_idx_check.lua"));
        }

        // 2. 启用纯 C# Opt-In CoreStd + 角色对象，跑完整现代 EraScript + Jai 综合测试！
        engine.UseCoreStd(rngSeed: 42);
        engine.SetCharacter("dmg", backend.CreateTable(new Dictionary<string, object?>
        {
            ["name"] = "黑魔导女孩",
            ["favor"] = 100.0,
        }));

        string fullScript = """
            enum Phase { Draw, Battle, End }
            record Bonus(dp: int, rank: string = "A")

            class Counter(public readonly label: string, public value: int = 0) {
                public add(delta: int) {
                    this.value += delta
                }
            }

            // 测试 continue + break + defer + Jai for + switch #complete + #through + 管道 + C# CoreStd
            let oddSum = 0
            for (0..8) {
                if (it % 2 == 0) {
                    continue
                }
                if (it == 7) {
                    break
                }
                oddSum += it // 1 + 3 + 5 = 9
            }

            let trace = []
            function test_defer(): int {
                defer trace.push("second")
                defer trace.push("first")
                return 77
            }
            const deferRet = test_defer()

            const phaseName = Phase.Battle switch #complete {
                Phase.Draw => "抽卡",
                Phase.Battle => "战斗",
                Phase.End => "结束"
            }

            let rewards = []
            switch ("S") {
                case "S":
                    rewards.push("UR")
                    #through
                case "A":
                    rewards.push("SR")
                case _:
                    rewards.push("N")
            }

            const c = new Counter("DMG", 10)
            c.add(5)
            const b = Bonus(c.value) with { rank: "S" }

            const top = [4, 1, 9, 2] |> filter(x => x > 1) |> sort_by(x => -x) |> take(2)

            using dmg
            smile("全后端一致性测试通过！")
            favor += 20

            const cnLen = Str.len("黑魔导女孩")
            const clamped = Math.clamp(120, 0, 100)

            return {
                oddSum: oddSum,
                deferRet: deferRet,
                traceCount: trace.length,
                trace0: trace[0],
                phaseName: phaseName,
                rewardsCount: rewards.length,
                bDp: b.dp,
                bRank: b.rank,
                top0: top[0],
                top1: top[1],
                favor: dmg.favor,
                cnLen: cnLen,
                clamped: clamped
            }
            """;

        var (compiled, res) = await engine.ExecuteAsync(fullScript, "conformance.ers");
        if (backend.TargetLua == LuaTarget.Lua54)
        {
            // 确认 NLua 真实在原生 C Lua 5.4 VM 中成功执行了 <const> 语法！
            Assert.Contains("<const>", compiled.LuaCode);
        }

        var resultMap = backend.ReadDictionary(res[0]!);
        Assert.Equal(9.0, resultMap["oddSum"]);
        Assert.Equal(77.0, resultMap["deferRet"]);
        Assert.Equal(2.0, resultMap["traceCount"]);
        Assert.Equal("first", resultMap["trace0"]);
        Assert.Equal("战斗", resultMap["phaseName"]);
        Assert.Equal(2.0, resultMap["rewardsCount"]); // UR + SR，不穿透到 _
        Assert.Equal(15.0, resultMap["bDp"]);
        Assert.Equal("S", resultMap["bRank"]);
        Assert.Equal(9.0, resultMap["top0"]);
        Assert.Equal(4.0, resultMap["top1"]);
        Assert.Equal(120.0, resultMap["favor"]);
        Assert.Equal(5.0, resultMap["cnLen"]);
        Assert.Equal(100.0, resultMap["clamped"]);

        var say = Assert.Single(engine.SayHistory);
        Assert.Equal("smile", say.Expression);
        Assert.Equal("全后端一致性测试通过！", say.Text);
    }

    [Fact]
    public async Task BuildErsWorkspace_CanSelectTargetLuaStandard()
    {
        using var rt = new EraRuntime().UseCoreStd().UseWorkspace();
        var (_, res) = await rt.ExecuteAsync("""
            const ws = Workspace.create("luau_bundle")
            Workspace.set_target(ws, "luau")
            Workspace.add_build_string(ws, "loop.ers", "let x = 0; for (0..3) { if (it == 1) { continue } x += it }")
            const report = Workspace.build(ws)
            return report.lua_by_file["loop.ers"]
            """, "build_luau.ers");

        string emitted = res[0].Read<string>();
        Assert.Contains("continue", emitted);
        Assert.Contains("x += it", emitted);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task SandboxLimits_AbortsInfiniteLoopsAndRecursion_WithExactSourceLine_AcrossAllBackends(
        string label,
        Func<IEraLuaBackend> backendFactory)
    {
        using var backend = backendFactory();
        using var engine = new EraEngine(backend)
            .UseCoreStd()
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 200, ExecutionTimeout: TimeSpan.FromSeconds(2)));

        // 1. 无限 while 循环必须被安全中止并还原出 .ers 精确行号
        string infiniteLoop = """
            let i = 0
            while (true) {
                i += 1
            }
            """;

        var loopEx = await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
            await engine.ExecuteAsync(infiniteLoop, "evil_loop.ers"));
        Assert.Equal(EraSandboxViolationKind.InstructionLimitExceeded, loopEx.Kind);
        Assert.Equal("evil_loop.ers", loopEx.SourceFile);
        Assert.True(loopEx.SourceLine >= 2, $"[{label}] 期望还原出循环行号 >= 2，实际 {loopEx.SourceLine}");

        // 2. 无限递归同样在栈溢出前被步数配额安全拦截
        string infiniteRec = """
            function boom(n: int): int {
                return boom(n + 1)
            }
            return boom(0)
            """;

        var recEx = await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
            await engine.ExecuteAsync(infiniteRec, "evil_rec.ers"));
        Assert.Equal(EraSandboxViolationKind.InstructionLimitExceeded, recEx.Kind);
        Assert.Equal("evil_rec.ers", recEx.SourceFile);
        Assert.Equal(1, recEx.SourceLine);

        // 3. 拦截之后同一个引擎实例依然健康，可以正常执行合法脚本！
        var (_, okRes) = await engine.ExecuteAsync("let s = 0; for (1..=5) { s += it } return s", "healthy.ers");
        Assert.Equal(15.0, okRes[0]);
    }

    [Fact]
    public async Task EraRuntime_SandboxLimits_EnforcesMaxStepsAndExecutionTimeout()
    {
        using var rt = new EraRuntime()
            .UseCoreStd()
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100));

        var stepEx = await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
            await rt.ExecuteAsync("""
                let x = 0
                while (true) {
                    x += 1
                }
                """, "rt_loop.ers"));
        Assert.Equal(EraSandboxViolationKind.InstructionLimitExceeded, stepEx.Kind);
        Assert.Equal("rt_loop.ers", stepEx.SourceFile);

        // 测试基于真实墙钟时间的 ExecutionTimeout
        rt.UseSandboxLimits(new EraSandboxLimits(ExecutionTimeout: TimeSpan.FromMilliseconds(25)));
        var timeoutEx = await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
            await rt.ExecuteAsync("""
                let x = 0
                while (true) {
                    x += 1
                }
                """, "rt_timeout.ers"));
        Assert.Equal(EraSandboxViolationKind.ExecutionTimeoutExceeded, timeoutEx.Kind);
        Assert.Equal("rt_timeout.ers", timeoutEx.SourceFile);
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task ObjectShorthand_WithUsingAndWithCopy_WorksIdenticallyAcrossAllBackends(
        string label,
        Func<IEraLuaBackend> backendFactory)
    {
        using var backend = backendFactory();
        using var engine = new EraEngine(backend).UseCoreStd();
        engine.SetCharacter("aria", backend.CreateTable(new Dictionary<string, object?>
        {
            ["name"] = "艾莉娅",
            ["call_name"] = "艾莉娅",
            ["favor"] = 70.0,
        }));

        string script = """
            record Order(item: string, price: int, tier: string)

            function summarize(barista: Chara) {
                using barista
                const phase_name = "星夜特调"
                const best_score = 98
                const tier = "S"
                const perks = ["星尘滤挂包", "双倍声望印章"]
                const base = Order("手冲", 120, "A")
                const patch = { price: 330 }
                const final_order = base with { ...patch, tier }

                return {
                    phase: phase_name,
                    call_name,
                    favor,
                    best_score,
                    tier,
                    perks,
                    revenue: final_order.price,
                    final_tier: final_order.tier,
                }
            }

            const report = summarize(aria)
            return {
                phase: report.phase,
                call_name: report.call_name,
                favor: report.favor,
                best_score: report.best_score,
                tier: report.tier,
                perk_count: report.perks.length,
                revenue: report.revenue,
                final_tier: report.final_tier,
            }
            """;

        var (compiled, res) = await engine.ExecuteAsync(script, "shorthand_runtime.ers");
        Assert.True(compiled.Success, $"[{label}] 编译失败: {string.Join("; ", compiled.Diagnostics)}");
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);

        var map = backend.ReadDictionary(res[0]!);
        Assert.Equal("星夜特调", map["phase"]);
        Assert.Equal("艾莉娅", map["call_name"]);
        Assert.Equal(70.0, map["favor"]);
        Assert.Equal(98.0, map["best_score"]);
        Assert.Equal("S", map["tier"]);
        Assert.Equal(2.0, map["perk_count"]);
        Assert.Equal(330.0, map["revenue"]);
        Assert.Equal("S", map["final_tier"]);

        // 静态推导同样保留简写属性形状，拼写错误触发 ERA214 警告
        var typoCheck = engine.Compiler.Compile("""
            const best_score = 98
            const tier = "S"
            const report = { best_score, tier }
            const bad = report.best_scor
            """, "shorthand_typo.ers");
        Assert.True(typoCheck.Success);
        Assert.Contains(typoCheck.Diagnostics, d =>
            d.Code == "ERA214" &&
            d.Severity == DiagnosticSeverity.Warning &&
            d.Message.Contains("best_scor") &&
            d.Message.Contains("best_score"));
    }
}
