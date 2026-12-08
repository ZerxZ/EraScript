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

public sealed class LuaSupersetAndHostExtensibilityTests
{
    [Fact]
    public async Task Ers_ValidNativeLuaSyntax_CompilesWithInfoHintAndRunsAcrossAllThreeBackends()
    {
        string luaStyleScript = """
            -- 单行 Lua 注释
            --[[
                多行 Lua 注释
            ]]
            local base = 10
            local factor <const> = 2
            local maybe = nil
            local label = 'ok'

            local cfg = { prefix = 'Hi, ', ['sep'] = '!' }
            local nums = { 1, 2, 3, 4 }

            local function dbl(n)
                return n * factor
            end

            local M = { prefix = cfg.prefix }
            function M.add(a, b)
                return a + b
            end

            function M:greet(who)
                return self.prefix .. who .. cfg['sep']
            end

            local sum = 0
            for i = 1, #nums, 1 do
                sum = sum + nums[i - 1]
            end

            -- 自定义零内置库迭代器，验证 Lua 风格 for ... in ... do ... end
            local function count_iter(limit)
                local cur = 0
                return function()
                    cur = cur + 1
                    if cur <= limit then
                        return cur
                    end
                    return nil
                end
            end

            local iterSum = 0
            for v in count_iter(3) do
                iterSum = iterSum + v
            end

            local rep = 0
            repeat
                rep = rep + 1
            until rep >= 3

            local w = 0
            while w < 2 do
                w = w + 1
            end

            do
                local tmp = 5
                sum = sum + tmp
            end

            local status = ''
            if maybe == nil and label ~= 'bad' and not false then
                status = M:greet('Era')
            elseif false or true then
                status = 'fallback'
            else
                status = 'never'
            end

            local inc = function(x) return x + 1 end
            local total = M.add(dbl(base), sum) + iterSum + rep + w + inc(0)
            return status .. ':' .. total
            """;

        // 1. 合法（Success == true，0 Error，0 Warning），但产出 ERA401 (Info) 提示“合法但不推荐”
        var compiler = new EraCompiler();
        var checkRes = compiler.Compile(luaStyleScript, "legacy_lua.ers");
        Assert.True(checkRes.Success, string.Join("; ", checkRes.Diagnostics));
        Assert.DoesNotContain(checkRes.Diagnostics, d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning);
        Assert.Contains(checkRes.Diagnostics, d => d.Code == "ERA401" && d.Severity == DiagnosticSeverity.Info);

        // 2. 跨 LuaCSharp (5.2) / NLua (5.4) / MoonSharp (5.1) 三后端真实执行一致
        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var (compiled, results) = await engine.ExecuteAsync(luaStyleScript, "legacy_lua.ers");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
            Assert.Equal("Hi, Era!:47", results[0]?.ToString());
        }
    }

    [Fact]
    public async Task Ers_MixedTypedEraScriptAndLuaSyntax_WorkTogether()
    {
        string mixed = """
            record Bonus(rate: int)

            function compute(b: Bonus, xs: int[]): int {
                local acc = 0
                for i = 1, #xs do
                    acc = acc + xs[i - 1] * b.rate
                end
                return acc
            }

            const b = Bonus(3)
            return compute(b, [2, 4, 6])
            """;

        using var rt = EraRuntime.CreateStandalone(useCoreStd: true);
        var (compiled, results) = await rt.ExecuteAsync(mixed, "mixed.ers");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        Assert.Contains(compiled.Diagnostics, d => d.Code == "ERA401" && d.Severity == DiagnosticSeverity.Info);
        Assert.Equal(36, results[0].Read<double>());
    }

    [Fact]
    public async Task Erc_EnglishOnlyLeanObjectFirstBlocks_And_TypedThreeModeTalents()
    {
        // 1. .erc 内置 6 种精简对象优先英文块（game / chara / talent / item / location / flag），统一为纯 Xmake 风格 DSL，
        //    彻底去除旧花括号配置块、中/日文关键字与照搬 Emuera 多维数组 CSV 的碎片块；talent 替代 trait 避免与编程 trait 概念冲突
        string config = """
            const MAX_FAVOR = 100
            #assert(MAX_FAVOR == 100, "const should be 100")

            defaults()
                set_rarity("R")
                set_talents("cheerful")

            game("demo_world")
                set_name("演示世界")
                set_version("0.2.0")
                set_min_save_version("0.1.0")

            talent("energetic_star")
                set_name("元气满满")
                set_category(personality)
                set_desc("总是精力充沛")

            talent("bravery")
                set_name("胆量")
                set_kind(graded)
                set_range(-1, 1)
                set_default(0)
                set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

            talent("element")
                set_name("属性")
                set_kind(enum)
                set_values(light, dark, earth, water, fire, wind)
                set_labels({ light: "光", dark: "暗" })

            flag("first_visit")
                set_name("初次造访")
                set_scope(global)
                set_type(bool)
                set_default(false)

            item("star_tea")
                set_name("星光茶")
                set_price(120)

            location("plaza")
                set_name("中央广场")

            chara("dmg")
                set_id(1001)
                set_name("黑魔导女孩")
                set_call_name("女孩")
                set_color("#60a5fa")
                set_kojo_style(cheerful)
                set_bio("活泼的魔法师弟子")
                set_expressions(smile, blush)
                set_skills({ magic: 5, speech: 3 })
                set_talent(energetic_star, true)
                set_talent(bravery, 1)
                set_talent(element, dark)
                remove_talents(cheerful)
                set_relations({ leo: 130 })
            """;

        using var rt = new EraRuntime().UseCoreStd();
        var (compiled, _) = await rt.LoadConfigAsync(config, "data/chara/dmg.erc");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

        Assert.Contains("__era_register_config(\"game\", \"demo_world\"", compiled.LuaCode);
        Assert.Contains("__era_register_config(\"talent\", \"bravery\"", compiled.LuaCode);
        Assert.Contains("__era_register_config(\"flag\", \"first_visit\"", compiled.LuaCode);
        Assert.Contains("__era_register_config(\"item\", \"star_tea\"", compiled.LuaCode);
        Assert.Contains("__era_register_config(\"location\", \"plaza\"", compiled.LuaCode);
        Assert.Contains("__era_register_config(\"chara\", \"dmg\"", compiled.LuaCode);

        var dmgData = rt.Configs.Find("chara", "dmg")!.Data;
        Assert.Equal("黑魔导女孩", dmgData["name"].Read<string>());
        Assert.Equal("R", dmgData["rarity"].Read<string>());
        var dmgTalents = dmgData["talents"].Read<Lua.LuaTable>();
        Assert.True(dmgTalents["energetic_star"].Read<bool>());
        Assert.Equal(1, dmgTalents["bravery"].Read<double>());
        Assert.Equal("dark", dmgTalents["element"].Read<string>());
        Assert.Equal(Lua.LuaValueType.Nil, dmgTalents["cheerful"].Type);

        Assert.Contains(compiled.ParaTranzEntries, e => e.Key == "chara.dmg.name" && e.Original == "黑魔导女孩");

        // 2. 在 .ers 中访问三形态 talent：自动推导为 bool / int / string
        var catalog = HostTypeCatalog.CreateDefault();
        catalog.RegisterTalent(new EraTalentDefinition("energetic_star", EraTalentKind.Bool));
        catalog.RegisterTalent(new EraTalentDefinition("bravery", EraTalentKind.Graded, Min: -1, Max: 1));
        catalog.RegisterTalent(new EraTalentDefinition("element", EraTalentKind.Enum, AllowedValues: ["light", "dark"]));
        catalog.RegisterGlobal("dmg", catalog.NamedTypes["Chara"]);

        var typedCompiler = new EraCompiler(catalog);
        var typedOk = typedCompiler.Compile("""
            function check_talents(): int {
                let score: int = 0
                if (dmg.talents.energetic_star) { score += 10 }
                let b: int = dmg.talents.bravery
                let el: string = dmg.talents.element
                if (el == "dark") { score += b * 5 }
                return score
            }
            """, "scripts/talent_check.ers");
        Assert.True(typedOk.Success, string.Join("; ", typedOk.Diagnostics));

        // 3. 三形态 talent 静态校验（ERA222：graded 超界 / enum 非法值 / graded 误写入无值布尔列表）
        var badGraded = typedCompiler.Compile("chara(\"bad1\")\n    set_talent(bravery, 5)", "data/bad_graded.erc");
        Assert.False(badGraded.Success);
        Assert.Contains(badGraded.Diagnostics, d => d.Code == "ERA222" && d.Message.Contains("bravery"));

        var badEnum = typedCompiler.Compile("chara(\"bad2\")\n    set_talent(element, \"void\")", "data/bad_enum.erc");
        Assert.False(badEnum.Success);
        Assert.Contains(badEnum.Diagnostics, d => d.Code == "ERA222" && d.Message.Contains("void"));

        var badArrayKind = typedCompiler.Compile("chara(\"bad3\")\n    add_talents(bravery)", "data/bad_arr.erc");
        Assert.False(badArrayKind.Success);
        Assert.Contains(badArrayKind.Diagnostics, d => d.Code == "ERA222" && d.Message.Contains("set_talent"));

        // 4. 所有旧式花括号配置块、中/日文配置块关键字及已精简的旧块名均被拒绝
        var compiler = new EraCompiler();
        string[] removedSnippets =
        [
            "chara dmg { name: \"old_brace\" }",
            "defaults { rarity: \"R\" }",
            "include \"base.erc\"",
            "trait(\"old_t\")\n    set_name(\"old\")",
            "base_stat(\"hp\")\n    set_max(100)",
            "ability(\"speech\")\n    set_max_level(5)",
            "角色(\"dmg\")\n    set_name(\"old\")",
            "素質(\"元气\")\n    set_name(\"old\")",
            "标识(\"f1\")\n    set_name(\"old\")",
            "道具(\"i1\")\n    set_name(\"old\")",
            "地点(\"l1\")\n    set_name(\"old\")",
            "キャラ(\"bmg\")\n    set_name(\"old\")",
            "才能(\"magic\")\n    set_name(\"old\")",
            "枚举 Rank { A, B }",
            "常量 X = 1",
        ];

        foreach (string snippet in removedSnippets)
        {
            var res = compiler.Compile(snippet, "config/removed.erc");
            Assert.False(res.Success, $"预期不再支持旧花括号或旧/中/日文关键字：{snippet}");
        }

        // 5. 词法层禁止全角语法标点（： / ，），直接报 ERA002 Error
        var fullwidthColon = compiler.Compile("chara(\"bad\")\n    set_labels({ a： \"测试\" })", "config/fullwidth_colon.erc");
        Assert.False(fullwidthColon.Success);
        Assert.Contains(fullwidthColon.Diagnostics, d => d.Code == "ERA002" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("':'"));

        var fullwidthComma = compiler.Compile("chara(\"bad\")\n    add_talents(\"a\"， \"b\")", "config/fullwidth_comma.erc");
        Assert.False(fullwidthComma.Success);
        Assert.Contains(fullwidthComma.Diagnostics, d => d.Code == "ERA002" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("','"));
    }

    [Fact]
    public async Task Erk_UppercaseKeywords_CompileToCanonicalHooks_And_DoNotCollideWithNarration()
    {
        string kojo = """
            @TALK(PRIORITY: 250, ONCE: true)
            @KOJO evening_chat
                夜风轻拂过街道。
                If you listen closely, the rain is stopping.
                DO NOT DISTURB signs hang on the door.
                alice.surprised：咦？这么晚还没休息吗？
                .smile：那我们一起聊聊吧！

                @IF alice.favor >= 50
                    .blush：其实一直很想见你。
                @ELSEIF alice.favor >= 10
                    .happy：今天也很开心。
                @ELSE
                    .smile：初次见面，请多指教。

                @CHOICE "chat" 一起喝茶 [LOCK: alice.favor < 20, REASON: "需要好感 >= 20"]
                    alice.happy：太好了！
                    @DO alice.favor += 10
                @CHOICE "bye" 下次再见
                    .smile：晚安！

                @RETURN true
            """;

        var compiler = new EraCompiler();
        var compiled = compiler.Compile(kojo, "kojo/alice/evening.erk");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        Assert.Contains("__era_register_hook(\"Talk\"", compiled.LuaCode);
        Assert.Contains("priority = 250", compiled.LuaCode);
        Assert.Contains("once = true", compiled.LuaCode);

        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var alice = engine.Backend.CreateTable();
            engine.Backend.SetTableField(alice, "favor", 60.0);
            engine.SetCharacter("alice", alice);

            var narrations = new List<string>();
            engine.RegisterFunction("nar", (args, _) =>
            {
                narrations.Add(args[0]?.ToString() ?? "");
                return ValueTask.FromResult<object?>(null);
            });
            engine.RegisterFunction("ask", (_, _) => ValueTask.FromResult<object?>("chat"));

            var (loaded, _) = await engine.LoadKojoAsync(kojo, "kojo/alice/evening.erk");
            Assert.True(loaded.Success, string.Join("; ", loaded.Diagnostics));

            int fired = await engine.InvokeHooksAsync("Talk", [], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Equal(70.0, Convert.ToDouble(engine.Backend.ReadDictionary(alice)["favor"]));
            Assert.Contains("夜风轻拂过街道。", narrations);
            Assert.Contains("If you listen closely, the rain is stopping.", narrations);
        }

        // .erk 禁止所有内置静态配置作用域（Xmake 风格与旧花括号均报 ERA218）
        foreach (string forbidden in new[]
        {
            "chara(\"alice\")\n    set_name(\"x\")",
            "talent(\"lucky\")\n    set_name(\"x\")",
            "includes(\"./common.erc\")",
            "no_auto_defaults()",
            "item potion { price: 50 }",
        })
        {
            var bad = compiler.Compile(forbidden, "kojo/alice/bad_cfg.erk");
            Assert.False(bad.Success);
            Assert.Contains(bad.Diagnostics, d => d.Code == "ERA218");
        }
    }

    [Fact]
    public async Task HostCatalog_HasNoEgoProDuelBuiltins_And_SupportsExternalRegistrationWithAliases()
    {
        var defaultCatalog = HostTypeCatalog.CreateDefault();

        // 1. 默认目录零 EgoPro/决斗业务耦合
        Assert.False(defaultCatalog.NamedTypes.ContainsKey("DuelResult"));
        Assert.False(defaultCatalog.NamedTypes.ContainsKey("DuelEventContext"));
        Assert.False(defaultCatalog.Globals.ContainsKey("start_duel"));
        Assert.False(defaultCatalog.Globals.ContainsKey("duel_cutin"));
        Assert.False(defaultCatalog.CustomConfigKinds.Contains("card_pack"));
        Assert.False(defaultCatalog.CustomConfigKinds.Contains("duel_ruleset"));
        Assert.False(defaultCatalog.IsKojoHookAttribute("Duel"));
        Assert.False(defaultCatalog.IsKojoHookAttribute("BeforeDuel"));
        Assert.False(defaultCatalog.IsKojoHookAttribute("AfterDuel"));

        var defaultCompiler = new EraCompiler(defaultCatalog);
        Assert.False(defaultCompiler.Compile("card_pack(\"starter\")\n    set_name(\"Starter\")", "config/pack.erc").Success);

        // 2. 下游宿主通过公开扩展 API 外部按需注册业务配置块（含中/日文别名）、钩子特性与本地化函数
        var catalog = HostTypeCatalog.CreateDefault();
        var charaType = catalog.NamedTypes["Chara"];
        var duelCtxType = new HostObjectType(
            "DuelEventContext",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["by_player"] = EraType.Bool,
                ["card_code"] = EraType.Int,
                ["card_chara"] = charaType.MakeNullable(),
            });

        catalog
            .RegisterConfigKindAliases("card_pack", "卡包", "カードパック")
            .RegisterConfigKindAliases("duel_ruleset", "决斗规则", "デュエルルール")
            .RegisterType("DuelEventContext", duelCtxType)
            .RegisterGlobal("duel_cutin", new FunctionType([("text", EraType.String, false)], EraType.Void))
            .RegisterHookAttribute("Duel", defaultContextTypeName: "DuelEventContext", isKojoHook: true, aliases: ["决斗", "デュエル"])
            .RegisterLocalizationFunction("duel_cutin");

        using var rt = new EraRuntime(catalog).UseCoreStd();
        var alice = new LuaTable { ["name"] = "爱丽丝", ["favor"] = 50 };
        rt.SetCharacter("alice", alice);

        var cutins = new List<string>();
        rt.RegisterFunction("duel_cutin", (ctx, _) =>
        {
            cutins.Add(ctx.GetArgument<string>(0));
            return ValueTask.FromResult(0);
        });

        // 外部注册的配置块与中/日文别名在 Xmake 风格 .erc 中统一编译为英文规范键
        string hostErc = """
            卡包("starter_pack")
                set_name("新手卡包")
                set_price(500)

            デュエルルール("master_rule")
                set_name("マスター・ルール")
                set_starting_lp(8000)
            """;
        var (ercCompiled, _) = await rt.LoadConfigAsync(hostErc, "config/packs.erc");
        Assert.True(ercCompiled.Success, string.Join("; ", ercCompiled.Diagnostics));
        Assert.Contains("__era_register_config(\"card_pack\", \"starter_pack\"", ercCompiled.LuaCode);
        Assert.Contains("__era_register_config(\"duel_ruleset\", \"master_rule\"", ercCompiled.LuaCode);
        Assert.Equal("新手卡包", rt.Configs.Find("card_pack", "starter_pack")!.Data["name"].Read<string>());
        Assert.Equal(8000, rt.Configs.Find("duel_ruleset", "master_rule")!.Data["starting_lp"].Read<double>());
        Assert.Contains(ercCompiled.ParaTranzEntries, e => e.Key == "card_pack.starter_pack.name" && e.Original == "新手卡包");

        // 外部注册的配置块（含别名）在 .erk 中受 ERA218 隔离保护
        Assert.Contains(
            rt.Compiler.Compile("卡包(\"bad_pack\")\n    set_name(\"非法\")", "kojo/alice/bad.erk").Diagnostics,
            d => d.Code == "ERA218");

        // 在 .ers 中，外部注册的配置关键字仍可作为普通变量/参数名使用
        var (ersCompiled, ersResults) = await rt.ExecuteAsync("""
            function calc(card_pack: int, duel_ruleset: int): int {
                return card_pack + duel_ruleset
            }
            return calc(10, 25)
            """, "scripts/calc.ers", strictFileSeparation: true);
        Assert.True(ersCompiled.Success, string.Join("; ", ersCompiled.Diagnostics));
        Assert.Equal(35, ersResults[0].Read<double>());

        // 严格分文件 .ers 拦截外部注册的 @Duel 钩子（ERA219）
        var badStrictErs = rt.Compiler.Compile("""
            @Duel("summon")
            function on_summon(ctx) {
                duel_cutin("登场！")
            }
            """, "scripts/bad_hook.ers", strictFileSeparation: true);
        Assert.False(badStrictErs.Success);
        Assert.Contains(badStrictErs.Diagnostics, d => d.Code == "ERA219");

        // .erk 中可使用外部注册的特性（全大写 @DUEL("summon") 自动归一化为 "Duel" 并自动注入 ctx: DuelEventContext）
        string duelErk = """
            @DUEL("summon")
            @KOJO ace_summon
                @IF ctx.by_player && ctx.card_code == 38033121
                    @DO duel_cutin("王牌降临！")
                    .excited：就决定是你了！
            """;
        var (erkCompiled, _) = await rt.LoadKojoAsync(duelErk, "kojo/alice/duel.erk");
        Assert.True(erkCompiled.Success, string.Join("; ", erkCompiled.Diagnostics));
        Assert.Contains("__era_register_hook(\"Duel\"", erkCompiled.LuaCode);
        Assert.Contains(erkCompiled.ParaTranzEntries, e => e.Original == "王牌降临！" && e.Context.Contains("speaker: duel_cutin"));

        var eventCtx = new LuaTable { ["by_player"] = true, ["card_code"] = 38033121 };
        int fired = await rt.Hooks.InvokeAsync(rt.State, "Duel", [eventCtx]);
        Assert.Equal(1, fired);
        Assert.Single(cutins);
        Assert.Equal("王牌降临！", cutins[0]);
        Assert.Single(rt.SayHistory);
        Assert.Equal("就决定是你了！", rt.SayHistory[0].Text);
    }

    [Fact]
    public async Task DiagnosticOptions_AllowsDisablingHints_ViaCompilerRuntimeWorkspaceLuaRcAndBuildErs()
    {
        const string noisyScript = """
            local x = 10
            const bag = { hp: 100 }
            const typo = bag.hpp
            return x + (typo ?? 0)
            """;

        // 1. 默认开启提示：同时产出 ERA401 (Info) 与 ERA214 (Warning)
        var compiler = new EraCompiler();
        var withHints = compiler.Compile(noisyScript, "noisy.ers");
        Assert.True(withHints.Success);
        Assert.Contains(withHints.Diagnostics, d => d.Code == "ERA401");
        Assert.Contains(withHints.Diagnostics, d => d.Code == "ERA214");

        // 2. 仅关闭 Lua 兼容提示（WithoutLuaCompatHints）：ERA401 消失，ERA214 保留（且缓存互不污染！）
        var noLuaHint = compiler.Compile(noisyScript, "noisy.ers", diagnosticOptions: EraDiagnosticOptions.WithoutLuaCompatHints());
        Assert.True(noLuaHint.Success);
        Assert.DoesNotContain(noLuaHint.Diagnostics, d => d.Code == "ERA401");
        Assert.Contains(noLuaHint.Diagnostics, d => d.Code == "ERA214");

        // 3. Quiet() 关闭全部非阻塞提示：Diagnostics 为空，但真实 Error（如 ERA223）绝对不可被屏蔽！
        var quiet = compiler.Compile(noisyScript, "noisy.ers", diagnosticOptions: EraDiagnosticOptions.Quiet());
        Assert.True(quiet.Success);
        Assert.Empty(quiet.Diagnostics);

        var errorStillReported = compiler.Compile(
            "function bad<T>(x: T): T { return x }",
            "still_err.ers",
            diagnosticOptions: EraDiagnosticOptions.Quiet());
        Assert.False(errorStillReported.Success);
        Assert.Contains(errorStillReported.Diagnostics, d => d.Code == "ERA223" && d.Severity == DiagnosticSeverity.Error);

        // 4. EraRuntime.SuppressHints() 与 .luarc.json diagnostics.disable + build.ers Workspace.set_hints
        using (var rt = EraRuntime.CreateStandalone(useCoreStd: true).SuppressHints())
        {
            var (res, vals) = await rt.ExecuteAsync(noisyScript, "quiet_rt.ers");
            Assert.True(res.Success);
            Assert.Empty(res.Diagnostics);
            Assert.Equal(10, vals[0].Read<double>());
        }

        // .luarc.json diagnostics.disable 支持按码屏蔽
        var rc = LuaInterop.LuaRcConfig.Parse("""
            {
                "diagnostics.disable": ["ERA401", "ERA214"]
            }
            """);
        var rcOpts = new EraDiagnosticOptions();
        rc.ApplyDiagnosticsTo(rcOpts);
        var viaRc = compiler.Compile(noisyScript, "via_rc.ers", diagnosticOptions: rcOpts);
        Assert.True(viaRc.Success);
        Assert.Empty(viaRc.Diagnostics);

        // build.ers 中可通过 Workspace.set_hints(ws, false) 关闭工作台全部非阻塞提示
        using (var buildRt = new EraRuntime().UseCoreStd().UseWorkspace())
        {
            var (_, buildVals) = await buildRt.ExecuteAsync("""
                const ws = Workspace.create("quiet_ws")
                Workspace.set_hints(ws, false)
                Workspace.add_build_string(ws, "legacy.ers", "local a = 1\nconst bag = { hp: 10 }\nconst b = bag.hpp\nreturn a")
                const report = Workspace.build(ws)
                return { success: report.success, diag_count: report.diagnostics.length }
                """, "build.ers");
            var tbl = buildVals[0].Read<LuaTable>();
            Assert.True(tbl["success"].Read<bool>());
            Assert.Equal(0, tbl["diag_count"].Read<double>());
        }
    }
}
