using EraScript.CodeGen;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using Xunit;

namespace EraScript.Tests;

public sealed class MultiBackendAndLuaTargetTests
{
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
    }

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task AllLuaBackends_RunSameEraScriptSuite_WithIdenticalResults_And_ZeroLuaStdLib(
        string label,
        Func<IEraLuaBackend> backendFactory)
    {
        using var backend = backendFactory();
        using var engine = new EraEngine(backend);

        // 1. 验证裸机沙箱隔离：任何后端都彻底屏蔽 Lua 内置库（os/io/debug/string/table/math/package 全为 nil）
        var (_, sandboxRes) = await engine.ExecuteAsync("""
            const leaked = [os, io, debug, string, table, math, package]
            return leaked.every(x => x is null)
            """, "sandbox.ers");
        Assert.True((bool)sandboxRes[0]!, $"[{label}] 沙箱应屏蔽全部 Lua 内置库");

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
}
