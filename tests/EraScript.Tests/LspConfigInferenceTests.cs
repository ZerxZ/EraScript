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
