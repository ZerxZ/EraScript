using System.Text.Json;
using EraScript.Attributes;
using EraScript.Cli;
using EraScript.Config;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Semantics;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

[EraConfig("depot", Aliases = ["仓库"])]
internal sealed partial class DepotConfig
{
    public string Name { get; set; } = "";
}

[EraConfig("shipment")]
[EraConfigCompositeVerb("set_trip", "start", "finish", SymbolicArgs = true)]
internal sealed partial class ShipmentConfig
{
    [EraConfigField(Symbolic = true, Aliases = ["origin"])]
    [EraReference("仓库")]
    public string? Start { get; set; }

    [EraConfigField(Symbolic = true), EraReference("depot")]
    public string? Finish { get; set; }

    [EraConfigField(Symbolic = true, AllowRemoveVerb = true, Aliases = ["via"])]
    [EraReference("depot")]
    public List<string> Stops { get; } = [];

    [EraReference("depot", MapKey = true), EraReference("item")]
    [EraConfigMapVerb("set_cargo", SymbolicValue = true)]
    public Dictionary<string, string> Cargoes { get; } = [];

    [EraConfigField(Symbolic = true, Aliases = ["speed"])]
    [EraAllowedValues("slow", "fast", IgnoreCase = true)]
    public string? Mode { get; set; }

    [EraAllowedValues("small", "large")]
    public List<string> Sizes { get; } = [];

    [EraAllowedValues("dry", "cold")]
    public Dictionary<string, string> Storage { get; } = [];

    public string? Name { get; set; }
    public List<string> Connections { get; } = [];
}

public sealed class ConfigRuleTests
{
    private static void Configure(HostTypeCatalog catalog)
    {
        DepotConfig.RegisterToCatalog(catalog);
        ShipmentConfig.RegisterToCatalog(catalog);
    }

    private static EraWorkspace Workspace()
    {
        var ws = EraWorkspace.Create("transport");
        Configure(ws.Compiler.Catalog);
        return ws;
    }

    [Fact]
    public async Task ReferencesUseFinalValuesAfterDefaultsInheritanceAndRemoval()
    {
        var ws = Workspace()
            .AddBuildString("data/_defaults.erc", """
                defaults("shipment")
                    add_via(discard, north)
                    set_origin(discard)
                """)
            .AddBuildString("data/orders.erc", """
                shipment(order)
                    extends(base)
                    remove_via(discard)
                    set_cargo(north, box)
                    set_connections("different_domain")
                shipment(base)
                    remove_stops(discard)
                    set_trip(north, south)
                    set_speed(FAST)
                """)
            .AddBuildString("data/targets.erc", "仓库(north)\ndepot(south)\nitem(box)\nlocation(town)");
        var result = await ws.BuildAsync();
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public async Task MissingReferencesPointAtIndividualKeysAndReportInheritedUsesOnce()
    {
        var ws = Workspace()
            .AddBuildString("data/_defaults.erc", "defaults(shipment)\n    set_origin(missing)")
            .AddBuildString("data/orders.erc", """
                shipment(order)
                    add_via("unknown", north)
                    set_cargo(wrong, broken)
                shipment(second)
                    set_cargoes({ "bad": "box" })
                """)
            .AddBuildString("data/targets.erc", "depot(north)\nitem(box)");
        var result = await ws.BuildAsync();
        var errors = result.Diagnostics.Where(d => d.Code == "ERA229").ToArray();
        Assert.Equal(5, errors.Length);
        Assert.Single(errors, d => d.Span.FilePath == "data/_defaults.erc" && d.Span.Line == 2);
        Assert.Contains(errors, d => d.Span is { Line: 3, Column: 15, Length: 5 } && d.Message.Contains("depot"));
        Assert.Contains(errors, d => d.Span is { Line: 3, Column: 22, Length: 6 } && d.Message.Contains("item"));
        Assert.Contains(errors, d => d.Span is { Line: 5, Length: 5 } && d.Message.Contains("bad"));
    }

    [Fact]
    public async Task EmptyCatalogIsStrictUnlessTheFieldExplicitlyAllowsPartialData()
    {
        var result = await Workspace().AddBuildString("partial.erc", """
            shipment(order)
                set_finish(absent)
            chara(guide)
                set_schedule_slot(morning, absent)
            """).CheckAsync();
        Assert.Equal(1, result.DiagnosticsByCode.GetValueOrDefault("ERA229"));
        var partial = await Workspace().AddBuildString("only.erc", "chara(guide)\n    set_schedule_slot(morning, absent)").CheckAsync();
        Assert.True(partial.Success, partial.FormatSummary());
    }

    [Fact]
    public void AllowedValuesCheckAliasesElementsAndMapValuesAfterMerging()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        Configure(catalog);
        var result = new EraCompiler(catalog).Compile("""
            shipment(order)
                set_speed(FAST)
                set_sizes("small", "Small")
                set_storage({ ice: "hot" })
            shipment(second)
                set_mode(unknown)
            """, "choices.erc");
        Assert.Equal([3, 4, 6], result.Diagnostics.Where(d => d.Code == "ERA222").Select(d => d.Span.Line).Order());
        Assert.Contains("slow,fast", ShipmentConfig.ConfigDescriptor.Verbs.Single(v => v.Name == "set_speed").Snippet);
    }

