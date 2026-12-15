using System.IO.Pipelines;
using System.Text.Json;
using EraScript.Lexing;
using EraScript.Lsp;
using EraScript.Lsp.Grammars;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using Xunit;

namespace EraScript.Tests;

public sealed class LspServerTests
{
    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "EraScript.sln"))) return dir;
            dir = Path.GetDirectoryName(dir) ?? "";
        }

        throw new InvalidOperationException("Cannot locate EraScript.sln.");
    }

    [Fact]
    public void StringBuilder_Completion_Hover_And_SignatureHelp_Work()
    {
        var ws = new EraLspWorkspace();
        var features = new EraLspFeatures(ws);

        string uri = EraLspWorkspace.FilePathToUri(Path.Combine(FindRepoRoot(), "example", "content", "scripts", "sb_test.ers"));
        string code = """
            function build_doc(): string {
                const sb = new StringBuilder()
                sb.append_line("hello")
                sb.
                return sb.to_string()
            }
            """;

        ws.OpenDocument(uri, code);
        var doc = ws.AnalyzeDocument(uri)!;

        // 1. Member completion on incomplete `sb.` line (line 3, after `    sb.`)
        var comp = features.GetCompletions(doc, new LspPosition(3, 7));
        Assert.Contains(comp.Items, i => i.Label == "append_line");
        Assert.Contains(comp.Items, i => i.Label == "append_indent_line");
        Assert.Contains(comp.Items, i => i.Label == "append_join");
        Assert.Contains(comp.Items, i => i.Label == "to_string");
        Assert.Contains(comp.Items, i => i.Label == "length");
        Assert.Contains(comp.Items, i => i.Label == "indent_level");

        // 2. Hover on `append_line` (line 2)
        var hover = features.GetHover(doc, new LspPosition(2, 10));
        Assert.NotNull(hover);
        Assert.Contains("StringBuilder", hover!.Contents.Value);

        // 3. Signature help on `sb.append_join(", ", `
        string sigCode = """
            function build_doc(): string {
                const sb = new StringBuilder()
                sb.append_join(", ",
                return sb.to_string()
            }
            """;
        ws.UpdateDocument(uri, sigCode);
        var sigDoc = ws.AnalyzeDocument(uri)!;
        var sig = features.GetSignatureHelp(sigDoc, new LspPosition(2, 24));
        Assert.NotNull(sig);
        Assert.Equal(1, sig!.ActiveParameter);
        Assert.Contains("append_join", sig.Signatures[0].Label);
    }

    [Fact]
    public void GeneratorScript_AutoInfers_Ctx_And_Cls_With_Zero_Errors()
    {
        string repoRoot = FindRepoRoot();
        string exampleContent = Path.Combine(repoRoot, "example", "content");
        string genPath = Path.Combine(exampleContent, "generators", "auto_snapshot.ers");
        string buildPath = Path.Combine(exampleContent, "build.ers");

        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleContent]);
        var features = new EraLspFeatures(ws);

        // 1. Real example/content/build.ers & auto_snapshot.ers should analyze with 0 errors
        var buildDoc = ws.AnalyzeDocument(EraLspWorkspace.FilePathToUri(buildPath))!;
        var buildErrors = features.GetDiagnostics(buildDoc).Where(d => d.Severity == LspDiagnosticSeverity.Error).ToList();
        Assert.Empty(buildErrors);

        var genDoc = ws.AnalyzeDocument(EraLspWorkspace.FilePathToUri(genPath))!;
        var genErrors = features.GetDiagnostics(genDoc).Where(d => d.Severity == LspDiagnosticSeverity.Error).ToList();
        Assert.Empty(genErrors);

        // 2. Typing `ctx.` and `cls.` inside generator callback completes GeneratorContext & GeneratorClassInfo members
        string genUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleContent, "generators", "test_gen.ers"));
        string genSrc = """
            generator("demo")
                on_generate(ctx => {
                    ctx.
                    const classes = ctx.classes("AutoSnapshot")
                    for (classes) {
                        const cls = it
                        cls.
                    }
                })
            generator_end()
            """;
        ws.OpenDocument(genUri, genSrc);
        var testDoc = ws.AnalyzeDocument(genUri)!;

        var ctxComp = features.GetCompletions(testDoc, new LspPosition(2, 12));
        Assert.Contains(ctxComp.Items, i => i.Label == "classes");
        Assert.Contains(ctxComp.Items, i => i.Label == "configs");
        Assert.Contains(ctxComp.Items, i => i.Label == "add_source");
        Assert.Contains(ctxComp.Items, i => i.Label == "report_error");

        var clsComp = features.GetCompletions(testDoc, new LspPosition(6, 16));
        Assert.Contains(clsComp.Items, i => i.Label == "name");
        Assert.Contains(clsComp.Items, i => i.Label == "is_partial");
        Assert.Contains(clsComp.Items, i => i.Label == "fields");
        Assert.Contains(clsComp.Items, i => i.Label == "methods");
    }

    [Fact]
    public void Workspace_Erc_Erk_And_CrossFile_Import_Intelligence_Work()
    {
        string repoRoot = FindRepoRoot();
        string exampleContent = Path.Combine(repoRoot, "example", "content");

        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleContent]);
        var features = new EraLspFeatures(ws);

        // .erc workspace index populated
        Assert.True(ws.Characters.ContainsKey("aria"));
        Assert.True(ws.Talents.ContainsKey("barista_ace"));
        Assert.True(ws.Talents.ContainsKey("element"));
        Assert.True(ws.Flags.ContainsKey("vip_guest"));

        // 1. Cross-file import symbol completion & go-to-definition
        string logicPath = Path.Combine(exampleContent, "scripts", "cafe_logic.ers");
        string logicUri = EraLspWorkspace.FilePathToUri(logicPath);
        var logicDoc = ws.AnalyzeDocument(logicUri)!;

        // Import { ... } completion on line 4 (`import { ShiftPhase, ... } from "./models.ers"`)
        var impComp = features.GetCompletions(logicDoc, new LspPosition(4, 10));
        Assert.Contains(impComp.Items, i => i.Label == "ShiftPhase");
        Assert.Contains(impComp.Items, i => i.Label == "OrderTracker");
        Assert.Contains(impComp.Items, i => i.Label == "DrinkOrder");

        // Go to definition on `ShiftPhase` -> jumps to models.ers
        var def = features.GetDefinition(logicDoc, new LspPosition(10, 36));
        Assert.NotNull(def);
        Assert.EndsWith("models.ers", EraLspWorkspace.UriToFilePath(def!.Uri), StringComparison.OrdinalIgnoreCase);

        // Document symbols & semantic tokens & inlay hints
        var symbols = features.GetDocumentSymbols(logicDoc);
        Assert.Contains(symbols, s => s.Name == "run_shift_service");

        var hints = features.GetInlayHints(logicDoc, null);
        Assert.NotEmpty(hints);

        var semTokens = features.GetSemanticTokens(logicDoc);
        Assert.True(semTokens.Data.Length >= 5 && semTokens.Data.Length % 5 == 0);

        // 2. .erc completion: verbs inside chara block + talent key + enum value
        string ercUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleContent, "data", "chara", "new_chara.erc"));
        string ercCode = """
            chara("nova")
                set_
                add_talents("
                set_talent("element", "
            """;
        ws.OpenDocument(ercUri, ercCode);
        var ercDoc = ws.AnalyzeDocument(ercUri)!;

        var verbComp = features.GetCompletions(ercDoc, new LspPosition(1, 8));
        Assert.Contains(verbComp.Items, i => i.Label == "set_name");
        Assert.Contains(verbComp.Items, i => i.Label == "set_bio");

        var talentStrComp = features.GetCompletions(ercDoc, new LspPosition(2, 17));
        Assert.Contains(talentStrComp.Items, i => i.Label == "barista_ace");
        Assert.Contains(talentStrComp.Items, i => i.Label == "bravery");

        var enumValComp = features.GetCompletions(ercDoc, new LspPosition(3, 27));
        Assert.Contains(enumValComp.Items, i => i.Label == "light");
        Assert.Contains(enumValComp.Items, i => i.Label == "fire");

        // 3. .erk completion: @ directives, speaker expressions, and @DO member access
        string erkUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleContent, "kojo", "aria", "test_kojo.erk"));
        string erkCode = """
            @KOJO demo
                @
                aria.
                @DO aria.talents.
            """;
        ws.OpenDocument(erkUri, erkCode);
        var erkDoc = ws.AnalyzeDocument(erkUri)!;

        var dirComp = features.GetCompletions(erkDoc, new LspPosition(1, 5));
        Assert.Contains(dirComp.Items, i => i.Label == "@CHOICE");
        Assert.Contains(dirComp.Items, i => i.Label == "@IF");

        var exprComp = features.GetCompletions(erkDoc, new LspPosition(2, 9));
        Assert.Contains(exprComp.Items, i => i.Label == "smile");
        Assert.Contains(exprComp.Items, i => i.Label == "surprised");

        var talentMemberComp = features.GetCompletions(erkDoc, new LspPosition(3, 21));
        Assert.Contains(talentMemberComp.Items, i => i.Label == "barista_ace");
        Assert.Contains(talentMemberComp.Items, i => i.Label == "element");
    }

    [Fact]
    public async Task OmniSharp_LanguageServer_EndToEnd_RoundTrip_Works()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var publishedDiags = new TaskCompletionSource<PublishDiagnosticsParams>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 主内容包与独立章节示例共享 example 下的资源清单。
        string exampleRoot = Path.Combine(FindRepoRoot(), "example");
        var configUri = DocumentUri.FromFileSystemPath(Path.Combine(exampleRoot, "content", "data", "activity.erc"));
        var configDiagnostics = new TaskCompletionSource<PublishDiagnosticsParams>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workspace = new EraLspWorkspace();
        workspace.SetWorkspaceRoots([exampleRoot]);
        var serverTask = EraLspServer.StartAsync(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(), workspace: workspace);

        var clientTask = LanguageClient.From(options =>
        {
            options
                .WithInput(serverToClient.Reader.AsStream())
                .WithOutput(clientToServer.Writer.AsStream())
                .OnPublishDiagnostics(p =>
                {
                    if (p.Uri.Equals(configUri)) configDiagnostics.TrySetResult(p);
                    else publishedDiags.TrySetResult(p);
                });
        });

        await Task.WhenAll(serverTask, clientTask);
        using var server = await serverTask;
        using var client = await clientTask;

        string docPath = Path.Combine(exampleRoot, "content", "scripts", "omnisharp_rpc_demo.ers");
        var docUri = DocumentUri.FromFileSystemPath(docPath);

        client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = docUri,
                LanguageId = "erascript",
                Version = 1,
                Text = "const sb = new StringBuilder()\nsb.append_line(\"ok\")\n",
            },
        });

        var diagNotif = await publishedDiags.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(diagNotif.Diagnostics);

        var hover = await client.TextDocument.RequestHover(new HoverParams
        {
            TextDocument = new TextDocumentIdentifier(docUri),
            Position = new Position(1, 1),
        });
        Assert.NotNull(hover);
        Assert.Contains("StringBuilder", hover!.Contents.MarkupContent?.Value ?? "");

        var completion = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(docUri),
            Position = new Position(1, 3),
        });
        Assert.Contains(completion.Items, i => i.Label == "append_line");
        Assert.Contains(completion.Items, i => i.Label == "to_string");

        // 仅打开内容目录时，客户端仍应拿到自定义配置的大纲，且选中范围不能超出声明范围。
        client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = configUri, LanguageId = "eraconfig", Version = 1,
                Text = "activity(\"shiori\")\n    set_title(\"热可可\")\n    set_dp_change(-80)",
            },
        });
        Assert.Empty((await configDiagnostics.Task.WaitAsync(TimeSpan.FromSeconds(5))).Diagnostics);
        var outline = await client.TextDocument.RequestDocumentSymbol(new DocumentSymbolParams
        {
            TextDocument = new TextDocumentIdentifier(configUri),
        });
        var activity = Assert.Single(outline!).DocumentSymbol!;
        Assert.Equal("activity(\"shiori\")", activity.Name);
        Assert.True(activity.Range.Start.Character <= activity.SelectionRange.Start.Character);
        Assert.True(activity.Range.End.Character >= activity.SelectionRange.End.Character);

        // 同样通过真实 OmniSharp 协议验证 .erc 与 .erk 文件的补全与悬停！
        string ercPath = Path.Combine(exampleRoot, "content", "data", "chara", "aria.erc");
        var ercUri = DocumentUri.FromFileSystemPath(ercPath);
        string ercText = File.ReadAllText(ercPath) + "\n    set_\n";
        client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = ercUri,
                LanguageId = "eraconfig",
                Version = 1,
                Text = ercText,
            },
        });

        int ercLastLine = EraLspWorkspace.SplitLines(ercText).Length - 2;
        var ercComp = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(ercUri),
            Position = new Position(ercLastLine, 8),
        });
        Assert.Contains(ercComp.Items, i => i.Label == "set_name");
        Assert.Contains(ercComp.Items, i => i.Label == "add_talents");

        string[] ercLines = EraLspWorkspace.SplitLines(ercText);
        int setNameLine = Array.FindIndex(ercLines, l => l.Contains("set_name", StringComparison.Ordinal));
        Assert.True(setNameLine >= 0);
        var ercHover = await client.TextDocument.RequestHover(new HoverParams
        {
            TextDocument = new TextDocumentIdentifier(ercUri),
            Position = new Position(setNameLine, 6), // set_name
        });
        Assert.NotNull(ercHover);
        Assert.Contains("set_name", ercHover!.Contents.MarkupContent?.Value ?? "");

        string erkPath = Path.Combine(exampleRoot, "content", "kojo", "aria", "opening.erk");
        var erkUri = DocumentUri.FromFileSystemPath(erkPath);
        string erkText = File.ReadAllText(erkPath) + "\n@TALK(PRIORITY: 50)\n    @\n    aria.\n    欢迎光临，{\n";
        client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = erkUri,
                LanguageId = "erakojo",
                Version = 1,
                Text = erkText,
            },
        });

        int erkLinesCount = EraLspWorkspace.SplitLines(erkText).Length;
        var signature = await client.TextDocument.RequestSignatureHelp(new SignatureHelpParams
        {
            TextDocument = new TextDocumentIdentifier(erkUri),
            Position = new Position(erkLinesCount - 5, 16),
        });
        var talk = Assert.Single(signature!.Signatures);
        Assert.StartsWith("@TALK(", talk.Label);
        Assert.Contains("口上触发优先级", talk.Parameters!.First().Documentation?.MarkupContent?.Value);

        var erkAtComp = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(erkUri),
            Position = new Position(erkLinesCount - 4, 5),
        });
        Assert.Contains(erkAtComp.Items, i => i.Label == "@CHOICE");
        Assert.Contains(erkAtComp.Items, i => i.Label == "@DO");

        var erkExprComp = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(erkUri),
            Position = new Position(erkLinesCount - 3, 9),
        });
        Assert.Contains(erkExprComp.Items, i => i.Label == "smile");
        Assert.Contains(erkExprComp.Items, i => i.Label == "surprised");

        var erkPhComp = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(erkUri),
            Position = new Position(erkLinesCount - 2, 10),
        });
        Assert.Contains(erkPhComp.Items, i => i.Label == "player");

        var story = DocumentUri.FromFileSystemPath(Path.Combine(exampleRoot, "story", "editing.erk"));
        client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem
            {
                Uri = story,
                LanguageId = "erakojo",
                Version = 1,
                Text = "@KOJO start\n    @SET count = 2\n    @MOVE aria r",
            },
        });
        var positions = await client.TextDocument.RequestCompletion(new CompletionParams
        {
            TextDocument = new TextDocumentIdentifier(story),
            Position = new Position(2, 16),
            Context = new CompletionContext { TriggerKind = CompletionTriggerKind.TriggerCharacter, TriggerCharacter = " " },
        });
        var right = Assert.Single(positions.Items, item => item.Label == "right");
        Assert.Equal("right", right.TextEdit?.TextEdit?.NewText);
        var fixes = await client.TextDocument.RequestCodeAction(new CodeActionParams
        {
            TextDocument = new TextDocumentIdentifier(story),
            Range = new(new Position(1, 4), new Position(1, 8)),
            Context = new CodeActionContext { Diagnostics = new Container<Diagnostic>(), Only = new Container<CodeActionKind>(CodeActionKind.QuickFix) },
        });
        var fix = Assert.Single(fixes!).CodeAction!;
        Assert.Equal(CodeActionKind.QuickFix, fix.Kind);
        Assert.Equal("@LET", Assert.Single(fix.Edit!.Changes![story]).NewText);

        await client.Shutdown();
        await clientToServer.Writer.CompleteAsync();
        await serverToClient.Writer.CompleteAsync();
    }

    [Fact]
    public void LuaImports_CSharpHostBindings_MultilineChain_ThisPrivate_And_RecordWith_Work()
    {
        string repoRoot = FindRepoRoot();
        string exampleRoot = Path.Combine(repoRoot, "example");
        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleRoot]);
        var features = new EraLspFeatures(ws);

        // 1. order_service.ers 导入 .lua 零 ERA221 错误 + import { | } 补全 + F12 跳转到 plain_utils.lua
        string orderPath = Path.Combine(exampleRoot, "content", "lua_interop", "scripts", "order_service.ers");
        string orderUri = EraLspWorkspace.FilePathToUri(orderPath);
        var orderDoc = ws.AnalyzeDocument(orderUri)!;
        var orderErrors = features.GetDiagnostics(orderDoc).Where(d => d.Severity == LspDiagnosticSeverity.Error).ToList();
        Assert.Empty(orderErrors);

        var luaImportComp = features.GetCompletions(orderDoc, new LspPosition(5, 10));
        Assert.Contains(luaImportComp.Items, i => i.Label == "round_int");
        Assert.Contains(luaImportComp.Items, i => i.Label == "join_two");

        var luaDef = features.GetDefinition(orderDoc, new LspPosition(39, 27)); // round_int
        Assert.NotNull(luaDef);
        Assert.EndsWith("plain_utils.lua", EraLspWorkspace.UriToFilePath(luaDef!.Uri), StringComparison.OrdinalIgnoreCase);

        // 2. cafe_logic.ers 自动发现 C# [EraModule] CafeApi + [EraHostType] guest + @AutoSummary tracker.describe()
        string cafePath = Path.Combine(exampleRoot, "content", "scripts", "cafe_logic.ers");
        string cafeUri = EraLspWorkspace.FilePathToUri(cafePath);
        string cafeProbe = File.ReadAllText(cafePath) + "\nfunction __probe(o: DrinkOrder, t: OrderTracker) {\n    CafeApi.\n    guest.\n    t.\n    const c = o with { \n}\n";
        ws.OpenDocument(cafeUri, cafeProbe);
        var cafeDoc = ws.AnalyzeDocument(cafeUri)!;
        int totalLines = cafeDoc.Lines.Length;

        var cafeApiComp = features.GetCompletions(cafeDoc, new LspPosition(totalLines - 6, 12));
        Assert.Contains(cafeApiComp.Items, i => i.Label == "brew_drink");
        Assert.Contains(cafeApiComp.Items, i => i.Label == "calc_drink_score");

        var guestComp = features.GetCompletions(cafeDoc, new LspPosition(totalLines - 5, 10));
        Assert.Contains(guestComp.Items, i => i.Label == "coins");
        Assert.Contains(guestComp.Items, i => i.Label == "earn_reputation");
        Assert.Contains(guestComp.Items, i => i.Label == "spend_coins");

        var trackerComp = features.GetCompletions(cafeDoc, new LspPosition(totalLines - 4, 6));
        Assert.Contains(trackerComp.Items, i => i.Label == "describe");
        Assert.Contains(trackerComp.Items, i => i.Label == "to_snapshot");
        Assert.Contains(trackerComp.Items, i => i.Label == "record_sale");

        var withComp = features.GetCompletions(cafeDoc, new LspPosition(totalLines - 3, 23));
        Assert.Contains(withComp.Items, i => i.Label == "item");
        Assert.Contains(withComp.Items, i => i.Label == "price");
        Assert.Contains(withComp.Items, i => i.Label == "rating");

        // 3. 多行链式 StringBuilder 补全 + 类内 this. 私有成员补全
        string chainUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleRoot, "content", "scripts", "chain_probe.ers"));
        string chainSrc = """
            class Box {
                private secret: int = 1
                public run() {
                    this.
                    const sb = new StringBuilder()
                    sb.append_line("a")
                      .indent()
                      .
                }
            }
            """;
        ws.OpenDocument(chainUri, chainSrc);
        var chainDoc = ws.AnalyzeDocument(chainUri)!;

        var thisComp = features.GetCompletions(chainDoc, new LspPosition(3, 13));
        Assert.Contains(thisComp.Items, i => i.Label == "secret");

        var multiLineComp = features.GetCompletions(chainDoc, new LspPosition(7, 11));
        Assert.Contains(multiLineComp.Items, i => i.Label == "append_indent_line");
        Assert.Contains(multiLineComp.Items, i => i.Label == "to_string");
    }

    [Fact]
    public void StringArgumentCompletions_For_Erc_And_BuildErs_PreventTypos()
    {
        string repoRoot = FindRepoRoot();
        string exampleContent = Path.Combine(repoRoot, "example", "content");
        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleContent]);
        var features = new EraLspFeatures(ws);

        // 1. .erc 字符串白名单补全：set_category / set_kojo_style / set_color / set_expressions / set_connections / set_talent 分级值
        string ercUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleContent, "data", "chara", "str_probe.erc"));
        string ercSrc = """
            chara("test")
                set_kojo_style("
                set_color("
                set_expressions("
                set_talent("bravery", 
                set_custom_mood("happy")
            location("lobby")
                set_connections("
                set_tags("
            talent("spark")
                set_category("
            """;
        ws.OpenDocument(ercUri, ercSrc);
        var ercDoc = ws.AnalyzeDocument(ercUri)!;

        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(1, 20)).Items, i => i.Label == "cheerful");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(2, 15)).Items, i => i.Label == "#60a5fa");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(3, 21)).Items, i => i.Label == "smile");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(4, 26)).Items, i => i.Label == "-1" && i.Detail!.Contains("怯懦"));
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(7, 21)).Items, i => i.Label == "counter");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(8, 14)).Items, i => i.Label == "indoor");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(10, 18)).Items, i => i.Label == "personality");

        // 自定义 set_custom_mood 动态悬停
        var customHover = features.GetHover(ercDoc, new LspPosition(5, 8));
        Assert.NotNull(customHover);
        Assert.Contains("custom_mood", customHover!.Contents.Value);

        // 2. build.ers 字符串白名单补全：set_target_lua / add_rules / add_generators / add_i18n / has_config / ctx.configs
        string buildUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleContent, "build_probe.ers"));
        string buildSrc = """
            set_project("demo")
            set_target_lua("
            add_rules("era.strict_roles", "
            includes("generators/auto_snapshot.ers")
            option("enable_dlc")
            target("app")
                add_generators("era.auto_summary", "
                add_i18n("json", "
                if (has_config("
            generator("g")
                on_generate(ctx => {
                    ctx.configs("
                    ctx.classes("
                })
            """;
        ws.OpenDocument(buildUri, buildSrc);
        var buildDoc = ws.AnalyzeDocument(buildUri)!;

        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(1, 16)).Items, i => i.Label == "lua54");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(2, 31)).Items, i => i.Label == "era.emit_meta");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(6, 40)).Items, i => i.Label == "auto_snapshot");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(7, 22)).Items, i => i.Label == "godot_csv");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(8, 20)).Items, i => i.Label == "enable_dlc");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(11, 21)).Items, i => i.Label == "chara");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(12, 21)).Items, i => i.Label == "AutoSummary");
    }

    [Fact]
    public void Lsp_BareIdentifierCompletions_InErcAndBuildErs()
    {
        var exampleDir = Path.Combine(FindRepoRoot(), "example");
        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleDir]);
        var features = new EraLspFeatures(ws);

        // 1. .erc 无引号裸标识符自动补全
        var ercUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleDir, "content", "data", "chara", "_bare_test.erc"));
        const string ercSrc = """
            talent(sample_t)
                set_kind(
                set_category(
            flag(sample_f)
                set_scope(
                set_type(
            chara(sample_c)
                add_talents(
                set_talent(element, 
                set_schedule({ morning: 
            """;
        ws.OpenDocument(ercUri, ercSrc);
        var ercDoc = ws.AnalyzeDocument(ercUri)!;

        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(1, 13)).Items, i => i.Label == "graded");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(1, 13)).Items, i => i.Label == "enum");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(2, 17)).Items, i => i.Label == "personality");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(4, 14)).Items, i => i.Label == "global");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(5, 13)).Items, i => i.Label == "bool");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(7, 16)).Items, i => i.Label == "barista_ace");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(8, 24)).Items, i => i.Label == "light");
        Assert.Contains(features.GetCompletions(ercDoc, new LspPosition(9, 28)).Items, i => i.Label == "counter");

        // 2. build.ers 强类型常量枚举无引号自动补全（含逗号后第二个参数与成员点号补全）
        var buildUri = EraLspWorkspace.FilePathToUri(Path.Combine(exampleDir, "content", "build_bare.ers"));
        const string buildSrc = """
            set_target_lua(
            add_rules(
            target("app")
                add_i18n(
                add_generators("auto_snapshot", 
            generator("g")
                on_generate(ctx => {
                    ctx.configs(
                })
            let t = LuaTarget.
            """;
        ws.OpenDocument(buildUri, buildSrc);
        var buildDoc = ws.AnalyzeDocument(buildUri)!;

        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(0, 15)).Items, i => i.Label == "LuaTarget.Lua54");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(1, 10)).Items, i => i.Label == "EraRule.StrictRoles");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(3, 13)).Items, i => i.Label == "I18n.Json");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(4, 36)).Items, i => i.Label == "EraGenerator.AutoSummary");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(7, 20)).Items, i => i.Label == "ConfigKind.Chara");
        Assert.Contains(features.GetCompletions(buildDoc, new LspPosition(9, 18)).Items, i => i.Label == "Lua54");
    }

    [Fact]
    public void AllGeneratedGrammars_TextMate_CodeMirror_HighlightJs_AreInSyncWithCompiler()
    {
        string repoRoot = FindRepoRoot();

        // 1. TextMate (.tmLanguage.json)
        string syntaxesDir = Path.Combine(repoRoot, "tooling", "vscode-erascript", "syntaxes");
        var tmGenerated = EraTextMateGenerator.GenerateAll();
        foreach (var (fileName, expectedJson) in tmGenerated)
        {
            string diskPath = Path.Combine(syntaxesDir, fileName);
            Assert.True(File.Exists(diskPath), $"缺少自动生成的 TextMate 语法文件：{diskPath}");
            using var parsed = JsonDocument.Parse(expectedJson);
            Assert.NotNull(parsed);
            string actualJson = File.ReadAllText(diskPath).Replace("\r\n", "\n");
            Assert.True(
                string.Equals(expectedJson, actualJson, StringComparison.Ordinal),
                $"TextMate 语法文件 '{fileName}' 已与编译器漂移！请运行：dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars");
        }

        // 2. CodeMirror 6 (.ts)
        string cmDir = Path.Combine(repoRoot, "tooling", "grammars", "codemirror");
        var cmGenerated = EraCodeMirrorGenerator.GenerateAll();
        foreach (var (fileName, expected) in cmGenerated)
        {
            string diskPath = Path.Combine(cmDir, fileName);
            Assert.True(File.Exists(diskPath), $"缺少自动生成的 CodeMirror 语法文件：{diskPath}");
            string actual = File.ReadAllText(diskPath).Replace("\r\n", "\n");
            Assert.True(
                string.Equals(expected, actual, StringComparison.Ordinal),
                $"CodeMirror 语法文件 '{fileName}' 已与编译器漂移！请运行：dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars");
        }

        // 3. highlight.js (.js / .d.ts)
        string hljsDir = Path.Combine(repoRoot, "tooling", "grammars", "highlightjs");
        var hljsGenerated = EraHighlightJsGenerator.GenerateAll();
        foreach (var (fileName, expected) in hljsGenerated)
        {
            string diskPath = Path.Combine(hljsDir, fileName);
            Assert.True(File.Exists(diskPath), $"缺少自动生成的 highlight.js 语法文件：{diskPath}");
            string actual = File.ReadAllText(diskPath).Replace("\r\n", "\n");
            Assert.True(
                string.Equals(expected, actual, StringComparison.Ordinal),
                $"highlight.js 语法文件 '{fileName}' 已与编译器漂移！请运行：dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars");
        }

        // 校验编译器元数据全部覆盖到三端
        string ersTm = tmGenerated["erascript.tmLanguage.json"];
        string ersCm = cmGenerated["erascript.ts"];
        string ersHljs = hljsGenerated["erascript.js"];
        foreach (string dir in EraLexer.DirectiveKinds.Keys)
        {
            Assert.Contains(dir, ersTm);
            Assert.Contains($"\"{dir}\"", ersCm);
            Assert.Contains(dir, ersHljs);
        }

        Assert.Contains("StringBuilder", ersTm);
        Assert.Contains("\"StringBuilder\"", ersCm);
        Assert.Contains("\"StringBuilder\"", ersHljs);

        var buildCat = HostTypeCatalog.CreateStandalone();
        EraBuildDslGlobals.RegisterToCatalog(buildCat);
        foreach (string dslFn in buildCat.Globals.Keys)
        {
            Assert.Contains(dslFn, ersTm);
            Assert.Contains($"\"{dslFn}\"", ersCm);
            Assert.Contains($"\"{dslFn}\"", ersHljs);
        }

        foreach (string constGroup in EraBuildDslGlobals.BuiltInConstantGroups.Keys)
        {
            Assert.Contains(constGroup, ersTm);
            Assert.Contains($"\"{constGroup}\"", ersCm);
            Assert.Contains($"\"{constGroup}\"", ersHljs);
        }
    }

    [Fact]
    public void XmakeErc_ModManifest_Extends_Defaults_And_DocumentSymbols_WorkInLsp()
    {
        string repoRoot = FindRepoRoot();
        string exampleRoot = Path.Combine(repoRoot, "example");
        var ws = new EraLspWorkspace();
        ws.SetWorkspaceRoots([exampleRoot]);
        var features = new EraLspFeatures(ws);

        // 1. mod.erc 自动注册 mod 配置块，LSP 0 错误，大纲包含 mod("festival_event")，且补全 Mod 清单动词
        string modErcPath = Path.Combine(exampleRoot, "mods", "festival_event", "mod.erc");
        string modErcUri = EraLspWorkspace.FilePathToUri(modErcPath);
        string modProbe = File.ReadAllText(modErcPath) + "\n    ";
        ws.OpenDocument(modErcUri, modProbe);
        var modDoc = ws.AnalyzeDocument(modErcUri)!;
        Assert.DoesNotContain(features.GetDiagnostics(modDoc), d => d.Severity == LspDiagnosticSeverity.Error);

        var modSymbols = features.GetDocumentSymbols(modDoc);
        Assert.Contains(modSymbols, s => s.Name == "mod(\"festival_event\")");

        var modComp = features.GetCompletions(modDoc, new LspPosition(modDoc.Lines.Length - 1, 4));
        Assert.Contains(modComp.Items, i => i.Label == "set_allow_override_base");
        Assert.Contains(modComp.Items, i => i.Label == "add_dependencies");

        // 2. Xmake .erc 中的 defaults("chara") / extends(|) / set_relation(|) / set_schedule_slot(|) 智能补全
        string probePath = Path.Combine(exampleRoot, "content", "data", "chara", "probe_xmake.erc");
        string probeUri = EraLspWorkspace.FilePathToUri(probePath);
        const string probeErc = """
            defaults("chara")
                
            chara("mika")
                extends(
                set_relation(
                set_schedule_slot(morning, 
            """;
        ws.OpenDocument(probeUri, probeErc);
        var probeDoc = ws.AnalyzeDocument(probeUri)!;

        var defaultsCharaComp = features.GetCompletions(probeDoc, new LspPosition(1, 4));
        Assert.Contains(defaultsCharaComp.Items, i => i.Label == "set_stamina");
        Assert.Contains(defaultsCharaComp.Items, i => i.Label == "set_favor");

        var extendsComp = features.GetCompletions(probeDoc, new LspPosition(3, 12));
        Assert.Contains(extendsComp.Items, i => i.Label == "aria");
        Assert.Contains(extendsComp.Items, i => i.Label == "leo");

        var relComp = features.GetCompletions(probeDoc, new LspPosition(4, 17));
        Assert.Contains(relComp.Items, i => i.Label == "aria");

        var slotLocComp = features.GetCompletions(probeDoc, new LspPosition(5, 31));
        Assert.Contains(slotLocComp.Items, i => i.Label == "counter");
    }
}
