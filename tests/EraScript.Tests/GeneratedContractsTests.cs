using EraScript.Attributes;
using EraScript.Ast;
using EraScript.Config;
using EraScript.Workspace;
using EraScript.CodeGen;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Semantics;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Serialization;
using Lua;
using Xunit;

namespace EraScript.Tests;

[EraRegistryGroup("inventory")]
[EraGlobal]
internal static partial class GeneratedHelpers
{
    public static int SumItems(params int[] items) => items.Sum();
    public static string? MaybeLabel(string? label = null) => label;
    public static uint ReadCode(ushort group, uint code) => code + group;
}

[EraRegistryGroup("inventory")]
[EraKojoLibrary]
internal static partial class GeneratedStage
{
    [EraKojoCommand("COUNT_IDS")]
    public static int CountIds(params int[] ids) => ids.Length;
    public static ValueTask<int?> PickAsync(CancellationToken ct, int? id = null) => ValueTask.FromResult(id);
}

[EraSerializable]
internal readonly partial record struct SavePosition(int X, int Y);

[EraSerializable]
internal sealed record GeneratedSnapshot(uint Id)
{
    public required string Label { get; init; }
    public SavePosition Position { get; init; }
    public ushort Group { get; init; }
    public ulong Mask { get; init; }
    public SaveSlotRank? Rank { get; init; }
    public List<SaveSlotRank> Ranks { get; init; } = [];
    public Dictionary<string, List<SaveSlotRank[]>> Groups { get; init; } = [];
}

[EraRegistryGroup("inventory")]
[EraConfig("package", AllowExtends = false)]
internal sealed partial class PackageConfig
{
    [EraRange(1, 50)] public int Price { get; set; }
    [EraRequired, EraLength(2, 4), EraElementRange(1, 30)]
    [EraConfigField(Aliases = ["amounts"], AllowRemoveVerb = true)]
    public List<int> Main { get; } = [];
}

[EraConfig("variant")]
internal sealed partial class VariantConfig
{
    [EraRequired, EraLength(1, 3)] public List<int> Items { get; } = [];
}

[EraRegistry("inventory")]
internal static partial class InventoryRegistry;

[EraRegistryGroup("inventory")]
[EraModule]
internal sealed partial class CounterModule(int start)
{
    public int Read() => start;
}

