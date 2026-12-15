using System.Text.Json;
using EraScript.Attributes;
using EraScript.Config;
using EraScript.Semantics;
using Xunit;

namespace EraScript.Tests;

[EraConfig("bundle_test", Description = "试用包")]
internal sealed partial class BundleTestConfig
{
    [EraConfigField(Description = "封面编号")]
    public int Cover { get; set; }
    [EraRange(1, 15)]
    public int Size { get; set; }
    [EraLength(1, 5), EraElementRange(1, 100)]
    public List<int> Cards { get; } = [];
    public long Serial { get; set; }
}

public sealed class ConfigSchemaTests
{
    [Fact]
    public void GeneratedCatalogRoundTripsThroughDataOnlyJson()
    {
        EraConfigKindDescriptor[] original =
            [ShipmentConfig.ConfigDescriptor, DepotConfig.ConfigDescriptor, BundleTestConfig.ConfigDescriptor];
        string json = EraConfigSchema.Export(original);
        var restored = EraConfigSchema.Parse(json);
        Assert.Equal(json, EraConfigSchema.Export(restored));
        Assert.Equal(EraConfigDocumentation.ToJson(original), EraConfigDocumentation.ToJson(restored));
        var catalog = HostTypeCatalog.CreateDefault();
        foreach (var descriptor in restored) catalog.RegisterConfigDescriptor(descriptor);
        Assert.Equal("depot", catalog.CustomConfigKindAliases["仓库"]);
        var shipment = restored.Single(d => d.Kind == "shipment");
        Assert.Equal(["start", "finish"], shipment.CompositeVerbs["set_trip"].TargetFields);
        Assert.Equal("add_cargoes", shipment.MapEntryVerbs["set_cargo"].TargetCollection);
        var bundle = restored.Single(d => d.Kind == "bundle_test");
        Assert.Equal(EraType.Int, bundle.Verbs.Single(v => v.Name == "add_cards").Signature.VariadicElementType);
        Assert.Equal((1L, 15L), bundle.Fields["size"].Range);
        Assert.Equal((1, 5), bundle.Fields["cards"].Length);
    }

    [Fact]
    public void UnsupportedOrMalformedDataCannotSupplyBindings()
    {
        string schema = EraConfigSchema.Export([BundleTestConfig.ConfigDescriptor]);
        Assert.Throws<JsonException>(() => EraConfigSchema.Parse("""{"version":42,"blocks":[]}"""));
        Assert.Throws<JsonException>(() => EraConfigSchema.Parse(schema.Replace("bundle_test", "chara")));
        Assert.Throws<JsonException>(() => EraConfigSchema.Parse(schema.Replace("TryReadInt", "UnknownReader")));
        Assert.Throws<JsonException>(() => EraConfigSchema.Parse("""{"version":1,"blocks":[{}]}"""));
    }
}
