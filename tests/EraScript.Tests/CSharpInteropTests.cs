using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using Lua;
using Xunit;

namespace EraScript.Tests;

// 仅在类上贴一个 [EraModule]，所有 public 方法自动转 .ers 的 snake_case（并自动剥离 Async 后缀）！
[EraModule]
public sealed partial class GameApiModule
{
    public int PlayerDp { get; private set; } = 1000;
    public List<string> Log { get; } = [];

    public int AddDp(int amount)
    {
        PlayerDp += amount;
        Log.Add($"dp+{amount}");
        return PlayerDp;
    }

    public async ValueTask<string> AskChoiceAsync(string prompt, CancellationToken ct)
    {
        Log.Add($"ask:{prompt}");
        await Task.Delay(10, ct);
        return "accept";
    }
}

// 仅在类上贴一个 [EraHostType]，所有脚本兼容 public 属性与方法自动转 snake_case！
[EraHostType]
public sealed partial class PlayerProfile
{
    public string Name { get; set; } = "决斗者";
    public int Level { get; set; } = 5;

    public int LevelUp(int gain = 1)
    {
        Level += gain;
        return Level;
    }
}

public sealed class CSharpInteropTests
{
    [Fact]
    public async Task CSharpAndEraScript_FullBidirectionalInterop_WithEraRuntime()
    {
        using var rt = new EraRuntime().UseCoreStd();

        // 1. C# 通过 Roslyn 源生成器向 .ers 暴露模块与宿主对象（零手动成员注解！）
        var gameApi = new GameApiModule();
        gameApi.InstallToLua(rt.State);
        GameApiModule.RegisterToCatalog(rt.Compiler.Catalog);

        PlayerProfile.RegisterToCatalog(rt.Compiler.Catalog);
        var profile = new PlayerProfile();
        rt.SetGlobal("profile", profile.ToLuaTable());
        rt.Compiler.Catalog.RegisterGlobal("profile", rt.Compiler.Catalog.NamedTypes["PlayerProfile"]);

        // 2. C# 挂载异步台词演出处理器
        var dialogueLog = new List<string>();
        rt.UseSayHandler(async (req, ct) =>
        {
            await Task.Delay(5, ct);
            dialogueLog.Add($"{req.Expression}:{req.Text}");
        });

        var dmgTable = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 120 };
        rt.SetCharacter("dmg", dmgTable);

        // 3. 加载 Xmake 风格 .erc 配置与 .ers 脚本（统一使用 name: Type 参数与 record 语法）
        const string erc = """
            chara("dmg")
                set_id(101)
                set_name("黑魔导女孩")
                set_favor(120)
            """;
        await rt.LoadConfigAsync(erc, "data/chara/dmg.erc");

        string script = """
            record BattleSummary(total_dp: int, rank: string, choice: string)

            @Talk(priority: 200)
            function on_morning_talk(target_chara: Chara): bool {
                using target_chara
                smile("早安！要来决斗吗？")
                favor += 10
                return true
            }

            export function run_quest(bonus: int = 50): BattleSummary {
                const choice = GameApi.ask_choice("接受黑魔导女孩的挑战？")
                const newLevel = profile.level_up(1)
                const totalDp = GameApi.add_dp(bonus + newLevel * 10)
                return BattleSummary(totalDp, totalDp >= 1100 ? "S" : "A", choice)
            }
            """;

        var (_, moduleReturns) = await rt.ExecuteAsync(script, "quest.ers");
        var exports = moduleReturns[0].Read<LuaTable>();

        // 4. C# 主动调用 .ers 导出的 run_quest(100)（内部透明异步挂起）并读取返回的 record
        var runQuestFn = exports["run_quest"].Read<LuaFunction>();
        var questRes = await rt.CallAsync(runQuestFn, [100]);
        var summary = questRes[0].Read<LuaTable>();

