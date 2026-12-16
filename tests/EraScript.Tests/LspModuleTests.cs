using System.IO.Pipelines;
using System.Threading.Channels;
using EraScript.Lsp;
using EraScript.FileSystem;
using EraScript.Workspace;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Semantics;
using Xunit;

namespace EraScript.Tests;

public sealed class LspModuleTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("EraLsp-");
    private readonly EraLspWorkspace _workspace = new();
    private readonly EraLspFeatures _features;

    public LspModuleTests()
    {
        _workspace.SetWorkspaceRoots([_temp.CreateSubdirectory("project").FullName]);
        _features = new EraLspFeatures(_workspace);
    }

    private string FileInProject(string name) => Path.GetFullPath(Path.Combine(_temp.FullName, "project", name));
    private AnalyzedDocument Analyze(string name) =>
        Assert.IsType<AnalyzedDocument>(_workspace.AnalyzeDocument(FileInProject(name)));

    public void Dispose() => _temp.Delete(recursive: true);

    [Fact]
    public void EditingAndClosingALeafUpdatesTransitiveExportsButKeepsIndependentDocuments()
    {
        string leaf = FileInProject("leaf.ers");
        File.WriteAllText(leaf, "export const score = 42");
        _workspace.OpenDocument(FileInProject("middle.ers"), "import { score } from \"./leaf\"\nexport const total = score");
        _workspace.OpenDocument(FileInProject("main.ers"), "import { total } from \"./middle\"");
        _workspace.OpenDocument(FileInProject("other.ers"), "export const other = 1");
        var independent = Analyze("other.ers");
        EraType Total() => Analyze("main.ers").ImportedModules["./middle"].Values["total"];

        Assert.Equal(EraType.Int, Total());
        _workspace.OpenDocument(leaf, "export const score = \"forty two\"");
        Assert.Equal(EraType.String, Total());
        _workspace.UpdateDocument(leaf, "export const score = true");
        Assert.Equal(EraType.Bool, Total());
        _workspace.CloseDocument(leaf);
        Assert.Equal(EraType.Int, Total());
        Assert.Same(independent, Analyze("other.ers"));
    }

    [Fact]
    public void CompletionAndDefinitionSeeFilesThatExistOnlyInTheEditor()
    {
        string lib = FileInProject("new_lib.ers");
        const string text = "import { score } from \"./new_lib\"";
        _workspace.OpenDocument(lib, "export const score = 7\nexport const bonus = 3");
        _workspace.OpenDocument(FileInProject("main.ers"), text);
        var doc = Analyze("main.ers");
        Assert.Equal(lib, doc.ResolvedImportPaths["./new_lib"]);
        var pos = new LspPosition(0, text.IndexOf("new_lib", StringComparison.Ordinal));
        Assert.Equal(EraLspWorkspace.FilePathToUri(lib), _features.GetDefinition(doc, pos)?.Uri);
        Assert.Contains(_features.GetCompletions(doc, new(0, 10)).Items, x => x.Label == "bonus");
        Assert.Contains(_features.GetCompletions(doc, pos).Items, x => x.Label == "new_lib.ers");
        _workspace.CloseDocument(lib);
        Assert.Empty(Analyze("main.ers").ImportedModules);
    }

    [Fact]
    public void MissingAndHigherPriorityCandidatesAreTrackedUntilTheImporterChanges()
    {
        string main = FileInProject("sub/main.ers");
        string sibling = FileInProject("sub/lib.ers");
        string root = FileInProject("lib.ers");
        _workspace.OpenDocument(main, "import { score } from \"lib\"");
        Assert.Empty(Analyze("sub/main.ers").ImportedModules);
        _workspace.OpenDocument(sibling, "export const score = 1");
        Assert.Equal(sibling, Analyze("sub/main.ers").ResolvedImportPaths["lib"]);
        File.WriteAllText(root, "export const score = 2");
        _workspace.OnFileChangedOnDisk(root);
        Assert.Equal(root, Analyze("sub/main.ers").ResolvedImportPaths["lib"]);
        File.Delete(root);
        _workspace.OnFileChangedOnDisk(root);
        Assert.Equal(sibling, Analyze("sub/main.ers").ResolvedImportPaths["lib"]);
        _workspace.UpdateDocument(main, "export const score = 0");
        var detached = Analyze("sub/main.ers");
        _workspace.UpdateDocument(sibling, "export const score = 3");
        Assert.Same(detached, Analyze("sub/main.ers"));
    }

    [Fact]
    public void MountedModulesKeepTheirNamespaceForNestedImports()
    {
        string mount = _temp.CreateSubdirectory("library").FullName;
        _workspace.SetExternalModules(new Dictionary<string, string> { ["lib"] = mount });
        File.WriteAllText(Path.Combine(mount, "api.ers"), "import { score } from \"./leaf\"\nexport const total = score");
        File.WriteAllText(Path.Combine(mount, "leaf.ers"), "export const score = 9");
        _workspace.OpenDocument(FileInProject("leaf.ers"), "export const score = false");
        const string text = "import { total } from \"@lib/api\"";
        _workspace.OpenDocument(FileInProject("main.ers"), text);
        var doc = Analyze("main.ers");
        Assert.Equal(EraType.Int, doc.ImportedModules["@lib/api"].Values["total"]);
        var pos = new LspPosition(0, text.IndexOf("@lib", StringComparison.Ordinal) + 1);
        Assert.Equal(EraLspWorkspace.FilePathToUri(Path.Combine(mount, "api.ers")), _features.GetDefinition(doc, pos)?.Uri);
        _workspace.SetExternalModules(new Dictionary<string, string>());
        var denied = Analyze("main.ers");
        Assert.Empty(denied.ImportedModules);
        Assert.Contains(denied.CompileResult.Diagnostics, d => d.Code == "ERA226");
    }

    [Fact]
    public void RejectedPathsCannotBeReopenedByNavigationOrCompletion()
    {
        File.WriteAllText(Path.Combine(_temp.FullName, "outside.ers"), "export const hidden = 1");
        const string text = "import { hidden } from \"../outside\"";
        _workspace.OpenDocument(FileInProject("main.ers"), text);
        var doc = Analyze("main.ers");
        Assert.Contains(doc.CompileResult.Diagnostics, d => d.Code == "ERA226");
        var pos = new LspPosition(0, text.IndexOf("outside", StringComparison.Ordinal));
        Assert.Null(_features.GetDefinition(doc, pos));
        Assert.DoesNotContain(_features.GetCompletions(doc, new(0, 10)).Items, x => x.Label == "hidden");
        Assert.DoesNotContain(_features.GetCompletions(doc, pos).Items, x => x.Label == "outside.ers");
    }

    [Fact]
    public void IndexAndReferenceSearchShareDirectoryFiltersAndKeepOpenFiles()
    {
        void Write(string name, string text)
        {
            string path = FileInProject(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        Write("data/cast.erc", "chara(\"barista\")");
        Write("bin/old.erc", "chara(\"archived\")");
        Write("dist/meta/old.erc", "chara(\"generated\")");
        Write("dist/meta/types.meta.lua", "---@class CafeOrder\nlocal CafeOrder = {}");
        _workspace.SetWorkspaceRoots([FileInProject(""), FileInProject("data")]);
        _workspace.OpenDocument(FileInProject("draft.erc"), "chara(\"draft\")");
        _workspace.OpenDocument(FileInProject("main.ers"), "return 1");

        Assert.Equal(["barista", "draft"], _workspace.Characters.Keys.Order().ToArray());
        Assert.Contains("CafeOrder", Analyze("main.ers").Catalog.NamedTypes.Keys);
        Assert.Equal([FileInProject("data/cast.erc"), FileInProject("draft.erc"), FileInProject("main.ers")],
            _workspace.GetAllEraDocumentPaths());
    }

    [Fact]
    public void CyclicImportsTerminateAndForgetRemovedEdges()
    {
        string a = FileInProject("a.ers");
        string b = FileInProject("b.ers");
        _workspace.OpenDocument(a, "import { second } from \"./b\"\nexport const first = 1");
        _workspace.OpenDocument(b, "import { first } from \"./a\"\nexport const second = 2");
        var before = Analyze("a.ers");
        Assert.Equal(EraType.Int, before.ImportedModules["./b"].Values["second"]);
        _workspace.UpdateDocument(b, "export const second = false");
        Assert.Equal(EraType.Bool, Analyze("a.ers").ImportedModules["./b"].Values["second"]);
        var independent = Analyze("b.ers");
        _workspace.UpdateDocument(a, "export const first = 3");
        Assert.Same(independent, Analyze("b.ers"));
    }

    [Fact]
    public void LuaOverridesAndChangesOnDiskRefreshSymbolLists()
    {
        string lua = FileInProject("pricing.lua");
        File.WriteAllText(lua, "local M = {}\nfunction M.cost() return 1 end\nreturn M");
        _workspace.OpenDocument(FileInProject("main.ers"), "import { cost } from \"./pricing\"");
        Assert.Contains("cost", Analyze("main.ers").ImportedModules["./pricing"].Values.Keys);

        _workspace.OpenDocument(lua, "local M = {}\nfunction M.price() return 2 end\nreturn M");
        var changed = Analyze("main.ers");
        Assert.Contains("price", changed.ImportedModules["./pricing"].Values.Keys);
        Assert.Contains(changed.CompileResult.Diagnostics, d => d.Code == "ERA221");
        _workspace.CloseDocument(lua);
        Assert.DoesNotContain(Analyze("main.ers").CompileResult.Diagnostics, d => d.Code == "ERA221");
        File.Delete(lua);
        _workspace.OnFileChangedOnDisk(lua);
        Assert.Empty(Analyze("main.ers").ImportedModules);
    }

    [Fact]
    public async Task ExplicitRelativePathsDoNotSearchTheSourceDirectoryTwice()
    {
        const string main = "sub/main.ers";
        const string nested = "sub/sub/lib.ers";
        const string source = "import { score } from \"./lib\"";
        const string library = "export const score = 1";

        var vfs = EraVirtualFileSystem.CreateInMemory().SetOverlayFile(nested, library);
        Assert.Null(vfs.ResolveImportPath("./lib", main));
        Assert.Equal(nested, vfs.ResolveImportPath("./sub/lib", main));

        var report = await EraWorkspace.Create("relative")
            .AddBuildString(main, source).AddBuildString(nested, library).BuildAsync();
        Assert.Contains(report.Diagnostics, d => d.Code == "ERA221");

        _workspace.OpenDocument(FileInProject(main), source);
        _workspace.OpenDocument(FileInProject(nested), library);
        Assert.Empty(Analyze(main).ImportedModules);
        _workspace.UpdateDocument(FileInProject(main), "import { score } from \"./sub/lib\"");
        Assert.Equal(FileInProject(nested), Analyze(main).ResolvedImportPaths["./sub/lib"]);
    }

    [Theory]
    [InlineData("main.ers", "library.ers", "import { score } from \"./library\"\nexport const total = score",
        "export const score = 1", "export const other = 1", "ERA221")]
    [InlineData("order.erc", "warehouse.erc", "shipment(order)\n    set_origin(north)",
        "depot(north)", "depot(south)", "ERA229")]
    [InlineData("cast.erc", "places.erc", "chara(\"guest\")\n    set_schedule_slot(morning, counter)",
        "", "location(\"terrace\")", "ERA229")]
    public async Task ServerPublishesAndClearsDiagnosticsForTheUneditedReader(
        string readerFile, string sourceFile, string readerText, string valid, string missingKey, string code)
    {
        bool config = readerFile.EndsWith(".erc", StringComparison.Ordinal);
        if (config)
            _workspace.ConfigureCatalog = catalog =>
            {
                DepotConfig.RegisterToCatalog(catalog);
                ShipmentConfig.RegisterToCatalog(catalog);
            };
        var requests = new Pipe();
        var responses = new Pipe();
        var importer = DocumentUri.FromFileSystemPath(FileInProject(readerFile));
        var library = DocumentUri.FromFileSystemPath(FileInProject(sourceFile));
        var notifications = Channel.CreateUnbounded<PublishDiagnosticsParams>();
        var serverTask = EraLspServer.StartAsync(requests.Reader.AsStream(), responses.Writer.AsStream(), workspace: _workspace);
        var clientTask = LanguageClient.From(options => options
            .WithInput(responses.Reader.AsStream())
            .WithOutput(requests.Writer.AsStream())
            .OnPublishDiagnostics(p =>
            {
                if (p.Uri.Equals(importer)) notifications.Writer.TryWrite(p);
            }));
        await Task.WhenAll(serverTask, clientTask);
        using var server = await serverTask;
        using var client = await clientTask;

        void Open(DocumentUri uri, string text) => client.TextDocument.DidOpenTextDocument(new DidOpenTextDocumentParams
        {
            TextDocument = new TextDocumentItem { Uri = uri, Text = text, LanguageId = config ? "eraconfig" : "erascript", Version = 1 },
        });
        void Change(string text, int version) => client.TextDocument.DidChangeTextDocument(new DidChangeTextDocumentParams
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = library, Version = version },
            ContentChanges = new Container<TextDocumentContentChangeEvent>(new TextDocumentContentChangeEvent { Text = text }),
        });
        Task<PublishDiagnosticsParams> Next() =>
            notifications.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        File.WriteAllText(FileInProject(sourceFile), valid);
        Open(importer, readerText);
        var initial = await Next();
        Assert.Equal(1, initial.Version);
        Assert.Empty(initial.Diagnostics);

        Open(library, missingKey);
        var missing = await Next();
        Assert.Null(missing.Version);
        Assert.Contains(missing.Diagnostics, d => d.Code?.String == code);

        var previous = Analyze(readerFile);
        Change(valid, 2);
        Assert.Empty((await Next()).Diagnostics);
        if (config) Assert.Same(previous, Analyze(readerFile));
        Change(missingKey, 3);
        Assert.Contains((await Next()).Diagnostics, d => d.Code?.String == code);
        Change(valid, 4);
        Assert.Empty((await Next()).Diagnostics);

        File.WriteAllText(FileInProject(sourceFile), missingKey);
        client.TextDocument.DidCloseTextDocument(new DidCloseTextDocumentParams
        {
            TextDocument = new TextDocumentIdentifier(library),
        });
        Assert.Contains((await Next()).Diagnostics, d => d.Code?.String == code);

        File.WriteAllText(FileInProject(sourceFile), valid);
        client.Workspace.DidChangeWatchedFiles(new DidChangeWatchedFilesParams
        {
            Changes = new Container<FileEvent>(new FileEvent { Uri = library, Type = FileChangeType.Changed }),
        });
        Assert.Empty((await Next()).Diagnostics);

        await client.Shutdown();
        await requests.Writer.CompleteAsync();
        await responses.Writer.CompleteAsync();
    }
}
