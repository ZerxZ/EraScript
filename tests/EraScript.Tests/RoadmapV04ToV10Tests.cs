using System.Text;
using System.Text.Json.Nodes;
using EraScript.Ast;
using EraScript.Cli;
using EraScript.CodeGen;
using EraScript.Debugging;
using EraScript.Diagnostics;
using EraScript.Formatting;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;
using EraScript.Studio;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class RoadmapV04ToV10Tests
{
    [Fact]
    public async Task Formatter_IsIdempotent_PreservesComments_And_SupportsCliAndLsp()
    {
        const string messyErs = """
            // 顶部注释保留
            function add(a:int,b:int):int {
            const sum = a + b   // 行尾注释
            if (sum > 10) {
            return sum
            }
            return 0
            }
            """;

        string fmtErs = EraFormatter.Format(messyErs, EraFileKind.Script);
        Assert.Contains("// 顶部注释保留", fmtErs);
        Assert.Contains("// 行尾注释", fmtErs);
        Assert.Contains("    const sum = a + b // 行尾注释", fmtErs);
        Assert.Contains("        return sum", fmtErs);
        Assert.Equal(fmtErs, EraFormatter.Format(fmtErs, EraFileKind.Script)); // 严格幂等

        const string messyErc = """
            chara("aria")
            set_id(1001)
            set_name("艾莉娅")
            add_talents("cheerful","gentle")
            """;
        string fmtErc = EraFormatter.Format(messyErc, EraFileKind.Config);
        Assert.Contains("chara(\"aria\")\n    set_id(1001)\n    set_name(\"艾莉娅\")\n    add_talents(\"cheerful\", \"gentle\")", fmtErc);
        Assert.Equal(fmtErc, EraFormatter.Format(fmtErc, EraFileKind.Config));

        const string messyErk = """
              @TALK(PRIORITY: 200)
              @KOJO greet
                aria.smile: 你好！
                  @IF aria.favor > 10
                      .happy: 太开心了！
            """;
        string fmtErk = EraFormatter.Format(messyErk, EraFileKind.Kojo);
        Assert.StartsWith("@TALK(PRIORITY: 200)\n@KOJO greet\n    aria.smile: 你好！", fmtErk, StringComparison.Ordinal);
        Assert.Equal(fmtErk, EraFormatter.Format(fmtErk, EraFileKind.Kojo));

        // 验证 CLI `ers fmt --check` -> `ers fmt` -> `ers fmt --check`
        string tempDir = Path.Combine(Path.GetTempPath(), "era_fmt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string file = Path.Combine(tempDir, "messy.ers");
            await File.WriteAllTextAsync(file, messyErs);

            var outBuf = new StringWriter();
            var errBuf = new StringWriter();
            Assert.Equal(1, await EraCliRunner.RunAsync(["fmt", tempDir, "--check"], outBuf, errBuf));
            Assert.Equal(0, await EraCliRunner.RunAsync(["fmt", tempDir], outBuf, errBuf));
            Assert.Equal(0, await EraCliRunner.RunAsync(["fmt", tempDir, "--check"], outBuf, errBuf));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Lsp_References_Rename_And_Formatting_WorkAcrossDocuments()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "era_lsp_ref_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string aPath = Path.Combine(tempDir, "lib.ers");
            string bPath = Path.Combine(tempDir, "main.ers");
            const string aSrc = "export function calc_bonus(x: int): int {\n    return x + 5\n}\n";
            const string bSrc = "import { calc_bonus } from \"./lib.ers\"\nconst v = calc_bonus(10)\n";
            File.WriteAllText(aPath, aSrc);
            File.WriteAllText(bPath, bSrc);

            var ws = new EraLspWorkspace();
            ws.SetWorkspaceRoots([tempDir]);
            string aUri = EraLspWorkspace.FilePathToUri(aPath);
            string bUri = EraLspWorkspace.FilePathToUri(bPath);
            ws.OpenDocument(aUri, aSrc);
            ws.OpenDocument(bUri, bSrc);

            var features = new EraLspFeatures(ws);
            var docA = ws.AnalyzeDocument(aUri)!;

            // 1. 跨文件查找引用（lib.ers 声明 1 处 + main.ers import & 调用 2 处 = 共 3 处）
            var refs = features.GetReferences(docA, new LspPosition(0, 18), includeDeclaration: true);
            Assert.Equal(3, refs.Count);

            // 2. 跨文件重命名 calc_bonus -> compute_reward
            var rename = features.RenameSymbol(docA, new LspPosition(0, 18), "compute_reward");
            Assert.NotNull(rename);
            Assert.Equal(2, rename!.Changes.Count);

            // 3. 关键字重命名被安全拒绝
            Assert.Null(features.RenameSymbol(docA, new LspPosition(0, 18), "function"));

            // 4. LSP 格式化未对齐文档产出 TextEdit
            string unformattedUri = EraLspWorkspace.FilePathToUri(Path.Combine(tempDir, "unfmt.ers"));
            ws.OpenDocument(unformattedUri, "function f() {\nreturn 1\n}");
            var unfmtDoc = ws.AnalyzeDocument(unformattedUri)!;
            var fmtEdits = features.FormatDocument(unfmtDoc, 4);
            Assert.Single(fmtEdits);
            Assert.Contains("    return 1", fmtEdits[0].NewText);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Debugger_SourceMapDemangle_ConditionalBreakpoints_DapProtocol_And_DisconnectAntiDeadlock()
    {
        using var debugger = new EraDebugger
        {
            ConditionEvaluator = (cond, locals) =>
                cond == "好感 >= 50" && locals.TryGetValue("好感", out var v) && Convert.ToInt32(v) >= 50,
        };

        var map = new EraSourceMap("kojo/aria.erk");
        map.AddMapping(luaLine: 12, new SourceSpan("kojo/aria.erk", Line: 5, Column: 1, Length: 10));
        map.AddIdentifierMapping("_u_597d_611f", "好感");
        debugger.RegisterSourceMap(map);
        debugger.SetBreakpoints("kojo/aria.erk", [new EraBreakpoint(5, Condition: "好感 >= 50")]);

        using var outStream = new MemoryStream();
        using var session = new EraDapSession(debugger, Stream.Null, outStream);

        // 1. DAP initialize 请求激活客户端连接
        var initResp = await session.ProcessRequestObjectAsync(new JsonObject
        {
            ["seq"] = 1,
            ["type"] = "request",
            ["command"] = "initialize",
        });
        Assert.True(initResp["success"]!.GetValue<bool>());
        Assert.True(debugger.IsAttached);

        // 2. 条件不满足（好感=20 < 50）时断点不触发暂停
        await debugger.OnLineAsync("kojo/aria.erk", line: 12, isLuaLine: true,
            new Dictionary<string, object?> { ["_u_597d_611f"] = 20 });
        Assert.False(debugger.IsPaused);

        // 3. 条件满足（好感=60 >= 50）时在映射后的真实第 5 行暂停，并反混淆变量名为“好感”
        var vmTask = debugger.OnLineAsync("kojo/aria.erk", line: 12, isLuaLine: true,
            new Dictionary<string, object?> { ["_u_597d_611f"] = 60 }).AsTask();

        // 等待虚拟机进入暂停态
        SpinWait.SpinUntil(() => debugger.IsPaused, TimeSpan.FromSeconds(2));
        Assert.True(debugger.IsPaused);

        var stackResp = await session.ProcessRequestObjectAsync(new JsonObject
        {
            ["seq"] = 2,
            ["type"] = "request",
            ["command"] = "stackTrace",
        });
        int stoppedLine = stackResp["body"]!["stackFrames"]![0]!["line"]!.GetValue<int>();
        int frameId = stackResp["body"]!["stackFrames"]![0]!["id"]!.GetValue<int>();
        Assert.Equal(5, stoppedLine);

        var varsResp = await session.ProcessRequestObjectAsync(new JsonObject
        {
            ["seq"] = 3,
            ["type"] = "request",
            ["command"] = "variables",
            ["arguments"] = new JsonObject { ["variablesReference"] = frameId },
        });
        string varName = varsResp["body"]!["variables"]![0]!["name"]!.GetValue<string>();
        string varVal = varsResp["body"]!["variables"]![0]!["value"]!.GetValue<string>();
        Assert.Equal("好感", varName);
        Assert.Equal("60", varVal);

        // 4. IDE 断开连接防死锁保护：发送 disconnect 立即唤醒阻塞的 vmTask，且后续断点降级为 no-op
        await session.ProcessRequestObjectAsync(new JsonObject
        {
            ["seq"] = 4,
            ["type"] = "request",
            ["command"] = "disconnect",
        });

        await vmTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(debugger.IsAttached);
        Assert.False(debugger.IsPaused);

        // 断连后再次命中同一行，零阻塞直接返回
        await debugger.OnLineAsync("kojo/aria.erk", line: 12, isLuaLine: true,
            new Dictionary<string, object?> { ["_u_597d_611f"] = 80 }).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task EraBundle_OfflinePack_EmbeddedCSharpSpan_And_ZeroParseLoad_WorkAcrossRuntimes()
    {
        var ws = EraWorkspace.Create("bundle_demo", new EraWorkspaceOptions { TargetLua = LuaTarget.Lua54 });
        ws.AddBuildString("data/game.erc", """
            game("packed_cafe")
                set_name("离线星光馆")
                set_starting_coins(777)
            """);
        ws.AddBuildString("scripts/math.ers", """
            export function triple(n: int): int {
                return n * 3
            }
            """);
        ws.AddBuildString("scripts/entry.ers", """
            import { triple } from "./math.ers"
            global_calc = triple(14)
            """);

        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));

        var bundle = EraBundle.FromBuildResult(build, LuaTarget.Lua54);
        byte[] rawBytes = bundle.ToBytes();
        Assert.True(rawBytes.Length > 16);

        // 生成嵌入式 ReadOnlySpan<byte> C# 源码校验
        string csCode = EraBundle.GenerateEmbeddedCSharpSource(rawBytes, "MyGame.Generated", "ContentBundle");
        Assert.Contains("public static ReadOnlySpan<byte> Data =>", csCode);
        Assert.Contains("EraBundle.FromBytes(Data)", csCode);

        // 从字节反序列化并在零磁盘 IO、零重编译下直接加载进 EraRuntime 与 EraEngine(NLua)
        var unpacked = EraBundle.FromBytes(rawBytes);
        Assert.Equal("bundle_demo", unpacked.WorkspaceName);
        Assert.Equal(3, unpacked.Entries.Count);

        using var rt = new EraRuntime().UseCoreStd();
        await rt.LoadBundleAsync(unpacked);
        Assert.Equal("离线星光馆", rt.Configs.Find("game", "packed_cafe")!.Data["name"].Read<string>());
        Assert.Equal(42, rt.GetGlobal("global_calc").Read<double>());

        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
        await engine.LoadBundleAsync(unpacked);
        Assert.Equal(42.0, Convert.ToDouble(engine.Backend.GetGlobal("global_calc")));
    }

    [Fact]
    public async Task StudioWorkbench_S2ToS4_PlaytestWithStateDiff_I18n_Coverage_And_References()
    {
        string exampleContent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "example", "content"));
        Assert.True(Directory.Exists(exampleContent), $"找不到示例目录: {exampleContent}");

        var wb = new StudioWorkbenchService(exampleContent);

        // 1. S3 真 EraRuntime 沙箱试玩（选择 "special" 星尘手冲，自动捕获台词、选项与变量 Diff）
        var play = await wb.RunPlaytestAsync(
            kojoRelativePath: "kojo/aria/opening.erk",
            hookName: "Talk",
            choicePicks: ["special"],
            favorOverrides: new Dictionary<string, double> { ["aria"] = 60 });
        Assert.True(play.Success, string.Join("\n", play.Errors));
        Assert.NotEmpty(play.Dialogues);
        Assert.NotEmpty(play.LastChoices);
        Assert.NotEmpty(play.StateDiffs); // 选择 special 后好感/DP 发生变化

        // 2. S3 双语翻译台提取与校验
        var i18n = await wb.LoadTranslationsAsync();
        Assert.True(i18n.TotalEntries > 20);
        Assert.Empty(i18n.ValidationWarnings);

        // 3. S3 角色-口上覆盖率矩阵（aria 有 2 段 TALK 口上，leo 为 0 段）
        var coverage = await wb.BuildCoverageMatrixAsync();
        var ariaCov = Assert.Single(coverage, c => c.CharaKey == "aria");
        var leoCov = Assert.Single(coverage, c => c.CharaKey == "leo");
        Assert.Equal(2, ariaCov.TalkCount);
        Assert.Equal(0, leoCov.TotalSections);

        // 4. S3 全局符号引用反查
        var refs = wb.FindReferences("barista_ace");
        Assert.True(refs.Count >= 2); // talents.erc 定义 + aria.erc / cafe_logic.ers 引用
    }
}
