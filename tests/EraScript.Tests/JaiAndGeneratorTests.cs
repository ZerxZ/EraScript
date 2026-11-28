using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Runtime;
using Lua;
using Xunit;

namespace EraScript.Tests;

// ==================== 用于验证 Roslyn 源生成器的自定义宿主绑定（零成员特性，自动转 .ers snake_case） ====================

[EraModule("DuelMath")]
public static partial class TestDuelMathModule
{
    public static int CalcDamage(int atk, int def, double mult = 1.0) =>
        (int)Math.Max(0, (atk - def) * mult);

    public static async ValueTask<int> FetchBonusAsync(int baseVal, CancellationToken ct)
    {
        await Task.Delay(10, ct);
        return baseVal + 77;
    }
}

[EraGlobal]
public sealed partial class TestStoryGlobals
{
    public List<string> Events { get; } = [];

    public void EmitFx(string fxName) => Events.Add(fxName);
}

[EraHostType("DuelCard")]
public sealed partial class TestDuelCard
{
    public string Name { get; set; } = "黑魔导女孩";
    public int Atk { get; set; } = 2000;

    [EraIgnore]
    public int InternalDebugSecret { get; set; } = 999;

    public int Boost(int delta)
    {
        Atk += delta;
        return Atk;
    }

    [EraName("power_surge")]
    public int MultiplyAtk(int factor)
    {
        Atk *= factor;
        return Atk;
    }
}

[EraHostType("DuelRecordCard")]
public sealed partial record TestDuelRecordCard
{
    public string Title { get; set; } = "青眼白龙";
    public int Power { get; set; } = 3000;
}

public sealed class JaiAndGeneratorTests
{
    [Fact]
    public async Task JaiDefer_RunsLifoOnEarlyReturn_PreservesReturnValue_And_HandlesLoopBreak()
    {
        using var rt = new EraRuntime().UseCoreStd();
        var trace = new List<string>();
        rt.RegisterFunction("trace", (ctx, _) =>
        {
            trace.Add(ctx.GetArgument<string>(0));
            return new(ctx.Return());
        });

        string code = """
            function run_scene(early: bool): int {
                trace("enter")
                defer trace("cleanup_outer_1")
                defer {
                    trace("cleanup_outer_2a")
                    trace("cleanup_outer_2b")
                }

                let score = 10
                defer {
                    score = 999 // 验证 return 先求值暂存，再跑 defer！
                }

                if (early) {
                    trace("early_return")
                    return score
                }

                return 42
            }

            const r = run_scene(true)

            // 验证循环内 break 触发循环体的 defer
            for (0..5) {
                defer trace(`iter_end_${it}`)
                trace(`iter_${it}`)
                if (it == 1) {
                    break
                }
            }

            return r
            """;

        var (_, res) = await rt.ExecuteAsync(code, "jai_defer.ers");
        Assert.Equal(10, res[0].Read<double>());
        Assert.Equal(
        [
            "enter",
            "early_return",
            "cleanup_outer_2a",
            "cleanup_outer_2b",
            "cleanup_outer_1",
            "iter_0",
            "iter_end_0",
            "iter_1",
            "iter_end_1",
        ], trace);
    }

    [Fact]
    public async Task JaiUsing_ImportsMembersWithoutNesting_And_DetectsAmbiguityERA209()
    {
        using var rt = new EraRuntime().UseCoreStd();
        var dmgTable = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 100 };
        rt.SetCharacter("dmg", dmgTable);

        string code = """
            function talk_with_using() {
                using dmg
                smile("不用缩进大括号也能直接说话啦！")
                favor += 25
            }

            talk_with_using()
            return dmg.favor
            """;

        var (_, res) = await rt.ExecuteAsync(code, "jai_using.ers");
        Assert.Equal(125, res[0].Read<double>());
        var say = Assert.Single(rt.SayHistory);
        Assert.Equal("smile", say.Expression);
        Assert.Equal("不用缩进大括号也能直接说话啦！", say.Text);

