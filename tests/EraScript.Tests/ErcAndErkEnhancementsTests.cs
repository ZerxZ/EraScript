using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Lexing;
using EraScript.Localization;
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

public sealed class ErcAndErkEnhancementsTests
{
    [Fact]
    public async Task Erc_KeyedGame_InheritedDefaults_FlagsToWorld_CharaExpressions_And_Extends_AllWork()
    {
        const string defaultsErc = """
            set_stamina(1000)
            set_energy(800)
            set_schedule({ morning: "counter", evening: "terrace" })
            """;

        const string worldErc = """
            const BASE_PRICE = 120

            game("starlight_cafe")
                set_name("星光咖啡馆")
                set_version("0.3.0")
                set_starting_coins(300)

            talent("bravery")
                set_name("胆量")
                set_kind("graded")
                set_range(-1, 1)
                set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

            flag("vip_guest")
                set_scope("global")
                set_type("bool")
                set_default(false)

            location("counter")
                set_name("吧台")
                set_connections("terrace")

            location("terrace")
                set_name("露台")
                set_connections("counter")

            item("latte")
                set_name("焦糖拿铁")
                set_price(BASE_PRICE)
                set_max_stack(10)

            item("iced_latte")
                extends("latte")
                set_name("冰焦糖拿铁")
                set_price(140)
            """;

        const string ariaErc = """
            includes("../base_defaults.erc")

            chara("aria")
                set_id(1001)
                set_name("艾莉娅")
                set_color("#60a5fa")
                add_expressions("wink")
                set_relation("leo", 130)
                set_skill("cooking", 3)
                set_schedule_slot("evening", "terrace")
            """;

        const string leoErc = """
            includes("../base_defaults.erc")

            chara("leo")
                set_id(1002)
                set_name("雷欧")
                set_color("#f59e0b")
            """;

        const string scriptErs = """
            // 1. 带键名 game("starlight_cafe") 也能强类型访问 Game.id / Game.name / Game.starting_coins
            export let g_id: string = Game.id
            export let g_name: string = Game.name
            export let g_coins: int = Game.starting_coins

            // 2. 继承自 base_defaults.erc 的字段与 const 表达式保留精确静态类型
            export let a_stamina: int = Charas.aria.stamina
            export let l_price: int = Items.latte.price
            export let il_price: int = Items.iced_latte.price
            export let il_stack: int = Items.iced_latte.max_stack

            // 3. flag("vip_guest") 强类型联动到 world.flags.vip_guest: bool
            export let vip: bool = world.flags.vip_guest
            """;

        const string kojoErk = """
            @TALK(PRIORITY: 100)
            @KOJO wink_check
                // self 自动绑定为 aria（含 add_expressions("wink") 专属表情白名单！）
                .wink: 偷偷眨个眼~
                aria.wink: 只有艾莉娅会这个表情！
            """;

        var ws = EraWorkspace.Create("erc_full_demo");
        ws.AddBuildString("data/base_defaults.erc", defaultsErc);
        ws.AddBuildString("data/world.erc", worldErc);
        ws.AddBuildString("data/chara/aria.erc", ariaErc);
        ws.AddBuildString("data/chara/leo.erc", leoErc);
        ws.AddBuildString("scripts/check.ers", scriptErs);
        ws.AddBuildString("kojo/aria/wink.erk", kojoErk);

        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));

        // ParaTranz 本地化自动提取了 talent.bravery 的 labels 对象值！
        Assert.Contains(build.ParaTranzEntries, e => e.Key == "talent.bravery.labels.-1" && e.Original == "怯懦");
        Assert.Contains(build.ParaTranzEntries, e => e.Key == "talent.bravery.labels.1" && e.Original == "坚毅");

        // 在真实运行时中依次加载编译后的 .erc（含 extends 继承展开）与 .ers、.erk！
        var rt = new EraRuntime(ws.Compiler.Catalog)
            .UseModuleResolver(p => p.EndsWith("base_defaults.erc", StringComparison.OrdinalIgnoreCase) ? "" : null);
        var worldFlags = new LuaTable { ["vip_guest"] = true };
        var worldTbl = new LuaTable { ["flags"] = worldFlags };
        rt.SetGlobal("world", worldTbl);
        var ariaTbl = new LuaTable { ["name"] = "艾莉娅" };
        rt.SetCharacter("aria", ariaTbl);

        foreach (var unit in build.Units.Where(u => u.FileKind == EraFileKind.Config))
        {
            await rt.State.DoStringAsync(unit.CompileResult.LuaCode, unit.VirtualPath);
        }

        var (_, res) = await rt.ExecuteAsync(scriptErs, "scripts/check.ers");
        var exports = res[0].Read<LuaTable>();
        Assert.Equal("starlight_cafe", exports["g_id"].Read<string>());
        Assert.Equal("星光咖啡馆", exports["g_name"].Read<string>());
        Assert.Equal(300, exports["g_coins"].Read<int>());
        Assert.Equal(1000, exports["a_stamina"].Read<int>());
        Assert.Equal(120, exports["l_price"].Read<int>());
        Assert.Equal(140, exports["il_price"].Read<int>());
        Assert.Equal(10, exports["il_stack"].Read<int>()); // 继承自 latte!
        Assert.True(exports["vip"].Read<bool>());

        // 运行 .erk（无需单独设置全局 self，自动回落绑定 aria！）
        await rt.LoadKojoAsync(kojoErk, "kojo/aria/wink.erk");
        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", []);
        Assert.Equal(1, fired);
        Assert.Equal(2, rt.SayHistory.Count);
        Assert.Equal("wink", rt.SayHistory[0].Expression);
        Assert.Equal("艾莉娅", rt.SayHistory[0].Speaker.Read<LuaTable>()["name"].Read<string>());

        // 验证 leo 没有 wink 表情会触发编译期 ERA206 报错
        var badLeoErk = new EraCompiler(ws.Compiler.Catalog).Compile("""
            @KOJO bad_wink
                .wink: 雷欧不会眨眼！
            """, "kojo/leo/bad.erk");
        Assert.False(badLeoErk.Success);
        Assert.Contains(badLeoErk.Diagnostics, d => d.Code == "ERA206");
    }

    [Fact]
    public async Task Erc_WorkspaceIntegrityChecks_CatchDuplicatesDanglingRefsAndInvalidFields()
    {
        var ws = EraWorkspace.Create("erc_bad_integrity");
        ws.AddBuildString("data/world.erc", """
            location("counter")
                set_name("吧台")
                set_connections("ghost_room")

            flag("bad_flag")
                set_scope("mars")
                set_type("bool")
                set_default(123)

            item("bad_item")
                set_price(-50)
                set_max_stack(0)
            """);
        ws.AddBuildString("data/chara/a.erc", """
            chara("aria")
                set_id(1001)
                set_color("not-a-color")
                set_relations({ unknown_pal: 50 })
                set_schedule({ morning: "missing_loc" })
            """);
        ws.AddBuildString("data/chara/b.erc", """
            chara("aria")
                set_id(1001)
                extends("nonexistent_base")
            """);

        var report = await ws.CheckAsync();
        Assert.False(report.Success);
        // ERA222: 非法 scope / flag default 类型不匹配 / price < 0 / max_stack < 1 / 非法 color
        Assert.True(report.DiagnosticsByCode.GetValueOrDefault("ERA222") >= 5, report.FormatSummary());
        // ERA228: 重复 chara("aria") + 重复 id(1001)
        Assert.True(report.DiagnosticsByCode.GetValueOrDefault("ERA228") >= 2, report.FormatSummary());
        // ERA229: 悬空 connections / relations / schedule / extends
        Assert.True(report.DiagnosticsByCode.GetValueOrDefault("ERA229") >= 4, report.FormatSummary());
    }

    [Fact]
    public async Task Erk_NewDirectives_RandomMatchCallJumpWhile_InterpolationAndEscaping_ExecuteCleanly()
    {
        const string kojo = """
            /* 块注释：测试 @MATCH / @RANDOM / @WHILE / @CALL / @JUMP / ${expr} / > 转义 */
            @KOJO helper_greet(bonus: int)
                aria.happy: 额外奖励 ${bonus} 点！

            @KOJO outro
                .smile: 明天见，{player}！
                @RETURN true

            @TALK(PRIORITY: 200)
            @KOJO rich_scene
                > 时间: 下午三点，阳光正好。
                > @这不是指令而是纯旁白。

                @MATCH world.slot
                    @CASE "morning"
                        aria.smile: 早安！现在好感 ${aria.favor}。
                    @CASE "evening" | "night"
                        aria.blush: 晚安！现在好感 ${aria.favor}。
                    @CASE _
                        aria.normal: 你好！

                @RANDOM
                    @CASE [WEIGHT: 0]
                        aria.angry: 这条权重 0 绝不触发
                    @CASE [WHEN: aria.favor >= 50, WEIGHT: 5]
                        aria.excited: 命中加权随机台词！

                @DO let loop_cnt = 0
                @WHILE loop_cnt < 2
                    @DO loop_cnt += 1
                    @DO world.dp += 10
                    @IF loop_cnt == 2
                        @BREAK

                @CHOICE "buy" 购买拿铁 (${world.dp}G)
                    @CALL helper_greet(25)
                @CHOICE "leave" 离开
                    @RETURN false

                @JUMP outro
            """;

        var rt = new EraRuntime().UseCoreStd(rngSeed: 42);
        var narrations = new List<string>();
        var choiceLabels = new List<string>();
        rt.SetGlobal("nar", new LuaFunction((ctx, _) =>
        {
            narrations.Add(ctx.GetArgument<string>(0));
            return new(ctx.Return());
        }));
        rt.SetGlobal("ask", new LuaFunction((ctx, _) =>
        {
            var opts = ctx.GetArgument<LuaTable>(0);
            for (int i = 1; i <= opts.ArrayLength; i++)
            {
                choiceLabels.Add(opts[i].Read<LuaTable>()["label"].Read<string>());
            }

            return new(ctx.Return("buy"));
        }));

        var aria = new LuaTable { ["favor"] = 60.0 };
        var world = new LuaTable { ["slot"] = "evening", ["dp"] = 100.0 };
        rt.SetCharacter("aria", aria);
        rt.SetGlobal("world", world);

        var (compiled, _) = await rt.LoadKojoAsync(kojo, "kojo/aria/rich.erk");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));

        // ParaTranz 提取包含 ${expr} 的模板台词与选项文案（归一化为 {expr} 占位符）
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "时间: 下午三点，阳光正好。");
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "晚安！现在好感 {aria.favor}。");
        Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "购买拿铁 ({world.dp}G)");

        int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", []);
        Assert.Equal(1, fired);
        Assert.Equal(["时间: 下午三点，阳光正好。", "@这不是指令而是纯旁白。"], narrations);
        Assert.Equal("购买拿铁 (120G)", choiceLabels[0]);
        Assert.Equal(120, world["dp"].Read<double>());
        Assert.Equal(4, rt.SayHistory.Count);
        Assert.Equal("晚安！现在好感 60。", rt.SayHistory[0].Text);
        Assert.Equal("命中加权随机台词！", rt.SayHistory[1].Text);
        Assert.Equal("额外奖励 25 点！", rt.SayHistory[2].Text);
        Assert.Equal("明天见，{player}！", rt.SayHistory[3].Text);

        // 跨 VM 校验（NLua Lua 5.4 + MoonSharp Lua 5.2 + NuLua Lua 5.4）
        IEraLuaBackend[] backends = [new NLuaBackend(LuaTarget.Lua54), new MoonSharpBackend(LuaTarget.Lua52), NuLuaBackend.CreateLua54()];
        foreach (var backend in backends)
        {
            using var engine = new EraEngine(backend).UseCoreStd(rngSeed: 42);
            engine.RegisterFunction("nar", (_, _) => ValueTask.FromResult<object?>(null));
            engine.RegisterFunction("ask", (_, _) => ValueTask.FromResult<object?>("buy"));
            var aTbl = engine.Backend.CreateTable();
            engine.Backend.SetTableField(aTbl, "favor", 60.0);
            engine.SetCharacter("aria", aTbl);
            var wTbl = engine.Backend.CreateTable();
            engine.Backend.SetTableField(wTbl, "slot", "evening");
            engine.Backend.SetTableField(wTbl, "dp", 100.0);
            engine.SetGlobal("world", wTbl);

            var (cRes, _) = await engine.LoadKojoAsync(kojo, "kojo/aria/rich.erk");
            Assert.True(cRes.Success, $"{backend.BackendName}: {string.Join("\n", cRes.Diagnostics)}");
            Assert.Equal(1, await engine.InvokeHooksAsync("Talk"));
            Assert.Equal(4, engine.SayHistory.Count);
            Assert.Equal("命中加权随机台词！", engine.SayHistory[1].Text);
        }
    }

    [Fact]
    public void Erk_ChoiceValidation_CatchesDuplicateIdsAndInvalidMetaTypes()
    {
        var compiler = new EraCompiler();
        const string badChoices = """
            @KOJO bad_choices
                @CHOICE "dup" 选项一 [WHEN: 123]
                    旁白一
                @CHOICE "dup" 选项二 [LOCK: true, REASON: 456]
                    旁白二
            """;

        var res = compiler.Compile(badChoices, "kojo/aria/bad_choices.erk");
        Assert.False(res.Success);
        Assert.Contains(res.Diagnostics, d => d.Code == "ERA228");
        Assert.True(res.Diagnostics.Count(d => d.Code == "ERA204") >= 2, string.Join("\n", res.Diagnostics));
    }

    [Fact]
    public async Task ErcDomainWords_AreNotLexerKeywords_ZeroConflictWithErsAndDsl()
    {
        // 1. 词法层不再将 chara/talent/flag/item/location/game/include/defaults 视为关键字
        var (tokens, lexDiags) = EraLexer.Tokenize("chara talent flag item location game include defaults");
        Assert.Empty(lexDiags);
        Assert.Equal(8, tokens.Count);
        Assert.All(tokens, t => Assert.Equal(EraTokenKind.Identifier, t.Kind));

        // 2. .ers 脚本中可自由用作变量名、参数名、函数名，零关键字冲突
        const string ersCode = """
            function include(defaults: int): int {
                return defaults + 1
            }

            function item(chara: int, talent: int, flag: int, location: int, game: int): int {
                let defaults = include(chara)
                return defaults + talent + flag + location + game
            }

            let game = 10
            let chara = 2
            let talent = 3
            let flag = 4
            let location = 5
            return item(chara, talent, flag, location, game)
            """;

        using var rt = new EraRuntime().UseCoreStd();
        var (ersRes, retVals) = await rt.ExecuteAsync(ersCode, "no_conflict.ers");
        Assert.True(ersRes.Success, string.Join("\n", ersRes.Diagnostics));
        Assert.Equal(25, retVals[0].Read<double>());

        // 3. .erc 全面统一为纯 Xmake 风格 DSL（includes / defaults / 自定义 ConfigKind 均无损工作），而旧式花括号关键字写法已彻底废除！
        var compiler = new EraCompiler();
        compiler.Catalog.RegisterConfigKind("card_pack");

        const string xmakeErc = """
            includes("./common.erc")

            defaults()
                set_stamina(900)

            chara("aria")
                set_name("艾莉亚")
            chara_end()

            item("latte")
                set_name("拿铁")
                set_price(50)

            card_pack("starter")
                set_name("初始卡包")
            card_pack_end()
            """;
        var xmakeRes = compiler.Compile(xmakeErc, "data/xmake_style.erc");
        Assert.True(xmakeRes.Success, string.Join("\n", xmakeRes.Diagnostics));
        Assert.Contains(xmakeRes.Ast!.Declarations, d => d is IncludeDecl { Path: "./common.erc" });
        Assert.Contains(xmakeRes.Ast!.Declarations, d => d is DefaultsDecl);
        Assert.Contains(xmakeRes.Ast!.Declarations, d => d is ConfigDecl { Kind: "chara", Key: "aria" });
        Assert.Contains(xmakeRes.Ast!.Declarations, d => d is ConfigDecl { Kind: "item", Key: "latte" });
        Assert.Contains(xmakeRes.Ast!.Declarations, d => d is ConfigDecl { Kind: "card_pack", Key: "starter" });

        const string legacyBraceErc = """
            include "./common.erc"
            defaults {
                stamina: 900,
            }
            item "latte" {
                name: "拿铁",
                price: 50,
            }
            """;
        var braceRes = compiler.Compile(legacyBraceErc, "data/legacy_brace.erc");
        Assert.False(braceRes.Success);
        Assert.Contains(braceRes.Diagnostics, d => d.Code == "ERA100");
    }

    [Fact]
    public async Task Erc_AutoIncludeDefaults_DirectoryCascade_KindScoping_And_NoAutoOptOut()
    {
        // 验证：
        // 1. 根目录 data/_defaults.erc 按实体类型 defaults("chara") / defaults("item") 隔离默认配置，不污染 game/location
        // 2. 子目录 data/chara/_defaults.erc 自动继承并叠加在 data/_defaults.erc 之上，不重复应用外层 add_* 条目
        // 3. data/chara/aria.erc 与 data/world.erc 零 includes(...) 样板，且即使先入队再入队 _defaults.erc 也能自动拓扑排序
        // 4. data/chara/boss/_defaults.erc 使用 no_auto_defaults() 阻断祖先链，仅作用于 boss 子目录
        // 5. data/chara/solo.erc 使用 no_auto_defaults() 阻断自身继承
        var ws = EraWorkspace.Create("auto_defaults_test", new EraWorkspaceOptions
        {
            TargetLua = LuaTarget.Lua54,
        });

        // 故意先添加叶子文件，再添加目录默认文件，验证隐式拓扑排序
        ws.AddBuildString("data/chara/aria.erc", """
            chara("aria")
                set_name("艾莉娅")
                add_tags("barista")
            """);

        ws.AddBuildString("data/chara/solo.erc", """
            no_auto_defaults()
            chara("solo")
                set_name("独行者")
                set_stamina(500)
            """);

        ws.AddBuildString("data/chara/boss/queen.erc", """
            chara("queen")
                set_name("女王")
            """);

        ws.AddBuildString("data/chara/boss/_defaults.erc", """
            no_auto_defaults()
            set_stamina(9999)
            add_tags("boss")
            """);

        ws.AddBuildString("data/world.erc", """
            game("demo")
                set_name("演示")
            item("potion")
                set_name("药水")
            location("counter")
                set_name("吧台")
            """);

        ws.AddBuildString("data/chara/_defaults.erc", """
            set_energy(800)
            add_tags("chara_base")
            """);

        ws.AddBuildString("data/_defaults.erc", """
            defaults("chara")
                set_stamina(1000)
                set_energy(600)
                add_tags("global_chara")
                set_schedule({ morning: "counter" })

            defaults("item")
                set_max_stack(99)
            """);

        ws.AddBuildString("scripts/check.ers", """
            export function verify(): int {
                let s: int = Charas.aria.stamina
                let e: int = Charas.aria.energy
                let m: int = Items.potion.max_stack
                let b: int = Charas.queen.stamina
                return s + e + m + b
            }
            """);

        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));

        // 验证 _defaults.erc 排在所有依赖它们的后代文件之前
        var cfgOrder = build.Units.Where(u => u.FileKind == EraFileKind.Config).Select(u => u.VirtualPath).ToList();
        Assert.True(cfgOrder.IndexOf("data/_defaults.erc") < cfgOrder.IndexOf("data/chara/_defaults.erc"));
        Assert.True(cfgOrder.IndexOf("data/chara/_defaults.erc") < cfgOrder.IndexOf("data/chara/aria.erc"));
        Assert.True(cfgOrder.IndexOf("data/chara/boss/_defaults.erc") < cfgOrder.IndexOf("data/chara/boss/queen.erc"));

        // 执行编译产物并验证运行期合并结果
        using var rt = new EraRuntime().UseCoreStd();
        foreach (var unit in build.Units.Where(u => u.FileKind == EraFileKind.Config))
        {
            await rt.State.DoStringAsync(unit.CompileResult.LuaCode, unit.VirtualPath);
        }

        var ariaData = rt.Configs.Find("chara", "aria")!.Data;
        Assert.Equal(1000, ariaData["stamina"].Read<double>()); // 来自 data/_defaults.erc (defaults("chara"))
        Assert.Equal(800, ariaData["energy"].Read<double>());   // 被 data/chara/_defaults.erc 覆盖
        var ariaTags = ariaData["tags"].Read<LuaTable>();
        Assert.Equal(3, ariaTags.ArrayLength);                  // global_chara -> chara_base -> barista，绝不重复
        Assert.Equal("global_chara", ariaTags[1].Read<string>());
        Assert.Equal("chara_base", ariaTags[2].Read<string>());
        Assert.Equal("barista", ariaTags[3].Read<string>());

        var potionData = rt.Configs.Find("item", "potion")!.Data;
        Assert.Equal(99, potionData["max_stack"].Read<double>());
        Assert.Equal(LuaValueType.Nil, potionData["stamina"].Type); // 未被 defaults("chara") 污染

        var gameData = rt.Configs.Find("game", "demo")!.Data;
        Assert.Equal(LuaValueType.Nil, gameData["stamina"].Type);   // 未被 defaults("chara") 污染
        Assert.Equal(LuaValueType.Nil, gameData["max_stack"].Type); // 未被 defaults("item") 污染

        var soloData = rt.Configs.Find("chara", "solo")!.Data;
        Assert.Equal(500, soloData["stamina"].Read<double>());
        Assert.Equal(LuaValueType.Nil, soloData["energy"].Type);    // no_auto_defaults() 阻断了祖先继承

        var queenData = rt.Configs.Find("chara", "queen")!.Data;
        Assert.Equal(9999, queenData["stamina"].Read<double>());
        Assert.Equal(LuaValueType.Nil, queenData["energy"].Type);   // boss/_defaults.erc 的 no_auto_defaults() 阻断了外层链
        var queenTags = queenData["tags"].Read<LuaTable>();
        Assert.Equal(1, queenTags.ArrayLength);
        Assert.Equal("boss", queenTags[1].Read<string>());

        // 同时验证关闭 AutoIncludeConfigDefaults = false 时不会自动继承
        var wsOff = EraWorkspace.Create("auto_defaults_off", new EraWorkspaceOptions
        {
            AutoIncludeConfigDefaults = false,
        });
        wsOff.AddBuildString("data/_defaults.erc", "set_stamina(1000)");
        wsOff.AddBuildString("data/aria.erc", "chara(\"aria\")\n    set_name(\"艾莉娅\")");
        var buildOff = await wsOff.BuildAsync();
        Assert.True(buildOff.Success, string.Join("\n", buildOff.Diagnostics));
        using var rtOff = new EraRuntime().UseCoreStd();
        foreach (var u in buildOff.Units) await rtOff.State.DoStringAsync(u.CompileResult.LuaCode, u.VirtualPath);
        Assert.Equal(LuaValueType.Nil, rtOff.Configs.Find("chara", "aria")!.Data["stamina"].Type);
    }
}
