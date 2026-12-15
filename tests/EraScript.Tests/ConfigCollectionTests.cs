using EraScript.Ast;
using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Config;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

[EraConfig("loadout", RegistryName = "Loadouts")]
internal sealed partial class LoadoutConfig
{
    [EraConfigKey] public string Key { get; set; } = "";
    public int Cover { get; set; }
    public uint? Code { get; set; }
    public ushort Group { get; set; }
    [EraConfigField(AllowRemoveVerb = true)] public List<int> Main { get; } = [];
    public int[] Extra { get; set; } = [];
    public List<long> References { get; set; } = [];
    public uint[] Codes { get; set; } = [];
    public List<double> Weights { get; set; } = [];
    public bool[] Enabled { get; set; } = [];
    [EraConfigField(AllowRemoveVerb = true)] public List<string> Tags { get; } = [];
    public Dictionary<string, int> Limits { get; } = [];
}

public sealed class ConfigCollectionTests
{
    private static HostTypeCatalog Catalog()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        LoadoutConfig.RegisterToCatalog(catalog);
        return catalog;
    }

    [Fact]
    public async Task TypedListsKeepOrderAndCopiesAcrossDefaultsHydrationAndLua()
    {
        const string source = """
            defaults("loadout")
                set_main([42, 42, 7, 8])
                set_extra(15)
                set_tags("left", "right", "left")
            loadout("demo")
                add_main(7, 42, 9)
                remove_main(42)
                add_extra([16, 16])
                set_code(4294967295)
                set_group(65535)
                set_codes(4294967295)
                set_references([4294967296, -2])
                set_weights(0.5, 1, -0.5)
                set_enabled(true, false)
                remove_tags("left")
                set_limits({ "core:alpha": 2 })
            """;
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54), Catalog());
        var (result, _) = await engine.LoadConfigAsync(source, "ordered.erc");
        Assert.True(result.Success);
        var declarations = result.Ast!.Declarations;
        var cfg = Assert.Single(declarations.OfType<ConfigDecl>());
        var data = LoadoutConfig.FromConfigDecl(cfg, Assert.Single(declarations.OfType<DefaultsDecl>()).Entries);
        Assert.Equal("demo", data.Key);
        Assert.Equal([7, 8, 7, 9], data.Main);
        Assert.Equal([15, 16, 16], data.Extra);
        Assert.Equal(uint.MaxValue, data.Code);
        Assert.Equal(ushort.MaxValue, data.Group);
        Assert.Equal([uint.MaxValue], data.Codes);
        Assert.Equal([4294967296L, -2L], data.References);
        Assert.Equal([0.5, 1, -0.5], data.Weights);
        Assert.Equal([true, false], data.Enabled);
        Assert.Equal(["right"], data.Tags);
        Assert.Equal(2, data.Limits["core:alpha"]);

        var table = Assert.Single(engine.Configs).Data;
        IReadOnlyList<object?> Values(string key) =>
            engine.Backend.ReadArray(engine.Backend.GetTableField(table, key)!);
        Assert.Equal(data.Main, Values("main").Select(Convert.ToInt32));
        Assert.Equal(data.Extra, Values("extra").Select(Convert.ToInt32));
        Assert.Equal(data.Tags, Values("tags").Cast<string>());
    }

    [Theory]
    [InlineData("set_cover(4294967297)")]
    [InlineData("set_cover(-2147483649)")]
    [InlineData("set_main([1, 4384967402, 2])")]
    [InlineData("add_main(1, false)")]
    [InlineData("set_main([1, null])")]
    [InlineData("remove_main(4294967297)")]
    [InlineData("set_limits({ alpha: null })")]
    [InlineData("set_limits(1)")]
    [InlineData("set_extra(1.5)")]
    [InlineData("set_group(65536)")]
    [InlineData("set_code(-1)")]
    [InlineData("set_codes([4294967296])")]
    [InlineData("set_limits({ alpha: 4294967296 })")]
    public void InvalidLiteralsReportFieldAndSourcePosition(string operation)
    {
        var compiler = new EraCompiler(Catalog());
        foreach (var header in new[] { "loadout(\"demo\")", "defaults(\"loadout\")" })
        {
            var result = compiler.Compile($"{header}\n    {operation}", "packs/sample.erc");
            Assert.False(result.Success);
            var error = Assert.Single(result.Diagnostics, d => d.Code == "ERA222");
            Assert.Equal(2, error.Span.Line);
            Assert.Equal("packs/sample.erc", error.Span.FilePath);
            Assert.Contains(operation[(operation.IndexOf('_') + 1)..operation.IndexOf('(')], error.Message);
        }
    }

    [Fact]
    public void DirectAstReadsNeverTruncateNumbersOrReplaceListsWithPartialData()
    {
        // 单独使用生成的读取器时，宿主可能没有为编译器注册字段描述符。
        var catalog = HostTypeCatalog.CreateStandalone().RegisterConfigKind("loadout");
        var result = new EraCompiler(catalog).Compile("""
            loadout("demo")
                set_cover(4294967297)
                set_main([42, 42])
                set_main([1, 4384967402, 2])
            """, "unchecked.erc");
        Assert.True(result.Success);
        var cfg = Assert.Single(result.Ast!.Declarations.OfType<ConfigDecl>());
        var data = LoadoutConfig.FromConfigDecl(cfg, null);
        Assert.Equal(0, data.Cover);
        Assert.Equal([42, 42], data.Main);
        Assert.False(EraConfigAstReader.TryReadList<int>(cfg.Entries.Last().Value, EraConfigAstReader.TryReadInt, out var items));
        Assert.Empty(items);
    }

    [Fact]
    public async Task RemovalMatchesIntegralFloatsWithoutLosingWideIntegerPrecision()
    {
        var catalog = HostTypeCatalog.CreateStandalone().RegisterConfigKind("bundle");
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54), catalog);
        await engine.LoadConfigAsync("""
            bundle("demo")
                set_ids(1, 1.0, 9007199254740992, 9007199254740993, -1, false, true)
                remove_ids(1.0, 9007199254740992, false)
            """, "numeric.erc");
        var field = engine.Backend.GetTableField(Assert.Single(engine.Configs).Data, "ids");
        var values = engine.Backend.ReadArray(field!);
        Assert.Equal(3, values.Count);
        Assert.Equal(9007199254740993, Convert.ToInt64(values[0]));
        Assert.Equal(-1, Convert.ToInt32(values[1]));
        Assert.Equal(true, values[2]);
    }

    [Fact]
    public void CollectionMetadataDrivesLspAndSingleArgumentShape()
    {
        var descriptor = LoadoutConfig.ConfigDescriptor;
        Assert.True(descriptor.Fields["main"].IsArray);
        Assert.Equal(EraType.Int, descriptor.Fields["main"].ValueType);
        foreach (var name in new[] { "set_main", "add_main", "remove_main" })
        {
            var verb = Assert.Single(descriptor.Verbs, x => x.Name == name);
            Assert.DoesNotContain("\"", verb.Snippet);
        }

        var ws = new EraLspWorkspace { ConfigureCatalog = LoadoutConfig.RegisterToCatalog };
        string uri = EraLspWorkspace.FilePathToUri(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "sample.erc"));
        ws.OpenDocument(uri, "loadout(\"demo\")\n    add_main(7)");
        var doc = ws.AnalyzeDocument(uri)!;
        var hover = new EraLspFeatures(ws).GetHover(doc, new LspPosition(1, 6));
        Assert.Contains("add_main(...main: int)", hover!.Contents.Value);
    }

    [Fact]
    public async Task SingleFileLoaderResolvesForwardBasesWithinKindWithoutChangingTheAst()
    {
        var catalog = HostTypeCatalog.CreateStandalone().RegisterConfigKind("bundle", "preset");
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54), catalog);
        var (result, _) = await engine.LoadConfigAsync("""
            defaults("bundle")
                set_entries(["default"])
            bundle("child")
                extends("mid")
                add_entries("tail")
                set_title("child")
            bundle("mid")
                extends("base")
                add_entries("middle")
            preset("base")
                set_entries(["unrelated"])
            bundle("base")
                set_title("base")
                add_entries("head", "head")
                set_limits({ "core:alpha": 2 })
            """, "bundle.erc");
        Assert.True(result.Success);
        var child = Assert.Single(engine.Configs, x => x.Key == "child");
        object Field(string key) => engine.Backend.GetTableField(child.Data, key)!;
        Assert.Equal("child", Field("title"));
        Assert.Equal(["default", "head", "head", "middle", "tail"], engine.Backend.ReadArray(Field("entries")).Cast<string>());
        Assert.Equal(2, Convert.ToInt32(engine.Backend.GetTableField(Field("limits"), "core:alpha")));
        Assert.Equal("extends", result.Ast!.Declarations.OfType<ConfigDecl>().First().Entries[0].Key);
    }

    [Fact]
    public async Task WorkspaceResolvesExternalParentsAndKeepsDeclaredTypesForEmptyLists()
    {
        const string child = """
            loadout("child")
                extends("base")
                set_extra([])
            """;
        const string parent = """
            loadout("base")
                set_main(7, 7)
                set_weights(1, 2)
            """;
        var ws = EraWorkspace.Create("typed_lists");
        LoadoutConfig.RegisterToCatalog(ws.Compiler.Catalog);
        Assert.True(ws.Compiler.Compile(child, "data/child.erc").Success);
        ws.AddBuildString("data/child.erc", child);
        ws.AddBuildString("data/parent.erc", parent);
        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        var registry = Assert.IsType<HostObjectType>(ws.Compiler.Catalog.Globals["Loadouts"]);
        var fields = Assert.IsType<ObjectShapeType>(registry.Members["child"]).Fields;
        Assert.Equal(new ArrayType(EraType.Int), fields["main"]);
        Assert.Equal(new ArrayType(EraType.Int), fields["extra"]);
        Assert.Equal(new ArrayType(EraType.Float), fields["weights"]);
    }

    [Fact]
    public void SingleFileCycleIsReportedBeforeLuaEmission()
    {
        var result = new EraCompiler(Catalog()).Compile("""
            loadout("a")
                extends("b")
            loadout("b")
                extends("a")
            """, "cycle.erc");
        Assert.False(result.Success);
        Assert.Empty(result.LuaCode);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA229" && d.Span.FilePath == "cycle.erc");
    }

    [Theory]
    [InlineData("9223372036854775808")]
    [InlineData("0x")]
    [InlineData("0x10000000000000000")]
    public void MalformedOrOversizedIntegersReportDiagnosticsInsteadOfThrowing(string literal)
    {
        var result = new EraCompiler(Catalog()).Compile($"loadout(\"demo\")\n    set_cover({literal})", "numbers.erc");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA005" && d.Span.Line == 2);
    }

    [Fact]
    public async Task NameOnlySchemaPromotesSingleValuesOnListEdits()
    {
        var catalog = HostTypeCatalog.CreateStandalone().RegisterConfigKind("bundle");
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54), catalog);
        await engine.LoadConfigAsync("""
            bundle("demo")
                set_name("Sample")
                set_entries("core:one")
                add_entries("core:one", "core:two")
                set_ids(100)
                add_ids(200, 200)
                remove_ids(100)
            """, "bundle.erc");
        var table = Assert.Single(engine.Configs).Data;
        object Field(string key) => engine.Backend.GetTableField(table, key)!;
        Assert.Equal("Sample", Field("name"));
        Assert.Equal(["core:one", "core:one", "core:two"], engine.Backend.ReadArray(Field("entries")).Cast<string>());
        Assert.Equal([200, 200], engine.Backend.ReadArray(Field("ids")).Select(Convert.ToInt32));
    }
}