        // 验证两个 using 目标都拥有同名成员 'favor' 时，编译器报静态歧义错 ERA209
        var compiler = new EraCompiler();
        string ambiguous = """
            function bad(a: Chara, b: Chara) {
                using a
                using b
                const x = favor
            }
            """;
        var comp = compiler.Compile(ambiguous, "using_ambiguous.ers");
        Assert.False(comp.Success);
        Assert.Contains(comp.Diagnostics, d => d.Code == "ERA209" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task JaiForLoops_SupportRanges_Inclusive_ImplicitItAndIndex_And_ReverseIteration()
    {
        using var rt = new EraRuntime().UseCoreStd();

        string code = """
            let sumExcl = 0
            for (0..5) {
                sumExcl += it
            }

            let sumIncl = 0
            for (0..=5) {
                sumIncl += it
            }

            let revRange = []
            for (< 0..4) {
                revRange.push(it)
            }

            const cards = ["A", "B", "C"]
            let forwardPairs = []
            for (cards) {
                forwardPairs.push(`${it_index}:${it}`)
            }

            let revCards = []
            for (< cards) {
                revCards.push(`${it_index}:${it}`)
            }

            return {
                sumExcl: sumExcl,
                sumIncl: sumIncl,
                revRange: revRange,
                forwardPairs: forwardPairs,
                revCards: revCards
            }
            """;

        var (_, res) = await rt.ExecuteAsync(code, "jai_for.ers");
        var tbl = res[0].Read<LuaTable>();

        Assert.Equal(10, tbl["sumExcl"].Read<double>()); // 0+1+2+3+4
        Assert.Equal(15, tbl["sumIncl"].Read<double>()); // 0+1+2+3+4+5

        var revRange = tbl["revRange"].Read<LuaTable>();
        Assert.Equal(4, revRange.ArrayLength);
        Assert.Equal(3, revRange[1].Read<double>());
        Assert.Equal(0, revRange[4].Read<double>());

        var fwd = tbl["forwardPairs"].Read<LuaTable>();
        Assert.Equal("0:A", fwd[1].Read<string>());
        Assert.Equal("2:C", fwd[3].Read<string>());

        var rev = tbl["revCards"].Read<LuaTable>();
        Assert.Equal("2:C", rev[1].Read<string>());
        Assert.Equal("0:A", rev[3].Read<string>());
    }

    [Fact]
    public async Task JaiComptime_HashAssert_And_HashRun_FoldConstantsAtCompileTime()
    {
        using var rt = new EraRuntime().UseCoreStd();

        string validCode = """
            const base_lp = 8_000
            #assert(base_lp == 8000, "基础生命值必须为 8000")

            function tri_sum(n: int): int {
                let total = 0
                for (1..=n) {
                    total += it
                }
                return total
            }

            const folded = #run tri_sum(10)
            #assert(folded == 55, "1..=10 的三角和必须为 55")
            return folded
            """;

        var (compiled, res) = await rt.ExecuteAsync(validCode, "jai_comptime.ers");
        Assert.Equal(55, res[0].Read<double>());
        // 验证 #run 在编译期已彻底折叠为常量 55，生成的 Lua 代码中零运行期调用！
        Assert.Contains("local folded = 55", compiled.LuaCode);

        // 验证失败的 #assert 报编译错误 ERA210
        var bad = rt.Compiler.Compile("""
            const lp = 4000
            #assert(lp == 8000, "LP 不符合大师规则")
            """, "bad_assert.ers");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA210" && d.Message.Contains("LP 不符合大师规则"));
    }

    [Fact]
    public async Task RoslynSourceGenerator_BindsModule_AsyncMethod_Globals_And_HostType_ZeroReflection()
    {
        using var rt = new EraRuntime().UseCoreStd();

        // 全部使用 Roslyn 源生成器自动生成的 InstallToLua / RegisterToCatalog / ToLuaTable！
        TestDuelMathModule.InstallToLua(rt.State);
        TestDuelMathModule.RegisterToCatalog(rt.Compiler.Catalog);

        var storyGlobals = new TestStoryGlobals();
        storyGlobals.InstallToLua(rt.State);
        TestStoryGlobals.RegisterToCatalog(rt.Compiler.Catalog);

        TestDuelCard.RegisterToCatalog(rt.Compiler.Catalog);
        var cardType = Assert.IsType<EraScript.Semantics.HostObjectType>(rt.Compiler.Catalog.NamedTypes["DuelCard"]);
        Assert.DoesNotContain("internal_debug_secret", cardType.Members.Keys);
        Assert.Contains("power_surge", cardType.Members.Keys);

        var card = new TestDuelCard();
        var cardTable = card.ToLuaTable();
        Assert.False(cardTable.ContainsKey("internal_debug_secret"));
        rt.SetGlobal("ace", cardTable);
        rt.Compiler.Catalog.RegisterGlobal("ace", cardType);

        string code = """
            emit_fx("summon_flash")
            const dmg1 = DuelMath.calc_damage(2500, 1500)
            const dmg2 = DuelMath.calc_damage(2500, 1500, 1.5)
            // 源生成器生成的异步宿主函数：脚本层零 await 自动挂起！
            const asyncBonus = DuelMath.fetch_bonus(100)
            const boostedAtk = ace.boost(500)
            const surgedAtk = ace.power_surge(2)
            // 双向写回代理：boost / power_surge 后 ace.atk 实时同步，且脚本内直接 += 写回 C# 实例属性！
            const liveAfterSurge = ace.atk
            ace.atk += 250
            ace.name = "混沌黑魔导女孩"
            return [dmg1, dmg2, asyncBonus, boostedAtk, ace.name, surgedAtk, liveAfterSurge]
            """;

        var (_, res) = await rt.ExecuteAsync(code, "source_gen.ers");
        var arr = res[0].Read<LuaTable>();

        Assert.Equal(1000, arr[1].Read<double>());
        Assert.Equal(1500, arr[2].Read<double>());
        Assert.Equal(177, arr[3].Read<double>());
        Assert.Equal(2500, arr[4].Read<double>());
        Assert.Equal("混沌黑魔导女孩", arr[5].Read<string>());
        Assert.Equal(5000, arr[6].Read<double>());
        Assert.Equal(5000, arr[7].Read<double>());
        Assert.Equal(5250, card.Atk);
        Assert.Equal("混沌黑魔导女孩", card.Name);
        Assert.Equal(["summon_flash"], storyGlobals.Events);
    }

    [Fact]
    public async Task RoslynSourceGenerator_InstallToBackendAndRecordHostTypeWriteBack_WorksAcrossAllThreeBackends()
    {
        Func<EraScript.Runtime.Abstractions.IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(EraScript.CodeGen.LuaTarget.Lua52),
            () => new EraScript.Runtime.NLua.NLuaBackend(EraScript.CodeGen.LuaTarget.Lua54),
            () => new EraScript.Runtime.MoonSharp.MoonSharpBackend(EraScript.CodeGen.LuaTarget.Lua52),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraScript.Runtime.Abstractions.EraEngine(makeBackend());

            TestDuelMathModule.InstallToBackend(engine.Backend);
            TestDuelMathModule.RegisterToCatalog(engine.Compiler.Catalog);

            var storyGlobals = new TestStoryGlobals();
            storyGlobals.InstallToBackend(engine.Backend);
            TestStoryGlobals.RegisterToCatalog(engine.Compiler.Catalog);

            TestDuelCard.RegisterToCatalog(engine.Compiler.Catalog);
            TestDuelRecordCard.RegisterToCatalog(engine.Compiler.Catalog);

            var card = new TestDuelCard();
            var recCard = new TestDuelRecordCard();
            engine.SetGlobal("ace", card.ToBackendTable(engine.Backend));
            engine.Compiler.Catalog.RegisterGlobal("ace", engine.Compiler.Catalog.NamedTypes["DuelCard"]);
            engine.SetGlobal("dragon", recCard.ToBackendTable(engine.Backend));
            engine.Compiler.Catalog.RegisterGlobal("dragon", engine.Compiler.Catalog.NamedTypes["DuelRecordCard"]);

            var (_, res) = await engine.ExecuteAsync("""
                emit_fx("cross_vm_fx")
                const dmg = DuelMath.calc_damage(3000, 1800, 1.5)
                ace.boost(400)
                const afterBoost = ace.atk
                ace.atk += 100
                dragon.power += 500
                dragon.title = "究极青眼白龙"
                return [dmg, afterBoost, dragon.power]
                """, "gen_cross_backend.ers");

            var arr = engine.Backend.ReadArray(res[0]!);
            Assert.Equal(1800.0, Convert.ToDouble(arr[0]));
            Assert.Equal(2400.0, Convert.ToDouble(arr[1]));
            Assert.Equal(3500.0, Convert.ToDouble(arr[2]));
            Assert.Equal(2500, card.Atk);
            Assert.Equal(3500, recCard.Power);
            Assert.Equal("究极青眼白龙", recCard.Title);
            Assert.Equal(["cross_vm_fx"], storyGlobals.Events);
        }
    }

