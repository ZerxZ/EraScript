using EraScript.Ast;
using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Formatting;
using EraScript.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using EraScript.Visual;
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
                alice.surprised: 咦？[WAIT 0.25]你这么晚还在这里吗？
                rival.smirk：哼，[shake][se boom]别浪费时间了。
                .smile: 别在意他，我们一起行动吧！[PAUSE]

                @IF alice.talents.lover
                    .blush: 有你在身边，我一点都不怕，{player}！
                @ELSE
                    .smile: 我们一起加油吧！

                @CHOICE "solo" 独自迎战
                    alice.excited: 交给你了！
                    @DO world.dp += 100
                @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
                    alice.happy: 让我们并肩作战吧！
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

        // ParaTranz AST 提取（旁白、角色.表情、.表情省略角色、中文冒号、? 选项与 reason 全部精准入库！）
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
        Assert.Contains("ask_count:2", eventsLog);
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
                alice.smile: 这句没问题
                alice.smiel: 表情拼错了！
                @IF alice.talents.lovre
                    .happy: 素質拼错了！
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
                .excited: 欢迎回来，{player}！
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

    [Fact]
    public async Task EraKojoGenerator_CustomHook_ActionCommands_MetaKeys_Runtime_Visual_Formatter_And_Lsp()
    {
        var duelCtxType = new HostObjectType(
            "DuelTurnContext",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["lp"] = EraType.Int,
                ["turn"] = EraType.Int,
            });

        void SetupCatalog(HostTypeCatalog cat)
        {
            cat.RegisterType("DuelTurnContext", duelCtxType);
            EraCommonStageCommands.RegisterToCatalog(cat);
            DuelTurnTestHook.RegisterToCatalog(cat);
            DuelKojoTestCommands.RegisterToCatalog(cat);
        }

        const string erkSrc = """
            @DUEL_TURN("battle", PRIORITY: 350, CRITICAL: true)
            @KOJO ace_summon
                @BG "duel_arena"
                @BGM "ace_theme"
                @CUTIN "黑魔导女孩，登场！", "dmg_cutin"
                @特写 "魔术礼帽，发动！"
                @WAIT_BEAT 2
                .excited: 决斗进入白热化了，{player}！[dramatic]
                @CHOICE "attack" 发动黑魔导爆裂破 [COST: 50, WHEN: ctx.lp >= 1000]
                    @TOAST "给予直接伤害！"
                @CHOICE "defend" 覆盖守备卡片 [COST: 10]
                    @RETURN false
                @RETURN true

            @决斗回合("end", PRIORITY: 120)
            @KOJO turn_end_quote
                .smile: 回合结束啦。
            """;

        // 1. 解析 + 零反射 FromAttribute 反序列化
        var catalog = HostTypeCatalog.CreateDefault();
        SetupCatalog(catalog);

        var (ast, parseDiags) = ErkKojoParser.Parse(erkSrc, "kojo/dmg/duel.erk", catalog);
        Assert.Empty(parseDiags);
        Assert.NotNull(ast);

        var fns = ast!.Declarations.OfType<FunctionDecl>().ToArray();
        Assert.Equal(2, fns.Length);
        Assert.Equal("DuelTurn", fns[0].Attributes[0].Name);
        Assert.Equal("DuelTurn", fns[1].Attributes[0].Name);

        var hydratedHook = DuelTurnTestHook.FromAttribute(fns[0].Attributes[0]);
        Assert.Equal("battle", hydratedHook.Phase);
        Assert.Equal(350, hydratedHook.Priority);
        Assert.True(hydratedHook.Critical);

        var hydratedAliasHook = DuelTurnTestHook.FromAttribute(fns[1].Attributes[0]);
        Assert.Equal("end", hydratedAliasHook.Phase);
        Assert.Equal(120, hydratedAliasHook.Priority);
        Assert.False(hydratedAliasHook.Critical);

        // 2. EraRuntime (InstallToLua) 执行 + ParaTranz 本地化自动提取 @CUTIN / @特写 / @TOAST
        var stageCmds = new DuelKojoTestCommands();
        var lastChoiceMeta = new Dictionary<string, object?>();
        using (var rt = new EraRuntime().UseCoreStd())
        {
            SetupCatalog(rt.Compiler.Catalog);
            stageCmds.InstallToLua(rt.State);
            rt.SetCharacter("dmg", new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 100 });
            rt.RegisterFunction("bg", (_, _) => ValueTask.FromResult(0));
            rt.RegisterFunction("bgm", (_, _) => ValueTask.FromResult(0));
            rt.RegisterFunction("toast", (ctx, _) =>
            {
                stageCmds.Events.Add($"toast:{ctx.GetArgument<string>(0)}");
                return ValueTask.FromResult(0);
            });
            rt.RegisterFunction("ask", (ctx, _) =>
            {
                var arr = ctx.GetArgument<LuaTable>(0);
                var first = arr[1].Read<LuaTable>();
                lastChoiceMeta["cost"] = first["cost"].Read<double>();
                ctx.Return("attack");
                return ValueTask.FromResult(1);
            });

            var (compiled, _) = await rt.ExecuteAsync(erkSrc, "kojo/dmg/duel.erk");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

            // @CUTIN / @特写 / @TOAST 均因 Localized = true 被 ParaTranzExtractor 自动提取
            Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "黑魔导女孩，登场！");
            Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "魔术礼帽，发动！");
            Assert.Contains(compiled.ParaTranzEntries, e => e.Original == "给予直接伤害！");

            var duelCtx = new LuaTable { ["lp"] = 4000, ["turn"] = 3 };
            int fired = await rt.Hooks.InvokeAsync(rt.State, "DuelTurn", [duelCtx], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Equal(50.0, lastChoiceMeta["cost"]);
            Assert.Contains("cutin:黑魔导女孩，登场！@dmg_cutin", stageCmds.Events);
            Assert.Contains("cutin:魔术礼帽，发动！@default", stageCmds.Events);
            Assert.Contains("wait_beat:2", stageCmds.Events);
            Assert.Contains("toast:给予直接伤害！", stageCmds.Events);
        }

        // 3. EraEngine 跨后端 (InstallToBackend on NLua Lua 5.4) 执行验证
        var nluaCmds = new DuelKojoTestCommands();
        using (var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd())
        {
            SetupCatalog(engine.Compiler.Catalog);
            nluaCmds.InstallToBackend(engine.Backend);
            var selfTbl = engine.Backend.CreateTable();
            engine.Backend.SetTableField(selfTbl, "name", "黑魔导女孩");
            engine.SetCharacter("dmg", selfTbl);
            engine.Backend.RegisterFunction("bg", (_, _) => ValueTask.FromResult<object?>(null));
            engine.Backend.RegisterFunction("bgm", (_, _) => ValueTask.FromResult<object?>(null));
            engine.Backend.RegisterFunction("toast", (_, _) => ValueTask.FromResult<object?>(null));
            engine.Backend.RegisterFunction("ask", (_, _) => ValueTask.FromResult<object?>("attack"));

            var (compiled, _) = await engine.ExecuteAsync(erkSrc, "kojo/dmg/duel.erk");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

            var ctxTbl = engine.Backend.CreateTable();
            engine.Backend.SetTableField(ctxTbl, "lp", 4000);
            engine.Backend.SetTableField(ctxTbl, "turn", 3);
            int fired = await engine.InvokeHooksAsync("DuelTurn", [ctxTbl], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Contains("cutin:黑魔导女孩，登场！@dmg_cutin", nluaCmds.Events);
        }

        // 4. ErkVisualCodec + BuildStageSnapshot + EraFormatter 联动验证
        var visualDoc = ErkVisualCodec.FromSource(erkSrc, "kojo/dmg/duel.erk", catalog);
        Assert.Empty(visualDoc.Diagnostics);
        Assert.Equal(2, visualDoc.Sections.Count);
        var snap = ErkVisualCodec.BuildStageSnapshot(visualDoc, targetBlockId: null);
        Assert.Equal("duel_arena", snap.Background);
        Assert.Equal("ace_theme", snap.Bgm);

        string unformatted = "    @DUEL_TURN(\"battle\", PRIORITY: 350)\n  @KOJO ace_summon\n        @BGM \"ace_theme\"\n";
        string formatted = EraFormatter.Format(unformatted, EraFileKind.Kojo, 4, catalog);
        Assert.StartsWith("@DUEL_TURN(\"battle\", PRIORITY: 350)\n@KOJO ace_summon\n    @BGM \"ace_theme\"\n", formatted);

        // 5. EraLspFeatures 单源共享验证（@补全、钩子参数补全、CHOICE 元数据键补全、节奏标签补全、悬停、免括号签名提示）
        var lspWs = new EraLspWorkspace { ConfigureCatalog = SetupCatalog };
        var lsp = new EraLspFeatures(lspWs);
        string uri = EraLspWorkspace.FilePathToUri(Path.Combine(Path.GetTempPath(), "EraScript-" + Guid.NewGuid().ToString("N"), "duel_lsp.erk"));
        const string lspSrc = """
            @DUEL_TURN("battle", 
            @KOJO ace_summon
                @
                @CUTIN "王牌登场", 
                @CHOICE "atk" 攻击 [
                .smile: 决胜时刻 [
            """;
        lspWs.OpenDocument(uri, lspSrc);
        var doc = lspWs.AnalyzeDocument(uri)!;

        // 5a. @DUEL_TURN("battle", |) 补全自定义钩子参数 CRITICAL 与 PRIORITY
        var hookParamComp = lsp.GetCompletions(doc, new LspPosition(0, 21));
        Assert.Contains(hookParamComp.Items, i => i.Label == "CRITICAL");
        Assert.Contains(hookParamComp.Items, i => i.Label == "PRIORITY");

        // 5b. 行首 `@` 补全包含 @DUEL_TURN、@BGM、@CUTIN 等源生成指令
        var atComp = lsp.GetCompletions(doc, new LspPosition(2, 5));
        Assert.Contains(atComp.Items, i => i.Label == "@DUEL_TURN");
        Assert.Contains(atComp.Items, i => i.Label == "@CUTIN");
        Assert.Contains(atComp.Items, i => i.Label == "@BGM");

        // 5c. 免括号 `@CUTIN "王牌登场", |` 参数签名提示定位到第 2 个参数 portrait
        var sigHelp = lsp.GetSignatureHelp(doc, new LspPosition(3, 21));
        Assert.NotNull(sigHelp);
        Assert.Equal(1, sigHelp!.ActiveParameter);
        Assert.Contains("portrait?: string", sigHelp.Signatures[0].Label);

        // 5d. `@CUTIN` 悬停文档
        var hover = lsp.GetHover(doc, new LspPosition(3, 7));
        Assert.NotNull(hover);
        Assert.Contains("@CUTIN", hover!.Contents.Value);
        Assert.Contains("召唤特写横幅", hover.Contents.Value);

        // 5e. `@CHOICE ... [` 包含宿主自定义元数据键 COST
        var metaComp = lsp.GetCompletions(doc, new LspPosition(4, 22));
        Assert.Contains(metaComp.Items, i => i.Label == "COST");
        Assert.Contains(metaComp.Items, i => i.Label == "WHEN");

        // 5f. 台词行 `[` 包含宿主自定义节奏标签 [dramatic]
        var tagComp = lsp.GetCompletions(doc, new LspPosition(5, 18));
        Assert.Contains(tagComp.Items, i => i.Label == "[dramatic]");
        Assert.Contains(tagComp.Items, i => i.Label == "[-]" && i.Detail!.Contains("确认"));
        Assert.Contains(tagComp.Items, i => i.Label == "[>]" && i.Detail!.Contains("自动继续"));
    }

    [Fact]
    public void EraKojoGenerator_BuiltInHooks_Hydrate_FromAttribute_ZeroReflection()
    {
        const string erkSrc = """
            @TALK(PRIORITY: 260, ONCE: true)
            @KOJO chat_once
                .smile: 你好呀！

            @COMMAND("brew_coffee", PRIORITY: 180)
            @KOJO on_brew
                .happy: 马上冲泡！
            """;

        var (ast, diags) = ErkKojoParser.Parse(erkSrc, "kojo/aria/hooks.erk");
        Assert.Empty(diags);
        var fns = ast!.Declarations.OfType<FunctionDecl>().ToArray();

        var talk = EraTalkHook.FromAttribute(fns[0].Attributes[0]);
        Assert.Equal(260, talk.Priority);
        Assert.True(talk.Once);

        var cmd = EraCommandHook.FromAttribute(fns[1].Attributes[0]);
        Assert.Equal("brew_coffee", cmd.CommandId);
        Assert.Equal(180, cmd.Priority);
        Assert.False(cmd.Once);
    }
}