    [Fact]
    public void IndexedReferencesUseTheDeclaredKindAndPreserveQuotes()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var ws = new EraLspWorkspace { ConfigureCatalog = Configure };
        var features = new EraLspFeatures(ws);
        AnalyzedDocument Open(string name, string content)
        {
            string uri = EraLspWorkspace.FilePathToUri(Path.Combine(root, name));
            ws.OpenDocument(uri, content);
            return ws.AnalyzeDocument(uri)!;
        }

        var target = Open("depot.erc", "depot(north)\n    set_name(\"北仓\")");
        var item = Open("other.erc", "item(north)");
        var order = Open("shipment.erc", """
            shipment(order)
                set_origin(north)
                set_cargo("north", north)
                set_cargoes({ north: "north" })
                set_name("north")
                set_finish(missing)
            """);
        Assert.Equal(target.Uri, features.GetDefinition(order, new(2, 17))?.Uri);
        Assert.Equal(item.Uri, features.GetDefinition(order, new(2, 24))?.Uri);
        var edits = features.RenameSymbol(order, new(1, 17), "west")!.Changes;
        Assert.Single(edits[target.Uri]);
        Assert.Equal(3, edits[order.Uri].Count);
        Assert.Contains(edits[order.Uri], e => e.Range == new LspRange(new(2, 15), new(2, 20)));
        Assert.DoesNotContain(item.Uri, edits.Keys);
        Assert.Equal(5, Assert.Single(features.GetDiagnostics(order), d => d.Code == "ERA229").Range.Start.Line);
        Open("more.erc", "depot(missing)");
        Assert.DoesNotContain(features.GetDiagnostics(ws.AnalyzeDocument(order.Uri)!), d => d.Code == "ERA229");

        const string objectValue = "set_cargoes({ north: ";
        var objectEdit = Open("object.erc", "shipment(edit)\n" + objectValue);
        var candidate = Assert.Single(features.GetCompletions(objectEdit, new(1, objectValue.Length)).Items);
        Assert.Equal("\"north\"", candidate.InsertText);
        var itemEdits = features.RenameSymbol(order, new(2, 24), "box")!.Changes;
        Assert.Equal(2, itemEdits[order.Uri].Count);
        Assert.DoesNotContain(target.Uri, itemEdits.Keys);

        string[] labels = ["set_origin(", "add_via(north, ", "set_trip(north, ", "set_cargo(", "set_cargo(north, ", "set_speed("];
        foreach (var prefix in labels)
        {
            var doc = Open("edit.erc", "shipment(edit)\n" + prefix);
            var choices = features.GetCompletions(doc, new(1, prefix.Length)).Items;
            if (prefix == "set_speed(") Assert.Equal(["slow", "fast"], choices.Select(i => i.Label));
            else if (prefix == "set_cargo(north, ") Assert.Equal("north", Assert.Single(choices).Label);
            else Assert.Contains(choices, i => i.Label == "north" && i.Detail == "北仓");
        }
    }

    [Fact]
    public void ExportUsesOneCanonicalFieldPerAliasAndIncludesMapTargets()
    {
        var blocks = new[] { ShipmentConfig.ConfigDescriptor, DepotConfig.ConfigDescriptor };
        string json = EraConfigDocumentation.ToJson(blocks);
        Assert.Equal(json, EraConfigDocumentation.ToJson(blocks.Reverse()));
        using var parsed = JsonDocument.Parse(json);
        var fields = parsed.RootElement[1].GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.False(fields.ContainsKey("origin"));
        Assert.Equal("origin", fields["start"].GetProperty("aliases")[0].GetString());
        Assert.Equal("depot", fields["cargoes"].GetProperty("keyReference").GetProperty("kind").GetString());
        Assert.Equal("item", fields["cargoes"].GetProperty("valueReference").GetProperty("kind").GetString());
        var markdown = EraConfigDocumentation.ToMarkdown(blocks);
        Assert.Contains("Map<string, string>", markdown);
        Assert.Contains("set_cargoes(cargoes: Map<string, string>)", markdown);
        Assert.Contains("add_via(...stops: string)", markdown);
        Assert.Contains("set_trip(start: string, finish: string)", markdown);
        Assert.Contains("set_file_tags(...tag: string)", markdown);
        Assert.Contains("set_event_tags(...tag: string)", markdown);
        Assert.Contains("映射键引用 depot", markdown);
    }

    [Fact]
    public async Task SchemaCommandFiltersKindsAndRejectsBadArguments()
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(0, await EraCliRunner.RunAsync(["schema", "mod", "--json"], output, errors));
        using var document = JsonDocument.Parse(output.ToString());
        var mod = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("mod", mod.GetProperty("kind").GetString());
        Assert.Contains(mod.GetProperty("fileVerbs").EnumerateArray(), v => v.GetProperty("name").GetString() == "set_file_tags");
        Assert.Contains(mod.GetProperty("verbs").EnumerateArray(), v => v.GetProperty("name").GetString() == "set_event_tags");
        Assert.DoesNotContain(mod.GetProperty("fields").EnumerateArray(), f => f.GetProperty("name").GetString() == "event_tags");
        Assert.Equal(1, await EraCliRunner.RunAsync(["schema", "unknown"], output, errors));
        Assert.Equal(1, await EraCliRunner.RunAsync(["schema", "--out"], output, errors));
    }
}