    [Fact]
    public async Task JaiPatternMatching_EnumComplete_ThroughFallthrough_RangeAndOrPatterns()
    {
        using var rt = new EraRuntime().UseCoreStd();

        string code = """
            enum DuelPhase {
                Draw,
                Standby,
                Main1,
                Battle,
                Main2,
                End
            }

            // 1. #complete 枚举穷尽表达式匹配 + Or-模式（无需 _ 通配符，0 警告！）
            function describe_phase(p: DuelPhase): string {
                return p switch #complete {
                    DuelPhase.Draw | DuelPhase.Standby => "准备阶段",
                    DuelPhase.Main1 | DuelPhase.Main2 => "主要阶段",
                    DuelPhase.Battle => "战斗阶段",
                    DuelPhase.End => "结束阶段"
                }
            }

            // 2. 区间模式（0..50 / 50..=100）
            function tier(score: int): string {
                return score switch {
                    0..50 => "C",
                    50..80 => "B",
                    80..=100 => "S",
                    _ => "X"
                }
            }

            // 3. Jai 风格 switch 语句：默认无隐式穿透 + 显式 #through 级联奖励
            function grant_rewards(rank: string): string[] {
                let items: string[] = []
                switch (rank) {
                    case "S":
                        items.push("UR_TICKET")
                        #through
                    case "A":
                        items.push("SR_TICKET")
                        #through
                    case "B" | "C":
                        items.push("DP_PACK")
                    case _:
                        items.push("CONSOLATION")
                }
                return items
            }

            return {
                p1: describe_phase(DuelPhase.Battle),
                p2: describe_phase(DuelPhase.Main2),
                t1: tier(49),
                t2: tier(50),
                t3: tier(100),
                sRewards: grant_rewards("S"),
                bRewards: grant_rewards("B"),
                dRewards: grant_rewards("D")
            }
            """;

        var (compiled, res) = await rt.ExecuteAsync(code, "jai_match.ers");
        Assert.Empty(compiled.Diagnostics); // #complete 覆盖全部枚举成员，连 ERA208 告警也没有！

        var tbl = res[0].Read<LuaTable>();
        Assert.Equal("战斗阶段", tbl["p1"].Read<string>());
        Assert.Equal("主要阶段", tbl["p2"].Read<string>());
        Assert.Equal("C", tbl["t1"].Read<string>());
        Assert.Equal("B", tbl["t2"].Read<string>());
        Assert.Equal("S", tbl["t3"].Read<string>());

        var sRew = tbl["sRewards"].Read<LuaTable>();
        Assert.Equal(3, sRew.ArrayLength);
        Assert.Equal("UR_TICKET", sRew[1].Read<string>());
        Assert.Equal("SR_TICKET", sRew[2].Read<string>());
        Assert.Equal("DP_PACK", sRew[3].Read<string>());

        var bRew = tbl["bRewards"].Read<LuaTable>();
        Assert.Equal(1, bRew.ArrayLength);
        Assert.Equal("DP_PACK", bRew[1].Read<string>());

        var dRew = tbl["dRewards"].Read<LuaTable>();
        Assert.Equal(1, dRew.ArrayLength);
        Assert.Equal("CONSOLATION", dRew[1].Read<string>());

        // 4. 校验 #complete 漏掉枚举成员时直接报编译错误 ERA212（列出缺失成员名）
        var incomplete = rt.Compiler.Compile("""
            enum Phase { Draw, Battle, End }
            function f(p: Phase): string {
                return p switch #complete {
                    Phase.Draw => "d"
                }
            }
            """, "incomplete.ers");
        Assert.False(incomplete.Success);
        Assert.Contains(incomplete.Diagnostics, d => d.Code == "ERA212" && d.Message.Contains("Battle") && d.Message.Contains("End"));

        // 5. 校验 #through 写在 switch 外时报编译错误 ERA213
        var badThrough = rt.Compiler.Compile("""
            function bad() {
                #through
            }
            """, "bad_through.ers");
        Assert.False(badThrough.Success);
        Assert.Contains(badThrough.Diagnostics, d => d.Code == "ERA213");
    }
}