public sealed class GeneratedContractsTests
{
    [Fact]
    public void VariadicArgumentsAreCheckedAtEveryPosition()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        GeneratedHelpers.RegisterToCatalog(catalog);
        GeneratedStage.RegisterToCatalog(catalog);
        foreach (var name in new[] { "sum_items", "count_ids" })
        {
            var signature = Assert.IsType<FunctionType>(catalog.Globals[name]);
            Assert.Equal(EraType.Int, signature.VariadicElementType);
            var compiler = new EraCompiler(catalog);
            Assert.True(compiler.Compile($"{name}(1, 2, 3)", "ok.ers").Success);
            var failure = compiler.Compile($"{name}(1, true)", "fail.ers");
            Assert.Contains(failure.Diagnostics, d => d.Code == "ERA204");
        }
    }

    [Fact]
    public async Task BindingAndKojoUseTheSameArgumentAndNilHandling()
    {
        using var runtime = new EraRuntime();
        Assert.Null(await GeneratedStage.PickAsync(default));
        GeneratedHelpers.InstallToLua(runtime.State);
        GeneratedStage.InstallToLua(runtime.State);
        var lua = await runtime.State.DoStringAsync("return sum_items(1,2), count_ids(1,2), maybe_label() == nil, pick(nil) == nil");
        Assert.Equal(3, lua[0].Read<int>());
        Assert.Equal(2, lua[1].Read<int>());
        Assert.True(lua[2].Read<bool>());
        Assert.True(lua[3].Read<bool>());
        foreach (var backend in Backends())
        {
            using (backend)
            {
                GeneratedHelpers.InstallToBackend(backend);
                GeneratedStage.InstallToBackend(backend);
                var result = await backend.ExecuteLuaAsync("return sum_items(1,2,3) + count_ids(1,2) + pick(4)", "calls");
                Assert.Equal(12, Convert.ToInt32(result[0]));
                Assert.Equal(uint.MaxValue, Convert.ToUInt32((await backend.ExecuteLuaAsync("return read_code(1,4294967294)", "unsigned"))[0]));
                Assert.True(Convert.ToBoolean((await backend.ExecuteLuaAsync("return maybe_label() == nil", "nullable"))[0]));
            }
        }
    }

    [Fact]
    public void ImmutableSnapshotRoundTripsNestedEnumCollections()
    {
        var original = new GeneratedSnapshot(uint.MaxValue)
        {
            Label = "demo", Group = ushort.MaxValue, Mask = ulong.MaxValue,
            Rank = SaveSlotRank.Gold, Position = new SavePosition(4, -7),
            Ranks = [SaveSlotRank.Gold, SaveSlotRank.Bronze, SaveSlotRank.Gold],
            Groups = new() { ["pack:one"] = [[SaveSlotRank.Bronze, SaveSlotRank.Silver]] },
        };
        foreach (var backend in Backends())
        {
            using (backend)
            {
                var copy = EraSerializer.Deserialize<GeneratedSnapshot>(EraSerializer.Serialize(original, backend), backend);
                Assert.Equal(original.Id, copy.Id);
                Assert.Equal(original.Label, copy.Label);
                Assert.Equal(original.Position, copy.Position);
                Assert.Equal(original.Group, copy.Group);
                Assert.Equal(original.Mask, copy.Mask);
                Assert.Equal(original.Rank, copy.Rank);
                Assert.Equal(original.Ranks, copy.Ranks);
                Assert.Equal(original.Groups["pack:one"][0], copy.Groups["pack:one"][0]);
            }
        }
    }

    [Theory]
    [InlineData("package()", "ERA100")]
    [InlineData("package(\"p\")\n    inherit(\"other\")", "ERA100")]
    [InlineData("package(\"p\")\n    set_price(1)", "ERA222")]
    [InlineData("package(\"p\")\n    set_amounts([1, 4294967297])", "ERA222")]
    [InlineData("package(\"p\")\n    set_amounts(1, 2)\n    set_price(51)", "ERA222")]
    [InlineData("package(\"p\")\n    set_main(4, 33)", "ERA222")]
    [InlineData("package(\"p\")\n    set_main(2, 2, 1)\n    remove_amounts(2)", "ERA222")]
    public void SchemaRulesRejectInvalidKeysAliasesAndValues(string source, string code)
    {
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        PackageConfig.RegisterToCatalog(compiler.Catalog);
        var result = compiler.Compile(source, "bad.erc");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == code && d.Span.FilePath == "bad.erc");
    }

    [Fact]
    public async Task AliasesShareTypesValuesAndCompletions()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        PackageConfig.RegisterToCatalog(catalog);
        using var engine = new EraEngine(new NLuaBackend(), catalog);
        var (result, _) = await engine.LoadConfigAsync("""
            defaults("package")
                set_amounts(7)
            package("p")
                add_main(3)
                add_amounts(4)
                remove_amounts(3)
            """, "aliases.erc");
        var ast = result.Ast!;
        var decl = ast.Declarations.OfType<ConfigDecl>().Single();
        var defaults = ast.Declarations.OfType<DefaultsDecl>().Single().Entries;
        Assert.Empty(EraConfigValidation.Validate(decl, PackageConfig.ConfigDescriptor, defaults));
        Assert.Equal([7, 4], PackageConfig.FromConfigDecl(decl, defaults).Main);
        var tbl = Assert.Single(engine.Configs).Data;
        Assert.Null(engine.Backend.GetTableField(tbl, "amounts"));
        Assert.Equal([7, 4], engine.Backend.ReadArray(engine.Backend.GetTableField(tbl, "main")!).Select(Convert.ToInt32));
        Assert.True(catalog.ConfigDesugarCatalog.TryGetVerbDescriptor("package", "set_amounts", out var verb));
        Assert.Contains("必填", verb.Documentation);
        Assert.StartsWith("set_amounts(", verb.Snippet);
    }

    [Fact]
    public async Task ConstraintsUseFinalInheritedValues()
    {
        var ws = EraWorkspace.Create("constraints");
        VariantConfig.RegisterToCatalog(ws.Compiler.Catalog);
        ws.AddBuildString("data/base.erc", "variant(\"base\")\n    set_items([1,2])");
        ws.AddBuildString("data/ok.erc", "variant(\"ok\")\n    extends(\"base\")\n    add_items(3)");
        ws.AddBuildString("data/bad.erc", "variant(\"bad\")\n    extends(\"base\")\n    add_items(3,4)");
        var build = await ws.BuildAsync();
        Assert.False(build.Success);
        Assert.Equal("data/bad.erc", Assert.Single(build.Diagnostics, d => d.Code == "ERA222").Span.FilePath);
    }

    [Fact]
    public void RegistryProvidesAliasConstraintsAndVariadicSignaturesToHover()
    {
        var workspace = new EraLspWorkspace();
        InventoryRegistry.ConfigureLsp(workspace);
        var features = new EraLspFeatures(workspace);
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        string Hover(string file, string source, LspPosition position)
        {
            var uri = EraLspWorkspace.FilePathToUri(Path.Combine(root, file));
            workspace.OpenDocument(uri, source);
            var document = workspace.AnalyzeDocument(uri)!;
            return features.GetHover(document, position)!.Contents.Value;
        }

        var alias = Hover("sample.erc", "package(\"p\")\n    set_amounts(7, 7)", new LspPosition(1, 7));
        Assert.Contains("set_amounts(", alias);
        Assert.Contains("必填", alias);
        var signature = Hover("sample.ers", "sum_items(1, 2)", new LspPosition(0, 3));
        Assert.Contains("...", signature);
    }

    [Fact]
    public async Task RegistryIsExplicitGroupedAndReusesHostInstances()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        var lsp = new EraLspWorkspace { ConfigureCatalog = VariantConfig.RegisterToCatalog };
        InventoryRegistry.ConfigureLsp(lsp);
        Assert.False(catalog.ConfigDesugarCatalog.IsConfigKind("package"));
        InventoryRegistry.RegisterToCatalog(catalog);
        Assert.Equal(PackageConfig.ConfigDescriptor, Assert.Single(InventoryRegistry.AllDescriptors));
        Assert.False(catalog.ConfigDesugarCatalog.IsConfigKind("variant"));
        Assert.Single(InventoryRegistry.AllLibraries);
        Assert.True(catalog.Globals.ContainsKey("count_ids"));
        var editor = HostTypeCatalog.CreateStandalone();
        lsp.ConfigureCatalog!(editor);
        Assert.True(editor.ConfigDesugarCatalog.IsConfigKind("variant"));
        Assert.True(editor.ConfigDesugarCatalog.IsConfigKind("package"));

        using var vm = new NLuaBackend();
        InventoryRegistry.InstallToBackend(vm, new CounterModule(42));
        var values = await vm.ExecuteLuaAsync("return Counter.read() + sum_items(1,2) + count_ids(1,2)", "registry");
        Assert.Equal(47, Convert.ToInt32(values[0]));
    }

    private static IEnumerable<IEraLuaBackend> Backends()
    {
        yield return new LuaCSharpBackend(LuaTarget.Lua52);
        yield return new NLuaBackend(LuaTarget.Lua54);
        yield return new MoonSharpBackend(LuaTarget.Lua52);
        yield return NuLuaBackend.CreateLua54();
        yield return NuLuaBackend.CreateLuau();
    }
}
