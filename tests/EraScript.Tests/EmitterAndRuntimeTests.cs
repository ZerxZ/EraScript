using EraScript.Runtime;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class EmitterAndRuntimeTests
{
    [Fact]
    public async Task BareSandbox_HasZeroLuaStdLib_And_CoreStdIsPureCSharpOptIn()
    {
        using var bare = new EraRuntime();

        // 验证裸机沙箱里没有任何 Lua 内置库（os/io/debug/string/table/math/package 全部为 nil）
        var (_, bareRes) = await bare.ExecuteAsync("""
            const leaked = [os, io, debug, string, table, math, package, Math, Str, Rng]
            return leaked.every(x => x is null)
            """, "sandbox.ers");

        Assert.True(bareRes[0].Read<bool>());

        // 启用纯 C# Opt-In CoreStd 后，Math / UTF-8 Str / 可设种子 Rng 全部可用且精准
        using var rt = new EraRuntime().UseCoreStd(rngSeed: 12345);
        var (_, res) = await rt.ExecuteAsync("""
            const clamped = Math.clamp(150, 0, 100)
            const cnLen = Str.len("黑魔导女孩")
            const cnSub = Str.sub("黑魔导女孩", 0, 3)
            const roll1 = Rng.next_int(1, 1000)
            return [clamped, cnLen, cnSub, roll1]
            """, "corestd.ers");

        var arr = res[0].Read<LuaTable>();
        Assert.Equal(100, arr[1].Read<double>());
        Assert.Equal(5, arr[2].Read<double>());
        Assert.Equal("黑魔导", arr[3].Read<string>());

        // 相同种子必然产生完全一致的确定性随机数
        using var rt2 = new EraRuntime().UseCoreStd(rngSeed: 12345);
        var (_, res2) = await rt2.ExecuteAsync("return Rng.next_int(1, 1000)", "rng2.ers");
        Assert.Equal(arr[4].Read<double>(), res2[0].Read<double>());
    }

    [Fact]
    public async Task ModernCSharp_RecordWith_ClassPrimaryCtor_BoundMethod_SwitchPatterns_NullOps_And_Slices()
    {
        using var rt = new EraRuntime().UseCoreStd();

        string code = """
            interface IScorer {
                score(): int
            }

            record Reward(dp: int, rank: string = "A")

            class MatchState(
                public readonly name: string,
                public turns: int = 0
            ) : IScorer {
                private bonus = 10
                public static base_dp = 100

                public get is_long: bool => this.turns >= 5

                public add_turn(delta: int = 1) {
                    this.turns += delta
                }

                public score(): int {
                    return MatchState.base_dp + this.turns * 20 + this.bonus
                }
            }

            const s = new MatchState("Kaiba", 2)
            const detachedAdd = s.add_turn
            detachedAdd(3) // 脱离调用点调用依然绑定正确 this！

            const r1 = Reward(s.score())
            const r2 = r1 with { rank: "S" }

            const grade = r2 switch {
                { dp: >= 200, rank: "S" } => "LEGEND",
                { dp: >= 150 } => "GREAT",
                _ => "NORMAL"
            }

            // 验证 ?? 严格只对 null 回退，false 不会被覆盖！
            const keepFalse = false ?? true
            let maybeVal: int? = null
            maybeVal ??= 42

            const nums = [10, 20, 30, 40, 50]
            const last = nums[^1]
            const mid = nums[1..4]

            return {
                turns: s.turns,
                is_long: s.is_long,
                r1_rank: r1.rank,
                r2_dp: r2.dp,
                r2_rank: r2.rank,
                grade: grade,
                keepFalse: keepFalse,
                maybeVal: maybeVal,
                last: last,
                mid_len: mid.length,
                mid_first: mid[0],
                mid_last: mid[^1]
            }
            """;

        var (_, res) = await rt.ExecuteAsync(code, "csharp_features.ers");
        var tbl = res[0].Read<LuaTable>();

        Assert.Equal(5, tbl["turns"].Read<double>());
        Assert.True(tbl["is_long"].Read<bool>());
        Assert.Equal("A", tbl["r1_rank"].Read<string>());
        Assert.Equal(210, tbl["r2_dp"].Read<double>());
        Assert.Equal("S", tbl["r2_rank"].Read<string>());
        Assert.Equal("LEGEND", tbl["grade"].Read<string>());
        Assert.False(tbl["keepFalse"].Read<bool>());
        Assert.Equal(42, tbl["maybeVal"].Read<double>());
        Assert.Equal(50, tbl["last"].Read<double>());
        Assert.Equal(3, tbl["mid_len"].Read<double>());
        Assert.Equal(20, tbl["mid_first"].Read<double>());
        Assert.Equal(40, tbl["mid_last"].Read<double>());
    }

    [Fact]
    public async Task YueScriptAndJsHighlights_Pipe_ChainedCmp_In_WithBlock_ListComp_Destructure_And_Spread()
    {
        using var rt = new EraRuntime().UseCoreStd();

        // 注入一个模拟 Chara 表，验证 with (dmg) { .smile("..."); .favor += 15 }
        var dmgTable = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 120 };
        rt.SetCharacter("dmg", dmgTable);

        string code = """
            let calls = 0
            function get_val(): int {
                calls += 1
                return 100
            }

            // 链式比较保证中间表达式仅求值一次
            const inRange = 50 <= get_val() < 200
            const inList = "dark" in ["light", "dark", "earth"]
            const notInList = "wind" not in ["light", "dark"]

            // 列表推导 + 管道 + 排序 + 切片
            const raw = [5, 1, 8, 3, 2, 7]
            const doubled = [x * 2 for x of raw if x >= 3]
            const topTwo = doubled |> sort_by(x => -x) |> take(2)

            // 数组展开 + 解构 + rest
            const merged = [0, ...topTwo, 99]
            const [first, second, ...rest] = merged

            // Jai using 作用域成员导入（无缩进嵌套）
            using dmg
            smile("今天也要一起决斗哦！")
            favor += 15

            return {
                inRange: inRange,
                calls: calls,
                inList: inList,
                notInList: notInList,
                first: first,
                second: second,
                restLen: rest.length,
                rest0: rest[0],
                favor: dmg.favor
            }
            """;

        var (_, res) = await rt.ExecuteAsync(code, "yue_js.ers");
        var tbl = res[0].Read<LuaTable>();

        Assert.True(tbl["inRange"].Read<bool>());
        Assert.Equal(1, tbl["calls"].Read<double>()); // 中间表达式只求值了一次！
        Assert.True(tbl["inList"].Read<bool>());
        Assert.True(tbl["notInList"].Read<bool>());
        Assert.Equal(0, tbl["first"].Read<double>());
        Assert.Equal(16, tbl["second"].Read<double>());
        Assert.Equal(2, tbl["restLen"].Read<double>());
        Assert.Equal(14, tbl["rest0"].Read<double>());
        Assert.Equal(135, tbl["favor"].Read<double>());

        var say = Assert.Single(rt.SayHistory);
        Assert.Equal("smile", say.Expression);
        Assert.Equal("今天也要一起决斗哦！", say.Text);
    }

    [Fact]
    public async Task AsyncHostSuspension_WithoutScriptAwait_And_AttributeHookPriority()
    {
        using var rt = new EraRuntime().UseCoreStd();
        var log = new List<string>();

        // 注册异步 C# 宿主函数：真实 await Task.Delay，但 EraScript 剧本中无需写任何 await！
        rt.RegisterFunction("ask", async (ctx, ct) =>
        {
            var prompt = ctx.GetArgument<string>(0);
            log.Add($"ask:{prompt}");
            await Task.Delay(15, ct);
            return ctx.Return("accept");
        });

        rt.RegisterFunction("record_step", (ctx, _) =>
        {
            log.Add(ctx.GetArgument<string>(0));
            return new(ctx.Return());
        });

        string code = """
            @Talk(priority: 100)
            function low_priority_talk() {
                record_step("low")
            }

            @Talk(priority: 250, once: true)
            function high_priority_event() {
                record_step("high:before_ask")
                const choice = ask("要接受挑战吗？")
                record_step(`high:after_ask:${choice}`)
                return true
            }
            """;

        await rt.ExecuteAsync(code, "async_hooks.ers");

        // 第 1 次触发：高优先级(250)钩子先跑、在 ask() 处无缝异步挂起并恢复、返回 true 拦截低优先级
        int fired1 = await rt.Hooks.InvokeAsync(rt.State, "Talk", stopOnHandled: true);
        Assert.Equal(1, fired1);
        Assert.Equal(["high:before_ask", "ask:要接受挑战吗？", "high:after_ask:accept"], log);

        // 第 2 次触发：因 once: true，高优先级不再触发，落入低优先级(100)
        log.Clear();
        int fired2 = await rt.Hooks.InvokeAsync(rt.State, "Talk", stopOnHandled: true);
        Assert.Equal(1, fired2);
        Assert.Equal(["low"], log);
    }

    [Fact]
    public async Task ModuleImport_And_SourceMapErrorRemapping()
    {
        using var rt = new EraRuntime().UseCoreStd();
        rt.UseModuleResolver(path => path switch
        {
            "lib/calc.ers" => """
                export function double_dp(x: int): int {
                    return x * 2
                }
                """,
            _ => null,
        });

        var (_, res) = await rt.ExecuteAsync("""
            import { double_dp } from "lib/calc.ers"
            return double_dp(25)
            """, "main.ers");
        Assert.Equal(50, res[0].Read<double>());

        // 验证运行期报错时 SourceMap 精确映射回原始 .ers 行号
        string buggy = """
            const a = 1
            const b = 2
            const nilObj: any = null
            const boom = nilObj.missing_field.deeper
            """;

        var ex = await Assert.ThrowsAsync<EraRuntimeException>(async () =>
            await rt.ExecuteAsync(buggy, "buggy_script.ers"));

        Assert.Contains("buggy_script.ers:4", ex.Message);
    }

    [Fact]
    public void Compiler_HandlesLongElseIfChain_WithoutStackOverflow()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("export function dispatch(x: int): int {");
        for (int i = 0; i < 400; i++)
        {
            sb.AppendLine(i == 0 ? $"    if (x == {i}) {{" : $"    }} else if (x == {i}) {{");
            sb.AppendLine($"        return {i * 2}");
        }

        sb.AppendLine("    } else {");
        sb.AppendLine("        return -1");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        var compiler = new EraCompiler(EraScript.Semantics.HostTypeCatalog.CreateStandalone());
        var result = compiler.Compile(sb.ToString(), "long_chain.ers");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Contains("elseif (x == 399) then", result.LuaCode);
    }

    [Fact]
    public async Task LuaEmitter_LoopWithContinueAndTrailingReturn_ExecutesCleanlyInLua54()
    {
        const string code = """
            function find_first_even(): int {
                let i: int = 0
                while (i < 5) {
                    i += 1
                    if (i % 2 != 0) {
                        continue
                    }
                    let matched: int = i
                    return matched
                }
                return -1
            }

            let 累加: string = "a"
            for (角色_ID of 1..4) {
                累加 += `${角色_ID}`
            }
            export let out_even: int = find_first_even()
            export let out_str: string = 累加
            """;

        var rt = EraRuntime.CreateStandalone();
        var exec = await rt.ExecuteAsync(code, "loop_ret.ers", throwOnCompileErrors: true);
        Assert.True(exec.CompileResult.Success, string.Join("\n", exec.CompileResult.Diagnostics));
        var exports = exec.ReturnValues[0].Read<LuaTable>();
        Assert.Equal(2, exports["out_even"].Read<int>());
        Assert.Equal("a123", exports["out_str"].Read<string>());
    }
}
