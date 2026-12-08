using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class FileSeparationTests
{
    [Fact]
    public void Erc_ConfigFile_AllowsStaticDeclarations_And_RejectsRuntimeLogicWithERA217()
    {
        var compiler = new EraCompiler();

        string validErc = """
            #assert(1 + 1 == 2, "ok")
            enum Rarity { R, SR, UR }
            const BASE_HP = 1200

            defaults()
                set_talents("female", "maid")

            talent("starlight_bond")
                set_name("星光羁绊")

            chara("dmg")
                set_id(2001)
                set_name("黑魔导女孩")
                set_base_hp(BASE_HP)
            """;

        var ok = compiler.Compile(validErc, "characters/dmg.erc");
        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));
        Assert.Equal(EraFileKind.Config, ok.FileKind);
        Assert.Contains(ok.ParaTranzEntries, e => e.Key == "chara.dmg.name" && e.Original == "黑魔导女孩");

        string invalidErc = """
            chara("dmg")
                set_name("黑魔导女孩")

            @Talk(priority: 100)
            function bad_kojo_in_erc(dmg: Chara) {
                dmg.smile("不应该写在 .erc 里")
            }
            """;

        var failed = compiler.Compile(invalidErc, "characters/dmg_bad.erc");
        Assert.False(failed.Success);
        Assert.Equal(EraFileKind.Config, failed.FileKind);
        Assert.Contains(failed.Diagnostics, d => d.Code == "ERA217" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Erk_KojoFile_BindsCharacterContext_ExtractsKojoParaTranz_And_RejectsConfigWithERA218()
    {
        var compiler = new EraCompiler();

        string validErk = """
            @Talk(priority: 250, once: true)
            function first_meet() {
                self.smile("早安，{player}！")
                dark_magician_girl.excited("一起决斗吧！")
            }
            """;

        var ok = compiler.Compile(validErk, "kojo/dark_magician_girl/daily_talk.erk");
        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));
        Assert.Equal(EraFileKind.Kojo, ok.FileKind);
        Assert.Equal(2, ok.ParaTranzEntries.Count);
        Assert.All(ok.ParaTranzEntries, e =>
        {
            Assert.StartsWith("kojo.dark_magician_girl.daily_talk.first_meet.", e.Key);
            Assert.Contains("kojo: dark_magician_girl", e.Context);
            Assert.Contains("speaker: dark_magician_girl", e.Context);
        });

        string invalidErk = """
            chara("dmg")
                set_name("不应该在 .erk 里声明角色")

            @Talk(priority: 100)
            function greet(dmg: Chara) {
                dmg.smile("Hi")
            }
            """;

        var failed = compiler.Compile(invalidErk, "kojo/dmg/bad.erk");
        Assert.False(failed.Success);
        Assert.Equal(EraFileKind.Kojo, failed.FileKind);
        Assert.Contains(failed.Diagnostics, d => d.Code == "ERA218" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Ers_StrictFileSeparation_RejectsConfigAndKojoHooksWithERA219()
    {
        var compiler = new EraCompiler();

        string legacyHookInErs = """
            @Talk(priority: 100)
            function talk_hook(dmg: Chara) {
                dmg.smile("你好")
            }
            """;

        // 非严格分层模式下允许在 .ers 中挂口上钩子
        var defaultOk = compiler.Compile(legacyHookInErs, "legacy_all_in_one.ers", strictFileSeparation: false);
        Assert.True(defaultOk.Success, string.Join("; ", defaultOk.Diagnostics));

        // 严格分层模式禁止在 .ers 中混写 Xmake 配置作用域与口上钩子
        string mixedScript = """
            chara("dmg")
                set_name("黑魔导女孩")

            @Talk(priority: 100)
            function talk_hook(dmg: Chara) {
                dmg.smile("你好")
            }
            """;
        var strictFailed = compiler.Compile(mixedScript, "strict_logic.ers", strictFileSeparation: true);
        Assert.False(strictFailed.Success);
        Assert.Equal(2, strictFailed.Diagnostics.Count(d => d.Code == "ERA219"));
    }

    [Fact]
    public async Task EraWorkspace_CompilesLayeredErcThenErsThenErk_And_AutoRegistersTraitsAndCharas()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_layers_{Guid.NewGuid():N}");
        string cfgDir = Path.Combine(tempRoot, "characters");
        string scriptDir = Path.Combine(tempRoot, "scripts");
        string kojoDir = Path.Combine(tempRoot, "kojo", "dmg");
        string outDir = Path.Combine(tempRoot, "dist");
        Directory.CreateDirectory(cfgDir);
        Directory.CreateDirectory(scriptDir);
        Directory.CreateDirectory(kojoDir);

        try
        {
            // .erc 声明自定义 talent 与 chara（注意：故意先加 kojo 再加 config，验证工作台自动排序！）
            await File.WriteAllTextAsync(Path.Combine(cfgDir, "dmg.erc"), """
                talent("starlight_bond")
                    set_name("星光羁绊")

                chara("dmg")
                    set_id(2001)
                    set_name("黑魔导女孩")
                    set_call_name("魔导女孩")
                """);

            await File.WriteAllTextAsync(Path.Combine(scriptDir, "bonus.ers"), """
                export function calc_bonus(base_val: int): int {
                    return base_val + 50
                }
                """);

            // .erk 直接使用 .erc 中声明的新素質 starlight_bond 与角色 dmg！
            await File.WriteAllTextAsync(Path.Combine(kojoDir, "daily.erk"), """
                @Talk(priority: 200)
                function morning() {
                    if (dmg.talents.starlight_bond) {
                        self.smile("星光羁绊发动啦，{player}！")
                    }
                }
                """);

            var ws = EraWorkspace.Create("layered_mod", new EraWorkspaceOptions
            {
                BaseDirectory = tempRoot,
                OutputDirectory = outDir,
                EmitLuaFiles = true,
                StrictFileSeparation = true,
            });
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.ParaTranzJson);

            // 故意乱序添加：先 kojo -> 再 script -> 最后 config
            ws.AddKojoDirectory("kojo");
            ws.AddScriptDirectory("scripts");
            ws.AddConfigDirectory("characters");

            var compiledOrder = new List<EraFileKind>();
            ws.OnMessage(msg =>
            {
                if (msg.Kind == EraWorkspaceMessageKind.FileParsed && msg.FileKind is { } fk)
                {
                    compiledOrder.Add(fk);
                }
            });

            var report = await ws.BuildAsync();

            Assert.True(report.Success, string.Join("; ", report.Diagnostics));
            Assert.Equal([EraFileKind.Config, EraFileKind.Script, EraFileKind.Kojo], compiledOrder);
            Assert.Contains(report.Units, u => u.FileKind == EraFileKind.Config && u.EmittedLuaPath!.EndsWith(".erc.lua"));
            Assert.Contains(report.Units, u => u.FileKind == EraFileKind.Script && u.EmittedLuaPath!.EndsWith(".lua") && !u.EmittedLuaPath.EndsWith(".erc.lua"));
            Assert.Contains(report.Units, u => u.FileKind == EraFileKind.Kojo && u.EmittedLuaPath!.EndsWith(".erk.lua"));
            Assert.Contains(report.ParaTranzEntries, e => e.Key == "chara.dmg.call_name");
            Assert.Contains(report.ParaTranzEntries, e => e.Key.StartsWith("kojo.dmg.daily.morning.") && e.Context.Contains("kojo: dmg"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BuildErs_WorkspaceModule_SupportsSeparateErcErsErkCountsAndStrictRoles()
    {
        using var rt = new EraRuntime().UseCoreStd().UseWorkspace();

        string buildScript = """
            const ws = Workspace.create("three_layer")
            Workspace.set_strict_roles(ws, true)
            Workspace.add_build_string(ws, "kojo/dmg/talk.erk", "@Talk(priority: 100) function hi() { self.smile(\"早安！\") }")
            Workspace.add_build_string(ws, "lib/math_util.ers", "export function dbl(x: int): int { return x * 2 }")
            Workspace.add_build_string(ws, "characters/dmg.erc", "chara(\"dmg\")\n    set_name(\"黑魔导女孩\")")

            let kinds = []
            Workspace.on_message(ws, msg => {
                if (msg.kind == "FileParsed") {
                    kinds.push(msg.file_kind)
                }
            })

            const report = Workspace.build(ws)
            return {
                success: report.success,
                config_count: report.config_count,
                script_count: report.script_count,
                kojo_count: report.kojo_count,
                first_kind: kinds[0],
                second_kind: kinds[1],
                third_kind: kinds[2]
            }
            """;

        var (_, res) = await rt.ExecuteAsync(buildScript, "build.ers");
        var tbl = res[0].Read<LuaTable>();

        Assert.True(tbl["success"].Read<bool>());
        Assert.Equal(1, tbl["config_count"].Read<double>());
        Assert.Equal(1, tbl["script_count"].Read<double>());
        Assert.Equal(1, tbl["kojo_count"].Read<double>());
        Assert.Equal("Config", tbl["first_kind"].Read<string>());
        Assert.Equal("Script", tbl["second_kind"].Read<string>());
        Assert.Equal("Kojo", tbl["third_kind"].Read<string>());
    }

    [Fact]
    public async Task RuntimeAndAllThreeBackends_LoadSeparateErcErkErs_Consistently()
    {
        const string erc = """
            chara("dmg")
                set_id(2001)
                set_name("黑魔导女孩")
            """;

        const string ers = """
            export function calc_favor_gain(base_val: int): int {
                return base_val + 15
            }
            """;

        const string erk = """
            @Talk(priority: 250)
            function greet(dmg: Chara): bool {
                dmg.smile("欢迎回来！")
                return true
            }
            """;

        // 1) EraRuntime (LuaCSharp)
        using (var rt = new EraRuntime().UseCoreStd())
        {
            var dmg = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 100 };
            rt.SetCharacter("dmg", dmg);

            await rt.LoadConfigAsync(erc, "characters/dmg.erc");
            var (_, modRet) = await rt.ExecuteAsync(ers, "scripts/calc.ers", strictFileSeparation: true);
            await rt.LoadKojoAsync(erk, "kojo/dmg/greet.erk");

            Assert.NotNull(rt.Configs.Find("chara", "dmg"));
            int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [dmg], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Single(rt.SayHistory);
            Assert.Equal("欢迎回来！", rt.SayHistory[0].Text);

            var exports = modRet[0].Read<LuaTable>();
            var gainRes = await rt.CallAsync(exports["calc_favor_gain"].Read<LuaFunction>(), [10]);
            Assert.Equal(25, gainRes[0].Read<double>());
        }

        // 2) EraEngine across LuaCSharp / NLua (Lua 5.4) / MoonSharp (Lua 5.1)
        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var dmgObj = engine.Backend.CreateTable();
            engine.Backend.SetTableField(dmgObj, "name", "黑魔导女孩");
            engine.SetCharacter("dmg", dmgObj);

            await engine.LoadConfigAsync(erc, "characters/dmg.erc");
            await engine.ExecuteAsync(ers, "scripts/calc.ers", strictFileSeparation: true);
            await engine.LoadKojoAsync(erk, "kojo/dmg/greet.erk");

            Assert.NotNull(engine.FindConfig("chara", "dmg"));
            int fired = await engine.InvokeHooksAsync("Talk", [dmgObj], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Single(engine.SayHistory);
            Assert.Equal("欢迎回来！", engine.SayHistory[0].Text);
        }
    }
}
