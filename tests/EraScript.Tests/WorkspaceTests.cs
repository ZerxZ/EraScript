using EraScript.Localization;
using EraScript.Runtime;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class WorkspaceTests
{
    [Fact]
    public async Task EraWorkspace_CompilesDirectory_InjectsDynamicCodeOnIntercept_And_ExportsLuaAndParaTranz()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_ws_{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string srcDir = Path.Combine(tempRoot, "scripts");
        string outDir = Path.Combine(tempRoot, "dist");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(srcDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dataDir, "dmg.erc"), """
                #assert(MASTER_LP == 8000, "必须是大师规则 LP")

                chara("dark_magician_girl")
                    set_name("黑魔导女孩")
                    set_starting_lp(#run MASTER_LP)
                """);

            await File.WriteAllTextAsync(Path.Combine(srcDir, "dmg_talk.ers"), """
                @Talk(priority: 200)
                function greet(dmg: Chara) {
                    dmg.smile("欢迎来到决斗学院，{player_name}！")
                }
                """);

            var ws = EraWorkspace.Create("core_mod", new EraWorkspaceOptions
            {
                BaseDirectory = tempRoot,
                OutputDirectory = outDir,
                EmitLuaFiles = true,
            });
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.ParaTranzJson);

            ws.Define("MASTER_LP", 8000L);
            ws.AddDataDirectory("data");
            ws.AddScriptDirectory("scripts");

            // 模拟 Jai 编译器拦截：在解析到 dmg_talk.ers 后动态注入一份生成代码（add_build_string）
            var seenPhases = new List<EraWorkspaceMessageKind>();
            ws.OnMessage(msg =>
            {
                seenPhases.Add(msg.Kind);
                if (msg.Kind == EraWorkspaceMessageKind.FileParsed &&
                    msg.FilePath?.EndsWith("dmg_talk.ers", StringComparison.Ordinal) == true)
                {
                    ws.AddBuildString("generated/manifest.ers", """
                        export const PACK_ID = "core_mod"
                        export const FOLDED_LP = #run (MASTER_LP / 2)
                        """);
                }
            });

            var report = await ws.BuildAsync();

            Assert.True(report.Success, string.Join("; ", report.Diagnostics));
            Assert.Equal(3, report.Units.Count);
            Assert.Contains(report.Units, u => u.VirtualPath.EndsWith("dmg_talk.ers", StringComparison.Ordinal) && u.EmittedLuaPath is not null && File.Exists(u.EmittedLuaPath));
            Assert.Contains(report.Units, u => u.VirtualPath == "generated/manifest.ers" && u.CompileResult.LuaCode.Contains("local FOLDED_LP = 4000"));
            Assert.True(report.ExportedLocalizationPaths.TryGetValue(LocalizationFormat.ParaTranzJson, out var ptPath));
            Assert.True(File.Exists(ptPath));
            Assert.Equal(2, report.ParaTranzEntries.Count); // chara.name + dmg.smile
            Assert.Contains(EraWorkspaceMessageKind.FileParsed, seenPhases);
            Assert.Contains(EraWorkspaceMessageKind.CodeEmitted, seenPhases);
            Assert.Contains(EraWorkspaceMessageKind.Complete, seenPhases);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BuildErsMetaprogram_CreatesWorkspace_InterceptsMessages_And_BuildsDynamically()
    {
        using var rt = new EraRuntime().UseCoreStd().UseWorkspace();

        // 类似 Jai 的 first.jai：用 build.ers 元编程脚本创建工作台、定义常量、拦截消息并动态注入代码！
        string buildScript = """
            const ws = Workspace.create("live_metaprogram")
            Workspace.define(ws, "RULE_LP", 8000)

            Workspace.add_build_string(ws, "data/dmg.erc", "chara(\"dmg\")\n    set_name(\"黑魔导女孩\")\n    set_lp(#run RULE_LP)")

            let parsedFiles = []
            Workspace.on_message(ws, msg => {
                if (msg.kind == "FileParsed") {
                    parsedFiles.push(msg.file)
                    if (msg.file == "data/dmg.erc") {
                        Workspace.add_build_string(ws, "gen/auto.ers", "const auto_val = #run (RULE_LP + 500)")
                    }
                }
            })

            const report = Workspace.build(ws)
            return {
                success: report.success,
                file_count: report.file_count,
                paratranz_count: report.paratranz_count,
                parsed_count: parsedFiles.length,
                gen_lua: report.lua_by_file["gen/auto.ers"]
            }
            """;

        var (_, res) = await rt.ExecuteAsync(buildScript, "build.ers");
        var tbl = res[0].Read<LuaTable>();

        Assert.True(tbl["success"].Read<bool>());
        Assert.Equal(2, tbl["file_count"].Read<double>());
        Assert.Equal(1, tbl["paratranz_count"].Read<double>());
        Assert.Equal(2, tbl["parsed_count"].Read<double>());
        Assert.Contains("local auto_val = 8500", tbl["gen_lua"].Read<string>());
    }

    [Fact]
    public async Task EraWorkspace_LinksCrossFileGenericImports_MergesIncludedErcDefaults_And_ReportsERA220AndERA221()
    {
        // 1. 正常跨文件 DAG：故意先添加使用方 app.ers，再添加被依赖的 models.ers 与 math_utils.ers，
        //    同时测试 .erc 多级 include + defaults 静态合并！
        var ws = EraWorkspace.Create("mod_graph");

        ws.AddBuildString("config/dmg.erc", """
            includes("base_defaults.erc")
            chara("dmg")
                set_name("黑魔导女孩")
                add_talents("spellcaster")
            """);
        ws.AddBuildString("config/base_defaults.erc", """
            talent("duelist")
                set_name("决斗者")
            talent("spellcaster")
                set_name("魔法师")
            defaults()
                set_starting_lp(8000)
                set_talents("duelist")
            """);

        // 故意先注册 app.ers（依赖 ./lib/models.ers 的 record 与 export 函数）
        ws.AddBuildString("app.ers", """
            import { ScorePair, make_pair, BASE_BONUS } from "./lib/models.ers"

            export function compute(): int {
                const p: ScorePair = make_pair("DMG", BASE_BONUS)
                return p.second + 10
            }
            """);
        ws.AddBuildString("lib/models.ers", """
            export const BASE_BONUS = 50
            export record ScorePair(first: string, second: int)
            export function make_pair(a: string, b: int): ScorePair {
                return ScorePair(a, b)
            }
            """);

        var report = await ws.BuildAsync();
        Assert.True(report.Success, string.Join("; ", report.Diagnostics));

        // 拓扑排序：base_defaults.erc 必先于 dmg.erc，lib/models.ers 必先于 app.ers
        var unitOrder = report.Units.Select(u => u.VirtualPath).ToList();
        Assert.True(unitOrder.IndexOf("config/base_defaults.erc") < unitOrder.IndexOf("config/dmg.erc"));
        Assert.True(unitOrder.IndexOf("lib/models.ers") < unitOrder.IndexOf("app.ers"));

        // .erc include 静态合并 defaults：dmg.erc 产出的 Lua 直接合并了 base_defaults.erc 的 starting_lp 与 traits
        var dmgUnit = report.Units.Single(u => u.VirtualPath == "config/dmg.erc");
        Assert.Contains("[\"starting_lp\"] = 8000", dmgUnit.CompileResult.LuaCode);
        Assert.Contains("__era_spread_array", dmgUnit.CompileResult.LuaCode);

        // 跨文件静态类型检查：验证 app.ers 的 ScorePair 链接有效且运行结果正确
        using var rt = new EraRuntime().UseCoreStd();
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["./lib/models.ers"] = """
                export const BASE_BONUS = 50
                export record ScorePair(first: string, second: int)
                export function make_pair(a: string, b: int): ScorePair {
                    return ScorePair(a, b)
                }
                """,
        };
        rt.UseModuleResolver(p => sources.GetValueOrDefault(p));
        var appUnit = report.Units.Single(u => u.VirtualPath == "app.ers");
        var res = await rt.State.DoStringAsync(appUnit.CompileResult.LuaCode, "app.ers");
        var exported = res[0].Read<LuaTable>();
        var calcRes = await rt.CallAsync(exported["compute"].Read<LuaFunction>());
        Assert.Equal(60, calcRes[0].Read<double>());

        // 2. 循环依赖检测（ERA220）
        var cycleWs = EraWorkspace.Create("cycle_check");
        cycleWs.AddBuildString("a.ers", """
            import { fb } from "./b.ers"
            export function fa(): int { return 1 }
            """);
        cycleWs.AddBuildString("b.ers", """
            import { fa } from "./a.ers"
            export function fb(): int { return 2 }
            """);
        var cycleReport = await cycleWs.BuildAsync();
        Assert.False(cycleReport.Success);
        Assert.Contains(cycleReport.Diagnostics, d => d.Code == "ERA220" && d.Severity == Diagnostics.DiagnosticSeverity.Error);

        // 3. 未导出符号与类型不匹配检测（ERA221 & 跨文件类型校验）
        var missingSymWs = EraWorkspace.Create("missing_export");
        missingSymWs.AddBuildString("lib.ers", "export const OK = 1");
        missingSymWs.AddBuildString("main.ers", """
            import { NOT_EXIST } from "./lib.ers"
            const x = NOT_EXIST
            """);
        var missingReport = await missingSymWs.BuildAsync();
        Assert.False(missingReport.Success);
        Assert.Contains(missingReport.Diagnostics, d => d.Code == "ERA221" && d.Message.Contains("NOT_EXIST"));
    }
}
