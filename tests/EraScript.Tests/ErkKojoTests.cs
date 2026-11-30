using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class ErkKojoTests
{
    [Fact]
    public async Task Erk_ModernEraBasicTextFirstKojo_ExecutesDialogueChoicesConditionsAndActions()
    {
        using var rt = new EraRuntime().UseCoreStd();
        var alice = new LuaTable
        {
            ["name"] = "爱丽丝",
            ["favor"] = 60,
            ["talents"] = new LuaTable { ["lover"] = true },
        };
        var rival = new LuaTable { ["name"] = "对手" };
        var world = new LuaTable
        {
            ["dp"] = 1000,
            ["flags"] = new LuaTable { ["has_secret"] = false },
        };
        rt.SetCharacter("alice", alice);
        rt.SetCharacter("rival", rival);
        rt.SetGlobal("world", world);

        var narrations = new List<string>();
        var eventsLog = new List<string>();
        string chosenId = "coop";

        rt.RegisterFunction("nar", (ctx, _) =>
        {
            narrations.Add(ctx.GetArgument<string>(0));
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("bgm", (ctx, _) =>
        {
            eventsLog.Add($"bgm:{ctx.GetArgument<string>(0)}");
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("trans", (ctx, _) =>
        {
            string kind = ctx.GetArgument<string>(0);
            var opts = ctx.GetArgument<LuaTable>(1);
            eventsLog.Add($"trans:{kind}:{opts["bg"].Read<string>()}");
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("ask", (ctx, _) =>
        {
            var opts = ctx.GetArgument<LuaTable>(0);
            eventsLog.Add($"ask_count:{opts.ArrayLength}");
            ctx.Return(chosenId);
            return ValueTask.FromResult(1);
        });

        string kojoSource = """
            // 现代 EraBasic 文本优先口上（.erk）：统一 @ 前缀大写英文指令（@TALK / @KOJO / @IF / @ELSE / @CHOICE / @DO / @RETURN）！
            @TALK(PRIORITY: 250, ONCE: true)
            @KOJO first_meet
                @DO trans("fade", { time: 1.5, bg: "night_street", clear_chars: true })
                @DO bgm("night_theme")

                夜色降临，街道外下起了细雨。
                alice(surprised): 咦？[-]你这么晚还在这里吗？
                rival(smirk)：哼，[shake][se boom]别浪费时间了。
                (smile): 别在意他，我们一起行动吧！[>]

                @IF alice.talents.lover
                    (blush): 有你在身边，我一点都不怕，{player}！
                @ELSE
                    (smile): 我们一起加油吧！

                @CHOICE "solo" 独自迎战
                    alice(excited): 交给你了！
                    @DO world.dp += 100
                @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
                    alice(happy): 让我们并肩作战吧！
                    @DO alice.favor += 15
                    @DO world.dp += 300
                @CHOICE "secret" 隐藏路线 [WHEN: world.flags.has_secret]
                    @DO world.dp += 999

                @DO {
                    const bonus = Math.floor(alice.favor / 5)
                    world.dp += bonus
                }

                @RETURN true
            """;

        var (compiled, _) = await rt.LoadKojoAsync(kojoSource, "kojo/alice/daily_talk.erk");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        Assert.Equal(EraFileKind.Kojo, compiled.FileKind);

        // ParaTranz AST 提取（旁白、角色(表情)、(表情)省略角色、中文冒号、? 选项与 reason 全部精准入库！）
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "夜色降临，街道外下起了细雨。" && e.Key.StartsWith("kojo.alice.daily_talk.first_meet."));
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original.Contains("这么晚") && e.Context.Contains("expr: surprised"));
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original.Contains("浪费时间") && e.Context.Contains("speaker: rival"));
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original.Contains("一起行动") && e.Context.Contains("speaker: alice") && e.Context.Contains("expr: smile"));
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "和搭档配合" && e.Context.Contains("speaker: choice"));
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "需要好感 >= 50" && e.Context.Contains("expr: reason"));

        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [], stopOnHandled: true);
        Assert.Equal(1, fired);

        Assert.Contains("trans:fade:night_street", eventsLog);
        Assert.Contains("bgm:night_theme", eventsLog);
        Assert.Contains("ask_count:3", eventsLog);
        Assert.Single(narrations);
        Assert.Equal("夜色降临，街道外下起了细雨。", narrations[0]);

        Assert.Equal(5, rt.SayHistory.Count);
        Assert.Equal("surprised", rt.SayHistory[0].Expression);
        Assert.Equal("smirk", rt.SayHistory[1].Expression);
        Assert.Equal("smile", rt.SayHistory[2].Expression);
        Assert.Equal("blush", rt.SayHistory[3].Expression);
        Assert.Equal("happy", rt.SayHistory[4].Expression);

        // 60 + 15 = 75; dp = 1000 + 300 + floor(75 / 5) = 1315
        Assert.Equal(75, alice["favor"].Read<double>());
        Assert.Equal(1315, world["dp"].Read<double>());
    }

    [Fact]
    public void Erk_ReportsExactLineNumbers_ForInvalidExpressionTraitAndConfigBlock()
    {
        var compiler = new EraCompiler();

        // 第 3 行表情拼错（smiel），第 4 行素質拼错（lovre）
        string badKojo = """
            @KOJO check_errors @TALK(PRIORITY: 100)
                alice(smile): 这句没问题
                alice(smiel): 表情拼错了！
                @IF alice.talents.lovre
                    (happy): 素質拼错了！
            """;

        var res = compiler.Compile(badKojo, "kojo/alice/err.erk");
        Assert.False(res.Success);
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA206" && d.Span.Line == 3);
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA207" && d.Span.Line == 4);

        string configInKojo = """
            chara "alice" {
                name: "非法放在口上里的角色声明"
            }
            """;
        var resCfg = compiler.Compile(configInKojo, "kojo/alice/bad_cfg.erk");
        Assert.False(resCfg.Success);
        Assert.Contains(resCfg.Diagnostics, d => d.Code == "ERA218");
    }

    [Fact]
    public async Task Erk_EventKojoRunsAcrossAllThreeLuaBackends()
    {
        string eventKojo = """
            @EVENT("morning_visit")
            @KOJO on_visit(ctx)
                @IF !ctx.allowed
                    @RETURN
                (excited): 欢迎回来，{player}！
                @DO self.favor += 5
            """;

        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var selfObj = engine.Backend.CreateTable();
            engine.Backend.SetTableField(selfObj, "favor", 10.0);
            engine.SetCharacter("self", selfObj);

            var (compiled, _) = await engine.LoadKojoAsync(eventKojo, "kojo/alice/visit.erk");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

            var ctxObj = engine.Backend.CreateTable();
            engine.Backend.SetTableField(ctxObj, "allowed", true);

            int fired = await engine.InvokeHooksAsync("Event", [ctxObj]);
            Assert.Equal(1, fired);
            Assert.Single(engine.SayHistory);
            Assert.Equal("excited", engine.SayHistory[0].Expression);
            Assert.Equal("欢迎回来，{player}！", engine.SayHistory[0].Text);
            Assert.Equal(15.0, Convert.ToDouble(engine.Backend.ReadDictionary(selfObj)["favor"]));
        }
    }

    [Fact]
    public async Task Ers_StandaloneTypedLuaSuperset_WorksWithoutAnyEraGlobals()
    {
        var standaloneCatalog = HostTypeCatalog.CreateStandalone();
        Assert.False(standaloneCatalog.NamedTypes.ContainsKey("Chara"));
        Assert.False(standaloneCatalog.Globals.ContainsKey("world"));
        Assert.False(standaloneCatalog.Globals.ContainsKey("nar"));

        string pureSupersetScript = """
            // 独立 .ers 脚本：零领域耦合的带类型 Lua 超集（沉浸式可读性：渐进推导 + interface/record/class + Jai 特性，零泛型体操）
            interface IScorable {
                score(): int
            }

            record ScoreSummary(name: string, score: int)

            class Player(public name = "Anon", public pts = 10) : IScorable {
                public score() {
                    return this.pts * 2
                }
            }

            function highest(items: IScorable[]): IScorable? {
                let best: IScorable? = null
                for (items) {
                    if (best is null) {
                        best = it
                    } else if (it.score() > best.score()) {
                        best = it
                    }
                }
                return best
            }

            const p1 = new Player("Alice", 25)
            const p2 = new Player("Bob", 40)
            const winner = highest([p1, p2])
            if (winner is null) return ScoreSummary("none", 0)

            const summary = ScoreSummary(winner.score() >= 80 ? "Bob" : "Alice", winner.score())
            return summary.name + ":" + summary.score
            """;

        using (var rt = EraRuntime.CreateStandalone(useCoreStd: true))
        {
            var (compiled, res) = await rt.ExecuteAsync(pureSupersetScript, "ranking.ers");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
            Assert.Equal("Bob:80", res[0].Read<string>());
        }

        using (var nlua = EraEngine.CreateStandalone(new NLuaBackend(LuaTarget.Lua54)))
        {
            var (compiled, res) = await nlua.ExecuteAsync(pureSupersetScript, "ranking.ers");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
            Assert.Contains("<const>", compiled.LuaCode);
            Assert.Equal("Bob:80", res[0]?.ToString());
        }
    }

    [Fact]
    public void ErkParser_BrokenIfConditionWithElseIf_NeverInfiniteLoops()
    {
        const string brokenErk = """
            @TALK(PRIORITY: 100)
            @KOJO broken_if
                @IF 1 + + *
                    hello
                @ELSEIF 2 == 2
                    world
                @ELSE
                    fallback
            """;

        var (_, diags) = EraScript.Parsing.ErkKojoParser.Parse(brokenErk, "broken.erk");
        Assert.NotEmpty(diags);
    }
}
