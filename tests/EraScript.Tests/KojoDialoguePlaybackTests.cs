using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoDialoguePlaybackTests
{
    private const string Source = """
        @TALK
        @KOJO opening
            mei.smile:
                等等[WAIT 0.4]，还有票。[-]给你。[>] [ID: station.ticket, SPEED: 1.5]
        """;

    [Fact]
    public async Task PresentationUsesOneUtteranceAndOneTranslationOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var player = new EraDialoguePlayer(backend);
            EraDialoguePlan? plan = null;
            vm.UseSayHandler((req, _) =>
            {
                plan = player.Plan(req.Text, req.Options);
                return ValueTask.CompletedTask;
            });
            var (result, _) = await vm.LoadKojoAsync(Source, "kojo/mei/port.erk");
            await vm.InvokeHooksAsync("Talk");
            var entry = Assert.Single(result.ParaTranzEntries);
            Assert.Equal("kojo.mei.port.line.station.ticket", entry.Key);
            Assert.Equal("等等[WAIT 0.4]，还有票。[-]给你。[>]", entry.Original);
            Assert.Equal(entry.Original, Assert.Single(vm.SayHistory).Text);
            Assert.NotNull(plan);
            Assert.Equal("station.ticket", plan.Id);
            Assert.Equal(1.5, plan.Speed);
            Assert.Equal([
                new EraDialogueStep(EraDialogueStepKind.Voice, "station.ticket"),
                new EraDialogueStep(EraDialogueStepKind.Text, "等等"),
                new EraDialogueStep(EraDialogueStepKind.Delay, Seconds: 0.4),
                new EraDialogueStep(EraDialogueStepKind.Text, "，还有票。"),
                new EraDialogueStep(EraDialogueStepKind.Confirm),
                new EraDialogueStep(EraDialogueStepKind.Text, "给你。")
            ], plan.Steps.ToArray());
        }
    }

    [Fact]
    public async Task ExplicitVoiceOverridesIdAndCustomOptionsAndTagsStayWithTheHost()
    {
        using var vm = new EraRuntime();
        SubtitleHints.RegisterToCatalog(vm.Compiler.Catalog);
        vm.SetCharacter("mei", new LuaTable());
        await vm.LoadKojoAsync("""
            mei: 你好[br]世界[beat][unknown][PAUSE] [ID: greet, VOICE: "mei/v1", WINDOW: left]
            """, "shop.erk");
        var req = Assert.Single(vm.SayHistory);
        Assert.Equal("left", req.Options!["window"].Read<string>());
        var player = new EraDialoguePlayer(vm.Backend, vm.Compiler.Catalog.KojoCatalog);
        var plan = player.Plan(req.Text, req.Options);
        Assert.Equal(1, plan.Speed);
        Assert.Equal([
            new EraDialogueStep(EraDialogueStepKind.Voice, "mei/v1"),
            new EraDialogueStep(EraDialogueStepKind.Text, "你好\n世界"),
            new EraDialogueStep(EraDialogueStepKind.Delay, Seconds: 0.25),
            new EraDialogueStep(EraDialogueStepKind.Text, "[unknown]"),
            new EraDialogueStep(EraDialogueStepKind.Confirm)
        ], plan.Steps.ToArray());
    }

    [Fact]
    public void AutoAdvanceOnlySuppressesTheDefaultEndConfirmation()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        Assert.Equal(player.Plan("等[PAUSE]我").Steps, player.Plan("等[-]我").Steps);
        var plan = player.Plan("等[-]我[WAIT 0.25][>]");
        Assert.Equal("等我", plan.VisibleText);
        Assert.Equal([EraDialogueStepKind.Text, EraDialogueStepKind.Confirm, EraDialogueStepKind.Text,
            EraDialogueStepKind.Delay], plan.Steps.Select(s => s.Kind));
        Assert.Equal(0.25, plan.Steps[^1].Seconds);
        Assert.Equal(new EraDialogueStep(EraDialogueStepKind.Text, "走吧。"),
            Assert.Single(player.Plan("走吧。[>]  ").Steps));
        Assert.Equal(player.Plan("走吧。").Steps, player.Plan("走吧。[-]  ").Steps);
        Assert.Equal(player.Plan("甲乙").Steps, player.Plan("甲[WAIT 0]乙").Steps);
        Assert.Equal(EraDialogueStepKind.Confirm, player.Plan("甲[>]乙").Steps[^1].Kind);
        Assert.Equal(EraDialogueStepKind.Confirm, player.Plan("甲[PAUSE][>]").Steps[^1].Kind);
        Assert.Equal("[-][>]", player.Plan(@"\[-\]\[>\]").VisibleText);
        Assert.Equal(EraDialogueStepKind.Confirm, player.Plan(@"\[>\]").Steps[^1].Kind);
    }

    [Fact]
    public async Task AutoOptionOnlyControlsTheImplicitPromptOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync("""
                mei: 甲[-]乙 [AUTO: true]
                mei: 甲[-]乙 [AUTO: false]
                """, "auto.erk");
            var player = new EraDialoguePlayer(backend);
            var plans = vm.SayHistory.Select(line => player.Plan(line.Text, line.Options)).ToArray();
            Assert.Equal(player.Plan("甲[-]乙[>]").Steps, plans[0].Steps);
            Assert.Equal(player.Plan("甲[-]乙").Steps, plans[1].Steps);
        }
    }

    [Fact]
    public async Task EscapedTagsAndOptionExamplesRemainVisible()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new LuaTable());
        await vm.LoadKojoAsync(@"mei: 写作 \[PAUSE\] 和 \[ID: intro\]", "literal.erk");
        var line = Assert.Single(vm.SayHistory);
        Assert.Null(line.Options);
        var plan = new EraDialoguePlayer(vm.Backend).Plan(line.Text, line.Options);
        Assert.Equal([
            new EraDialogueStep(EraDialogueStepKind.Text, "写作 [PAUSE] 和 [ID: intro]"),
            new EraDialogueStep(EraDialogueStepKind.Confirm)
        ], plan.Steps.ToArray());
    }

    [Fact]
    public async Task PlaybackWaitsForConfirmationAndStopsOnCancellation()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var plan = player.Plan("请进。[-]再见。[>]");
        var reached = new List<string>();
        using var cts = new CancellationTokenSource();
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playing = plan.PlayAsync(async (step, ct) =>
        {
            if (step.Kind == EraDialogueStepKind.Confirm) await confirmed.Task.WaitAsync(ct);
            else reached.Add(step.Value);
        }, cts.Token).AsTask();
        Assert.Equal(["请进。"], reached);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playing);
        Assert.Equal(["请进。"], reached);
    }

    [Fact]
    public void TextEditsAndSectionRenamesKeepTheKeyAndVisualRoundTrip()
    {
        var compiler = new EraCompiler();
        var changed = Source.Replace("等等", "别走").Replace("opening", "arrival").Replace("smile", "normal");
        var doc = ErkVisualCodec.FromSource(changed, "port.erk");
        Assert.Equal("别走[WAIT 0.4]，还有票。[-]给你。[>]", ErkVisualCodec.BuildStageSnapshot(doc, null).Text);
        var exported = ErkVisualCodec.ToSource(doc);
        Assert.Contains("[ID: station.ticket, SPEED: 1.5]", exported);
        var original = Assert.Single(compiler.Compile(Source, "port.erk").ParaTranzEntries);
        Assert.Equal(original.Key, Assert.Single(compiler.Compile(exported, "port.erk").ParaTranzEntries).Key);
        var literal = compiler.Compile("@TEXT note\n    [ID: greeting]\n@KOJO scene\n    mei: [custom: 123]", "port.erk");
        Assert.Equal("[ID: greeting]", Assert.Single(literal.KojoTexts).Text);
        Assert.Contains(literal.ParaTranzEntries, e => e.Original == "[custom: 123]");
    }

    [Theory]
    [InlineData("[SPEED: 0]")]
    [InlineData("[AUTO: maybe]")]
    [InlineData("[SPEED: compute()]")]
    [InlineData("[ID: bad key]")]
    [InlineData("[ID: one, ID: two]")]
    [InlineData("[ID: one, WRONG: 1]")]
    [InlineData("[ID: intro]")]
    public void InvalidOptionsAndDuplicateIdsPointToTheLine(string suffix)
    {
        var result = new EraCompiler().Compile("mei: 初见 [ID: intro]\nmei: 第二句 " + suffix, "port.erk");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Span.Line == 2);
    }
}

[EraKojoLibrary(SchemaOnly = true)]
[EraKojoMetaKey("WINDOW", "window", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false)]
[EraKojoPacingTag("[beat]", "beat", Effect = EraKojoPacingEffect.Beat)]
public static partial class SubtitleHints;
