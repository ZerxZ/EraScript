using EraScript.Ast;
using EraScript.Config;
using EraScript.Lsp.Services;
using Xunit;

namespace EraScript.Tests;

public sealed class LspConfigInferenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EraLspConfig-");
    private readonly EraLspWorkspace _workspace = new();
    private readonly EraLspFeatures _features;

    public LspConfigInferenceTests()
    {
        _workspace.SetWorkspaceRoots([_root.FullName]);
        _features = new(_workspace);
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void EditingAConfigReusesOtherFilesButRefreshesThePublishedIndex()
    {
        string first = Path.Combine(_root.FullName, "a.erc");
        string second = Path.Combine(_root.FullName, "z.erc");
        File.WriteAllText(first, "item(\"coffee\")\n    set_name(\"original\")");
        File.WriteAllText(second, "item(\"tea\")");
        _workspace.SetWorkspaceRoots([_root.FullName]);
        _workspace.OpenDocument(second, "item(\"tea\")");
        var old = _workspace.Items;
        var ast = _workspace.GetParsedAst(first);
        Assert.NotNull(ast);

        _workspace.UpdateDocument(second, "item(\"coffee\")\n    set_name(\"override\")");
        Assert.Same(ast, _workspace.GetParsedAst(first));
        Assert.Equal("override", Assert.Single(_workspace.Items).Value.DisplayName);
        Assert.Equal("original", old["coffee"].DisplayName);
        Assert.True(old.ContainsKey("tea"));

        _workspace.UpdateDocument(second, "");
        Assert.Same(old["coffee"], Assert.Single(_workspace.Items).Value);
        _workspace.CloseDocument(second);
        Assert.True(_workspace.Items.ContainsKey("tea"));
    }

    [Fact]
    public void FirstOpenAndValueEditsPreserveOrderShadowingAndPriorSnapshots()
    {
        string first = Path.Combine(_root.FullName, "a.erc");
        string last = Path.Combine(_root.FullName, "z.erc");
        File.WriteAllText(first, "item(\"tea\")\n    set_name(\"base\")");
        File.WriteAllText(last, "item(\"coffee\")\nitem(\"tea\")\n    set_name(\"override\")");
        _workspace.SetWorkspaceRoots([_root.FullName]);
        var old = _workspace.Items;
        var tree = _workspace.GetParsedAst(last);
        Assert.NotNull(tree);
        _workspace.OpenDocument(first, "item(\"tea\")\n    set_name(\"hidden\")");
        Assert.Same(tree, _workspace.GetParsedAst(last));
        Assert.Same(old["tea"], _workspace.Items["tea"]);

        _workspace.OpenDocument(last, "item(\"coffee\")\nitem(\"tea\")\n    set_name(\"edited\")");
        var edited = _workspace.Items;
        Assert.Equal(["tea", "coffee"], edited.Keys);
        Assert.Equal(["tea", "coffee"], edited.Values.Select(info => info.Key));
        Assert.Equal("edited", edited["tea"].DisplayName);
        Assert.Equal("override", old["tea"].DisplayName);
        _workspace.UpdateDocument(last, "item(\"coffee\")");
        Assert.Equal("hidden", _workspace.Items["tea"].DisplayName);
        Assert.Equal("edited", edited["tea"].DisplayName);
        _workspace.CloseDocument(last);
        Assert.Equal("override", _workspace.Items["tea"].DisplayName);
    }

    [Fact]
    public void NewlyDiscoveredSchemaOnFirstOpenReindexesSiblingsOnlyInItsScope()
    {
        string root = _root.FullName;
        var sub = _root.CreateSubdirectory("nested").FullName;
        const string text = "bundle_test(\"id\")\n    set_cover(\"invalid\")";
        string first = Path.Combine(sub, "a.erc");
        string second = Path.Combine(sub, "b.erc");
        string outside = Path.Combine(root, "outer.erc");
        foreach (var file in new[] { first, second, outside }) File.WriteAllText(file, text);
        _workspace.SetWorkspaceRoots([root]);
        Assert.Empty(_features.GetDiagnostics(_workspace.AnalyzeDocument(second)!));
        File.WriteAllText(Path.Combine(sub, EraConfigSchema.FileName),
            EraConfigSchema.Export([BundleTestConfig.ConfigDescriptor]));
        _workspace.OpenDocument(first, text);
        Assert.Contains(_features.GetDiagnostics(_workspace.AnalyzeDocument(second)!), d => d.Code == "ERA222");
        Assert.Empty(_features.GetDiagnostics(_workspace.AnalyzeDocument(outside)!));
    }

    [Fact]
    public void UnrelatedConfigEditsKeepAnalysesUntilTheSchemaChanges()
    {
        var schema = Path.Combine(_root.FullName, EraConfigSchema.FileName);
        var item = Path.Combine(_root.FullName, "items.erc");
        var bundle = Path.Combine(_root.FullName, "shop.erc");
        _workspace.OpenDocument(bundle, "bundle_test(\"start\")\n    set_cover(\"invalid\")");
        _workspace.OpenDocument(item, "item(\"tea\")");
        var first = _workspace.AnalyzeDocument(bundle)!;
        Assert.Empty(_features.GetDiagnostics(first));
        _workspace.UpdateDocument(item, "item(\"coffee\")");
        Assert.Same(first, _workspace.AnalyzeDocument(bundle));
        File.WriteAllText(schema, EraConfigSchema.Export([BundleTestConfig.ConfigDescriptor]));
        _workspace.OnFileChangedOnDisk(schema);
        Assert.NotSame(first.CompileResult.Ast, _workspace.GetParsedAst(bundle));
        Assert.Contains(_features.GetDiagnostics(_workspace.AnalyzeDocument(bundle)!), d => d.Code == "ERA222");
    }

    [Fact]
    public void ConfigValueEditRechecksIncludesButPreservesUnrelatedScriptsAndModuleExports()
    {
        var item = Open("items.erc", "item(\"tea\")\n    set_price(3)");
        var reader = Open("menu.erc", "includes(\"items.erc\")\nitem(\"coffee\")");
        var script = Open("total.ers", "export const total = 42");
        var story = Open("story.erk", "@KOJO opening\n    > Welcome");
        var exports = _workspace.GetModuleExportsForPath(script.FilePath);
        Assert.NotNull(exports);
        var before = _workspace.AnalyzeDocument(reader.Uri);
        var previousItem = _workspace.AnalyzeDocument(item.Uri);

        _workspace.UpdateDocument(item.Uri, "item(\"tea\")\n    set_price(4)");
        Assert.NotSame(previousItem, _workspace.AnalyzeDocument(item.Uri));
        Assert.NotSame(before, _workspace.AnalyzeDocument(reader.Uri));
        Assert.Same(script, _workspace.AnalyzeDocument(script.Uri));
        Assert.Same(story, _workspace.AnalyzeDocument(story.Uri));
        Assert.Same(exports, _workspace.GetModuleExportsForPath(script.FilePath));
    }

    [Fact]
    public void GlobalSymbolsAppearAndDisappearEvenWhenThePreviousDeclarationIsReplacedByAnItem()
    {
        var data = Open("data.erc", "item(\"tea\")");
        var script = Open("name.ers", "export const person = guest");
        Assert.False(script.Catalog.Globals.ContainsKey("guest"));
        _workspace.UpdateDocument(data.Uri, "chara(\"guest\")");
        var withGuest = _workspace.AnalyzeDocument(script.Uri)!;
        Assert.True(withGuest.Catalog.Globals.ContainsKey("guest"));
        Assert.False(script.Catalog.Globals.ContainsKey("guest"));
        _workspace.UpdateDocument(data.Uri, "item(\"coffee\")");
        Assert.False(_workspace.AnalyzeDocument(script.Uri)!.Catalog.Globals.ContainsKey("guest"));
        Assert.True(withGuest.Catalog.Globals.ContainsKey("guest"));
    }

    [Fact]
    public void ShadowedCharactersKeepTheCatalogUntilTheOverrideIsRemoved()
    {
        var first = Open("a.erc", "chara(\"guest\")\n    set_name(\"first\")");
        var last = Open("z.erc", "chara(\"guest\")\n    set_name(\"last\")");
        var script = Open("reader.ers", "export const person = guest");
        _workspace.UpdateDocument(first.Uri, "chara(\"guest\")\n    set_name(\"updated\")");
        Assert.Same(script, _workspace.AnalyzeDocument(script.Uri));
        Assert.Equal("last", _workspace.Characters["guest"].DisplayName);

        _workspace.UpdateDocument(last.Uri, "talent(\"barista\")");
        var updated = _workspace.AnalyzeDocument(script.Uri)!;
        Assert.Equal("updated", _workspace.Characters["guest"].DisplayName);
        Assert.Contains("barista", updated.Catalog.TalentKeys);
        _workspace.UpdateDocument(last.Uri, "");
        Assert.DoesNotContain("barista", _workspace.AnalyzeDocument(script.Uri)!.Catalog.TalentKeys);
    }

    [Fact]
    public void HostSchemaProvidesTypedHoverCompletionSignaturesAndLiteralChecks()
    {
        string path = Path.Combine(_root.FullName, EraConfigSchema.FileName);
        File.WriteAllText(path, EraConfigSchema.Export([BundleTestConfig.ConfigDescriptor]));
        var doc = Open("project/data/shop.erc", """
            bundle_test("intro")
                set_cover(42)
                set_size(5)
                set_cards([1, 2])
                set_serial(9000000000)
            """);
        Assert.Empty(_features.GetDiagnostics(doc));
        var hover = _features.GetHover(doc, new(1, 7))!.Contents.Value;
        Assert.Contains("cover: int", hover);
        Assert.Contains("封面编号", hover);
        var help = _features.GetSignatureHelp(doc, new(1, 14))!;
        Assert.Contains("cover: int", help.Signatures.Single().Label);
        var choices = _features.GetCompletions(doc, new(1, 4)).Items;
        Assert.Contains(choices, i => i.Label == "set_cover" && i.InsertText == "set_cover(${1:0})");
        Assert.Contains(choices, i => i.Label == "add_cards");
        Assert.DoesNotContain(choices, i => i.Label == "set_talent");

        var bad = Open("project/data/shop.erc", """
            bundle_test("intro")
                set_cover("wrong")
                set_size(20)
                set_cards([1, "wrong"])
            """);
        Assert.Equal([1, 2, 3], _features.GetDiagnostics(bad).Where(d => d.Code == "ERA222")
            .Select(d => d.Range.Start.Line).Order());
        var unknown = Open("typo.erc", "bundel_test(\"intro\")\n    set_cover(1)");
        Assert.Contains(_features.GetDiagnostics(unknown), d => d.Code == "ERA217");
    }

    [Fact]
    public void NearestSchemaTracksUnsavedAndDiskChangesAndHonorsExplicitCatalog()
    {
        string json = EraConfigSchema.Export([BundleTestConfig.ConfigDescriptor]);
        var root = Path.Combine(_root.FullName, EraConfigSchema.FileName);
        var nested = Path.Combine(_root.FullName, "nested", EraConfigSchema.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.WriteAllText(root, json);
        const string text = "bundle_test(\"id\")\n    set_cover(42)";
        string first = Open("first.erc", text).Uri;
        string second = Open("nested/second.erc", text).Uri;
        string Hover(string uri) => _features.GetHover(_workspace.AnalyzeDocument(uri)!, new(1, 6))!.Contents.Value;
        Assert.Contains("cover: int", Hover(second));
        _workspace.OpenDocument(nested, "{");
        Assert.Contains("value: any", Hover(second));
        Assert.Contains("cover: int", Hover(first));
        _workspace.UpdateDocument(nested, json.Replace("封面编号", "独立项目"));
        Assert.Contains("独立项目", Hover(second));
        _workspace.CloseDocument(nested);
        Assert.Contains("封面编号", Hover(second));
        File.Delete(root);
        _workspace.OnFileChangedOnDisk(root);
        Assert.Contains("value: any", Hover(first));
        File.WriteAllText(root, json);
        _workspace.OnFileChangedOnDisk(root);
        Assert.Contains("cover: int", Hover(first));
        _workspace.ConfigureCatalog = c => c.RegisterConfigKind("bundle_test");
        Assert.Contains("value: any", Hover(first));
    }

    private AnalyzedDocument Open(string name, string text)
    {
        var uri = EraLspWorkspace.FilePathToUri(Path.Combine(_root.FullName, name));
        _workspace.OpenDocument(uri, text);
        return _workspace.AnalyzeDocument(uri)!;
    }

    [Fact]
    public void StandaloneEditorRecognizesIndentedBlocksWithoutMakingThemActorsOrCompilerKinds()
    {
        const string source = """
            activity("shiori")
                set_title("热可可")
                set_scene("shiori")
                set_dp_change(-80)
            card("c90000302")
                set_id(90000302)
                set_effects(["{requirement}{resolution}"])
            """;
        var doc = Open("custom.erc", source);
        Assert.Empty(_features.GetDiagnostics(doc));
        var configs = doc.CompileResult.Ast!.Declarations.Cast<ConfigDecl>().ToList();
        Assert.Equal(["activity", "card"], configs.Select(c => c.Kind));
        Assert.Equal(["title", "scene", "dp_change"], configs[0].Entries.Select(e => e.Key));
        Assert.Contains("activity", _features.GetHover(doc, new(0, 3))!.Contents.Value);
        Assert.DoesNotContain("shiori", _workspace.Characters.Keys);
        Assert.Contains(new EraCompiler().Compile(source, "custom.erc").Diagnostics, d => d.Code == "ERA217");
    }

    [Fact]
    public void InferenceIsFileLocalAndTracksOpenBuffersAndHostRegistration()
    {
        const string header = "merchandise(latte)";
        const string body = "\n    add_tags(\"cafe\")";
        var original = Open("items.erc", header + body);
        Assert.Empty(_features.GetDiagnostics(original));
        var other = Open("other.erc", header);
        Assert.Contains(_features.GetDiagnostics(other), d => d.Code == "ERA217");
        _workspace.UpdateDocument(original.Uri, header);
        Assert.Contains(_features.GetDiagnostics(_workspace.AnalyzeDocument(original.Uri)!), d => d.Code == "ERA217");
        _workspace.UpdateDocument(original.Uri, header + body);
        Assert.Empty(_features.GetDiagnostics(_workspace.AnalyzeDocument(original.Uri)!));

        _workspace.ConfigureCatalog = RecipeTestConfig.RegisterToCatalog;
        Assert.Contains(_features.GetDiagnostics(_workspace.AnalyzeDocument(original.Uri)!), d => d.Code == "ERA217");
        _workspace.ConfigureCatalog = c => c.RegisterConfigKind("merchandise");
        Assert.Empty(_features.GetDiagnostics(_workspace.AnalyzeDocument(other.Uri)!));
    }

    [Theory]
    [InlineData("run()")]
    [InlineData("run(42)\n    set_title(\"x\")")]
    [InlineData("run(\"x\")\nset_title(\"x\")")]
    [InlineData("run(\"x\")\n    unrelated()")]
    [InlineData("toast(\"x\")\n    set_title(\"x\")")]
    [InlineData("mod(\"name\")\n    set_title(\"x\")")]
    [InlineData("run(\"x\")\n    // set_title(\"x\")")]
    [InlineData("run(\"x\")\n    set_title(\"x\")\nrun_now()")]
    [InlineData("activity(\"abc\")\n    set_title(\"x\")\nfunction execute() {}")]
    public void TopLevelRuntimeStatementsAreStillRejected(string source)
    {
        var doc = Open("bad.erc", source);
        Assert.Contains(_features.GetDiagnostics(doc), d => d.Code == "ERA217");
    }

    [Fact]
    public void InferredBlocksPreserveFieldDiagnosticsAndNavigationAcrossFiles()
    {
        var source = Open("base.erc", "goods(\"tea\")\n    set_title(\"Tea\")");
        var child = Open("child.erc", "goods(\"latte\")\n    set_title(\"Latte\")\n    extends(\"tea\")");
        Assert.Equal(source.Uri, _features.GetDefinition(child, new(2, 14))!.Uri);
        var broken = Open("broken.erc", "goods(\"bad\")\n    set_title()");
        Assert.Contains(_features.GetDiagnostics(broken), d => d.Code == "ERA100" && d.Range.Start.Line == 1);
        Assert.DoesNotContain(_features.GetDiagnostics(broken), d => d.Code == "ERA217");
    }

    [Theory]
    [InlineData("content.erc", "activity(\"shiori\")\n    set_x(1)")]
    [InlineData("content.erc", "chara(\"really_long_name\")\n    set_name(\"a\")")]
    [InlineData("content.erc", "set_description(\"This is a very long default value\")")]
    [InlineData("page.erk", "@TEXT greeting: Hello\n@KOJO start\n    Hello")]
    public void OutlineContainsEverySelection(string file, string source)
    {
        var symbols = _features.GetDocumentSymbols(Open(file, source));
        Assert.NotEmpty(symbols);
        foreach (var symbol in symbols)
        {
            Assert.Equal(symbol.Range.Start.Line, symbol.SelectionRange.Start.Line);
            Assert.Equal(symbol.Range.End.Line, symbol.SelectionRange.End.Line);
            Assert.True(symbol.SelectionRange.Start.Character >= symbol.Range.Start.Character);
            Assert.True(symbol.SelectionRange.End.Character <= symbol.Range.End.Character);
        }
    }
}