        Assert.Equal(1160, summary["total_dp"].Read<double>()); // 1000 + 100 + 6 * 10
        Assert.Equal("S", summary["rank"].Read<string>());
        Assert.Equal("accept", summary["choice"].Read<string>());
        Assert.Equal(6, profile.Level);
        Assert.Equal(1160, gameApi.PlayerDp);
        Assert.Equal(["ask:接受黑魔导女孩的挑战？", "dp+160"], gameApi.Log);

        // 5. C# 主动触发 .ers 中声明的 [Talk] 钩子，并验证异步台词回调与角色状态修改
        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [dmgTable], stopOnHandled: true);
        Assert.Equal(1, fired);
        Assert.Equal(130, dmgTable["favor"].Read<double>());
        Assert.Equal(["smile:早安！要来决斗吗？"], dialogueLog);

        // 6. C# 读取 .ers 中注册的 chara 配置块
        var dmgCfg = rt.Configs.Find("chara", "dmg");
        Assert.NotNull(dmgCfg);
        Assert.Equal(101, dmgCfg!.Data["id"].Read<double>());
        Assert.Equal("黑魔导女孩", dmgCfg.Data["name"].Read<string>());
    }

    [Fact]
    public async Task CSharpAndEraScript_BackendAgnosticInterop_WorksOnNLuaAndMoonSharp()
    {
        IEraLuaBackend[] backends =
        [
            new LuaCSharpBackend(LuaTarget.Lua52),
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(LuaTarget.Lua52),
        ];

        foreach (var backend in backends)
        {
            using (backend)
            using (var engine = new EraEngine(backend).UseCoreStd())
            {
                engine.RegisterFunction("host_mul", (args, _) =>
                    new ValueTask<object?>(Convert.ToDouble(args[0]) * Convert.ToDouble(args[1])));

                var (_, ret) = await engine.ExecuteAsync("""
                    export function calc(a: int, b: int): int {
                        return host_mul(a, b) + 1
                    }
                    """, "math_bridge.ers");

                var exports = engine.Backend.ReadDictionary(ret[0]!);
                var calcRes = await engine.Backend.CallAsync(exports["calc"]!, [6.0, 7.0]);
                Assert.Equal(43.0, (double)calcRes[0]!);
            }
        }
    }

    [Fact]
    public void UnifiedSyntax_RejectsRemovedLegacyStyles()
    {
        var compiler = new EraCompiler();

        // 1. 拒绝旧 C 风格 `int dp` 参数，统一使用 `name: Type`
        Assert.False(compiler.Compile("record Bad(int dp, string rank)", "bad_rec.ers").Success);
        Assert.True(compiler.Compile("record Good(dp: int, rank: string = \"A\")", "good_rec.ers").Success);

        // 2. 拒绝旧 `implements` 关键字，统一使用 `: IInterface`
        Assert.False(compiler.Compile("interface I {} class C() implements I {}", "bad_impl.ers").Success);
        Assert.True(compiler.Compile("interface I {} class C() : I {}", "good_impl.ers").Success);

        // 3. 拒绝旧 `with { k = v }` 等号写法，统一使用 `with { k: v }`
        Assert.False(compiler.Compile("record R(a: int); const r = R(1) with { a = 2 }", "bad_with.ers").Success);
        Assert.True(compiler.Compile("record R(a: int); const r = R(1) with { a: 2 }", "good_with.ers").Success);

        // 4. 拒绝旧 `with (obj) { .x }` 块，统一使用 Jai `using obj`
        Assert.False(compiler.Compile("function f(c: Chara) { with (c) { .favor += 1 } }", "bad_with_blk.ers").Success);
        Assert.True(compiler.Compile("function f(c: Chara) { using c; favor += 1 }", "good_using.ers").Success);

        // 5. .ers 特性统一使用 `@Attr(...)` 装饰器语法，不再使用旧方括号 `[Attr(...)]`
        Assert.False(compiler.Compile("[Talk(priority: 100)]\nfunction legacy_hook() {}", "bad_attr.ers").Success);
        Assert.True(compiler.Compile("@Talk(priority: 100)\nfunction modern_hook() {}", "good_attr.ers").Success);
    }
}
