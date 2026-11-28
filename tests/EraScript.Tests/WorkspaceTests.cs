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
        string srcDir = Path.Combine(tempRoot, "scripts");
        string outDir = Path.Combine(tempRoot, "dist");
        Directory.CreateDirectory(srcDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(srcDir, "dmg_talk.ers"), """
                #assert(MASTER_LP == 8000, "必须是大师规则 LP")

                chara "dark_magician_girl" {
                    name: "黑魔导女孩",
                    starting_lp: #run MASTER_LP
                }

                [Talk(priority: 200)]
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
            ws.AddBuildDirectory("scripts");

            // 模拟 Jai 编译器拦截：在解析到 dmg_talk.ers 后动态注入一份生成代码（add_build_string）
            var seenPhases = new List<EraWorkspaceMessageKind>();
            ws.OnMessage(msg =>
            {
                seenPhases.Add(msg.Kind);
                if (msg.Kind == EraWorkspaceMessageKind.FileParsed && msg.FilePath == "dmg_talk.ers")
                {
                    ws.AddBuildString("generated/manifest.ers", """
                        export const PACK_ID = "core_mod"
                        export const FOLDED_LP = #run (MASTER_LP / 2)
                        """);
                }
            });

            var report = await ws.BuildAsync();

            Assert.True(report.Success, string.Join("; ", report.Diagnostics));
            Assert.Equal(2, report.Units.Count);
            Assert.Contains(report.Units, u => u.VirtualPath == "dmg_talk.ers" && u.EmittedLuaPath is not null && File.Exists(u.EmittedLuaPath));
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

            Workspace.add_build_string(ws, "main.ers", "chara \"dmg\" { name: \"黑魔导女孩\", lp: #run RULE_LP }")

            let parsedFiles = []
            Workspace.on_message(ws, msg => {
                if (msg.kind == "FileParsed") {
                    parsedFiles.push(msg.file)
                    if (msg.file == "main.ers") {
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
}
