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
    public async Task Erc_DomainCjkKeywordsCompileToCanonicalEnglish_WhileProgrammingKeywordsRemainEnglishOnly()
    {
        // 1. 通用编程关键字统一使用英文（const / defaults / #assert / true / false / null），
        //    Era 领域配置块（角色 / 素質 / キャラ / 才能）与常见字段名支持中/日文并统一编译为英文规范键
        string zhConfig = """
            const MAX_FAVOR = 100
            #assert(MAX_FAVOR == 100, "const should be 100")

            defaults {
                稀有度: "R",
            }

            素質 元气 {
                名称: "元气满满",
                描述: "总是精力充沛",
            }

            标识 first_visit {
                名称: "初次造访",
            }

            角色 dmg {
                编号: 1001,
                名称: "黑魔导女孩",
                称呼: "女孩",
                简介: "活泼的魔法师弟子",
                表情: ["smile", "blush"],
                特质列表: ["元气"],
            }
            """;

        string jaConfig = """
            const MAX_FAVOR_JA = 100
            #assert(MAX_FAVOR_JA == 100, "const should be 100")

            defaults {
                レアリティ: "SR",
            }

            才能 魔法使い {
                名前: "魔法使い",
                説明: "魔力を扱う素質",
            }

            キャラ bmg {
                名前: "ブラック・マジシャン・ガール",
                呼び名: "ガール",
                説明: "元気な魔法使いの弟子",
                表情: ["smile", "blush"],
            }
            """;

        using var rt = new EraRuntime().UseCoreStd();
        var (zhCompiled, _) = await rt.LoadConfigAsync(zhConfig, "config/zh_chara.erc");
        Assert.True(zhCompiled.Success, string.Join("; ", zhCompiled.Diagnostics));

        var (jaCompiled, _) = await rt.LoadConfigAsync(jaConfig, "config/ja_chara.erc");
        Assert.True(jaCompiled.Success, string.Join("; ", jaCompiled.Diagnostics));

        // 编译产物全部归一化为英文主规范键
        Assert.Contains("__era_register_config(\"flag\", \"first_visit\"", zhCompiled.LuaCode);
        Assert.Contains("__era_register_config(\"chara\", \"dmg\"", zhCompiled.LuaCode);
        Assert.Contains("[\"name\"] = \"黑魔导女孩\"", zhCompiled.LuaCode);
        Assert.Contains("[\"call_name\"] = \"女孩\"", zhCompiled.LuaCode);
        Assert.Contains("[\"bio\"] = \"活泼的魔法师弟子\"", zhCompiled.LuaCode);
        Assert.Contains("[\"id\"] = 1001", zhCompiled.LuaCode);

        Assert.Contains("__era_register_config(\"chara\", \"bmg\"", jaCompiled.LuaCode);
        Assert.Contains("[\"name\"] = \"ブラック・マジシャン・ガール\"", jaCompiled.LuaCode);
        Assert.Contains("[\"call_name\"] = \"ガール\"", jaCompiled.LuaCode);
        Assert.Contains("[\"desc\"] = \"元気な魔法使いの弟子\"", jaCompiled.LuaCode);

        Assert.Equal("黑魔导女孩", rt.Configs.Find("chara", "dmg")!.Data["name"].Read<string>());
        Assert.Equal("R", rt.Configs.Find("chara", "dmg")!.Data["rarity"].Read<string>());
        Assert.Equal("SR", rt.Configs.Find("chara", "bmg")!.Data["rarity"].Read<string>());

        Assert.Contains(zhCompiled.ParaTranzEntries, e => e.Key == "chara.dmg.name" && e.Original == "黑魔导女孩");
        Assert.Contains(jaCompiled.ParaTranzEntries, e => e.Key == "chara.bmg.desc" && e.Original == "元気な魔法使いの弟子");

        // 2. 已删除的通用编程关键字中/日文别名（默认/缺省/包含/引入/导入/来自/枚举/常量/真/假/空 及对应日语）不再作为关键字生效
        var compiler = new EraCompiler();
        string[] removedCjkProgSnippets =
        [
            "标志 f1 { name: \"old\" }",
            "标记 f2 { name: \"old\" }",
            "旗标 f3 { name: \"old\" }",
            "默认 { rarity: \"R\" }",
            "缺省 { rarity: \"R\" }",
            "包含 \"base.erc\"",
            "引入 \"base.erc\"",
            "导入 { x } 来自 \"./a.ers\"",
            "枚举 Rank { A, B }",
            "常量 X = 1",
            "デフォルト { rarity: \"R\" }",
            "定数 X = 1",
            "列挙 Rank { A, B }",
        ];

        foreach (string snippet in removedCjkProgSnippets)
        {
            var res = compiler.Compile(snippet, "config/removed.erc");
            Assert.False(res.Success, $"预期不再支持中/日语编程关键字：{snippet}");
        }

        // 3. 词法层禁止全角语法标点（： / ，），直接报 ERA002 Error
        var fullwidthColon = compiler.Compile("角色 bad {\n    名称： \"测试\"\n}", "config/fullwidth_colon.erc");
        Assert.False(fullwidthColon.Success);
        Assert.Contains(fullwidthColon.Diagnostics, d => d.Code == "ERA002" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("':'"));

        var fullwidthComma = compiler.Compile("角色 bad {\n    名称: \"测试\"，\n}", "config/fullwidth_comma.erc");
        Assert.False(fullwidthComma.Success);
        Assert.Contains(fullwidthComma.Diagnostics, d => d.Code == "ERA002" && d.Severity == DiagnosticSeverity.Error && d.Message.Contains("','"));
    }

    [Fact]
    public async Task Erk_UppercaseKeywords_CompileToCanonicalHooks_And_DoNotCollideWithNarration()
    {
        string kojo = """
            [TALK(PRIORITY: 250, ONCE: true)]
            KOJO evening_chat
                夜风轻拂过街道。
                If you listen closely, the rain is stopping.
                alice(surprised)：咦？这么晚还没休息吗？
                (smile)：那我们一起聊聊吧！

                IF alice.favor >= 50
                    (blush)：其实一直很想见你。
                ELSEIF alice.favor >= 10
                    (happy)：今天也很开心。
                ELSE
                    (smile)：初次见面，请多指教。

                CHOICE "chat" 一起喝茶 [LOCK: alice.favor < 20, REASON: "需要好感 >= 20"]
                    alice(happy)：太好了！
                    DO alice.favor += 10
                ? "bye" 下次再见
                    (smile)：晚安！

                RETURN true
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

        // .erk 仍禁止中/日语静态配置块（ERA218）
        var zhBad = compiler.Compile("角色 alice {\n    名称: \"不应出现在口上里\"\n}", "kojo/alice/bad_zh.erk");
        Assert.False(zhBad.Success);
        Assert.Contains(zhBad.Diagnostics, d => d.Code == "ERA218");

        var jaBad = compiler.Compile("キャラ alice {\n    名前: \"口上には書けない\"\n}", "kojo/alice/bad_ja.erk");
        Assert.False(jaBad.Success);
        Assert.Contains(jaBad.Diagnostics, d => d.Code == "ERA218");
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
        Assert.False(defaultCompiler.Compile("card_pack \"starter\" { name: \"Starter\" }", "config/pack.erc").Success);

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

        // 外部注册的配置块与中/日文别名在 .erc 中统一编译为英文规范键（语法分隔符统一半角）
        string hostErc = """
            卡包 starter_pack {
                名称: "新手卡包",
                价格: 500
            }

            デュエルルール master_rule {
                名前: "マスター・ルール",
                starting_lp: 8000
            }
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
            rt.Compiler.Compile("卡包 bad_pack {\n    名称: \"非法\"\n}", "kojo/alice/bad.erk").Diagnostics,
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

        // 严格分文件 .ers 拦截外部注册的 [Duel] 钩子（ERA219）
        var badStrictErs = rt.Compiler.Compile("""
            [Duel("summon")]
            function on_summon(ctx) {
                duel_cutin("登场！")
            }
            """, "scripts/bad_hook.ers", strictFileSeparation: true);
        Assert.False(badStrictErs.Success);
        Assert.Contains(badStrictErs.Diagnostics, d => d.Code == "ERA219");

        // .erk 中可使用外部注册的特性（全大写 [DUEL("summon")] 自动归一化为 "Duel" 并自动注入 ctx: DuelEventContext）
        string duelErk = """
            [DUEL("summon")]
            KOJO ace_summon
                IF ctx.by_player && ctx.card_code == 38033121
                    DO duel_cutin("王牌降临！")
                    (excited)：就决定是你了！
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
}
