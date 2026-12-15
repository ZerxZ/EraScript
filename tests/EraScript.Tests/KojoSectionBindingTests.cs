using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoSectionBindingTests
{
    private const string Source = """
        @TALK
        @KOJO opening
            @CALL greet(count: 2, guest: "小星")
            @JUMP greet("月")
            > 不会出现
        @KOJO greet(guest: string, drink: string = "茶, 水@店", count: int = 1):
            店长.smile: {guest}，{drink} × {count}。{player} [ID: order]
        @ALIAS 店长 = mei
        """;

    [Fact]
    public async Task ForwardCallAndJumpShareDefaultsBetweenPreviewAndEveryBackend()
    {
        string[] expected = ["小星，茶, 水@店 × 2。{player}", "月，茶, 水@店 × 1。{player}"];
        var doc = ErkVisualCodec.FromSource(Source, "order.erk");
        var preview = ErkVisualCodec.PreviewRoute(doc);
        Assert.Equal(ErkPreviewStop.End, preview.Stop);
        Assert.Equal(expected, preview.Lines.Select(x => x.Text));
        Assert.All(preview.Lines, line => Assert.Equal("mei", line.Speaker));
        var again = ErkVisualCodec.FromSource(ErkVisualCodec.ToSource(doc), "order.erk");
        Assert.Equal(expected, ErkVisualCodec.PreviewRoute(again).Lines.Select(x => x.Text));
        Assert.Equal(expected[1], Assert.Single(ErkVisualCodec.PreviewRoute(doc, "greet",
            new Dictionary<string, object?> { ["guest"] = "月" }).Lines).Text);

        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var (script, _) = await vm.LoadKojoAsync(Source, "order.erk");
            Assert.DoesNotContain(script.Diagnostics, d => d.Code == "ERA301");
            Assert.Equal("{guest}，{drink} × {count}。{player}", Assert.Single(script.ParaTranzEntries, e => e.Key == "order.line.order").Original);
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(expected, vm.SayHistory.Select(x => x.Text));
        }
    }

    [Fact]
    public void NestedCallsRestoreTheCallerAndLeaveHostTokensAlone()
    {
        const string text = """
            @KOJO opening
                @CALL outer("星", 2)
            @KOJO outer(guest: string, count: int)
                @CALL inner("月", count)
                mei: {guest} {count} {player}
            @KOJO inner(guest: string, n: int, count: int = n + 1)
                @IF count == 3
                    mei: {guest} {count}
            """;
        var route = ErkVisualCodec.PreviewRoute(ErkVisualCodec.FromSource(text, "visit.erk"));
        Assert.Equal(ErkPreviewStop.End, route.Stop);
        Assert.Equal(["月 3", "星 2 {player}"], route.Lines.Select(x => x.Text));
    }

    [Theory]
    [InlineData("@ALIAS one = one")]
    [InlineData("@ALIAS self = mei")]
    [InlineData("@ALIAS one = two\n@ALIAS two = mei")]
    [InlineData("@ALIAS two = mei\n@ALIAS one = two")]
    [InlineData("@ALIAS one = mei\n@ALIAS one = lin")]
    public void InvalidAliasesAreRejectedRegardlessOfDeclarationOrder(string source)
    {
        var (_, diagnostics) = ErkKojoParser.Parse(source, "bad.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100");
    }

    [Theory]
    [InlineData("@CALL greet()")]
    [InlineData("@JUMP greet(unknown: 1)")]
    [InlineData("@CALL greet(1, count: 2)")]
    [InlineData("@CALL greet(1, 2)")]
    [InlineData("@ALIAS 小梅 = mei")]
    [InlineData("小梅,mei: 重复")]
    public void InvalidBindingsPointToTheSourceLine(string statement)
    {
        var (_, diagnostics) = ErkKojoParser.Parse($$"""
            @ALIAS 小梅 = mei
            @KOJO start
                {{statement}}
            @KOJO greet(count: int)
                mei: {count}
            """, "shop.erk");
        Assert.Contains(diagnostics, d => d.Code == "ERA100" && d.Span.Line == 3);
    }
}