[EraKojoHook(
    "DUEL_TURN",
    CanonicalName = "DuelTurn",
    Aliases = ["决斗回合"],
    DefaultContextTypeName = "DuelTurnContext",
    Detail = "决斗回合口上钩子")]
public sealed partial class DuelTurnTestHook
{
    [EraKojoHookParam("PHASE", PositionalIndex = 0, Detail = "回合阶段标识")]
    public string Phase { get; set; } = "";

    [EraKojoHookParam("PRIORITY", Detail = "触发优先级")]
    public int Priority { get; set; }

    [EraKojoHookParam("CRITICAL", Detail = "是否仅在决胜危急局面触发")]
    public bool Critical { get; set; }
}

[EraKojoLibrary]
[EraKojoMetaKey(
    "COST",
    "cost",
    Targets = EraKojoMetaTarget.Choice,
    ValueIsExpression = true,
    IncludeInChoiceCompletions = true,
    Detail = "选项消耗的行动点数",
    Snippet = "COST: ${1:10}")]
[EraKojoPacingTag("[dramatic]", "dramatic", Detail = "戏剧高潮停顿演出标签")]
public sealed partial class DuelKojoTestCommands
{
    [EraIgnore]
    public List<string> Events { get; } = [];

    [EraKojoCommand(
        "CUTIN",
        Localized = true,
        Aliases = ["特写"],
        Detail = "召唤特写横幅")]
    public void Cutin(string bannerText, string portrait = "default")
    {
        Events.Add($"cutin:{bannerText}@{portrait}");
    }

    [EraKojoCommand(
        "WAIT_BEAT",
        Detail = "异步等待演出节拍")]
    public async ValueTask<int> WaitBeatAsync(int beats = 1, CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        Events.Add($"wait_beat:{beats}");
        return beats;
    }
}
