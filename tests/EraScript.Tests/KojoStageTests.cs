using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Formatting;
using EraScript.Kojo;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoStageTests
{
    private const string Scene = """
        @TALK(PRIORITY: 100)
        @KOJO opening
            @TITLE 第一幕 归途
            @SHOW mei smile left
            @SHOW jo
            @VOICE intro_01
            @CAPTION 三天后，{name} 回到了 "旧港"。
            @WAIT 0.5
            @PAUSE
            @CLEAR
            @STOP_VOICE
            @HIDE jo
            @HIDE_ALL
            @STOP_BGM
        @TALK(PRIORITY: 1)
        @KOJO later
            @TITLE 不应播放
        """;

    [Fact]
    public async Task ComponentsInstallIndependentlyAndPlayInOrderAcrossBackends()
    {
        foreach (var backend in Backends())
        {
            using var engine = new EraEngine(backend);
            var events = new List<string>();
            new RecordingCast(events).InstallToBackend(backend);
            Assert.Null(backend.GetGlobal("stage_wait"));
            new Timing(events).InstallToBackend(backend);
            new Audio(events).InstallToBackend(backend);
            new RecordingCaptions(events).InstallToBackend(backend);
            var (result, _) = await engine.LoadKojoAsync(Scene, "port.erk");
            Assert.Equal(3, result.ParaTranzEntries.Count);
            Assert.Contains(result.ParaTranzEntries, e => e.Original == "三天后，{name} 回到了 \"旧港\"。");
            Assert.Equal(1, await engine.InvokeHooksAsync("Talk", stopOnHandled: true));
            Assert.Equal(["第一幕 归途", "mei:smile:left", "jo::", "intro_01",
                "三天后，{name} 回到了 \"旧港\"。", "0.5", "pause", "clear", "stop voice",
                "hide jo", "hide all", "stop bgm"], events);
        }
    }

    [Fact]
    public async Task FragmentsBindLiteralStageArgumentsWithoutExecutingEmbeddedScript()
    {
        foreach (var backend in Backends())
        {
            using var vm = new EraEngine(backend);
            var events = new List<string>();
            new RecordingCast(events).InstallToBackend(backend);
            new RecordingCaptions(events).InstallToBackend(backend);
            await vm.LoadKojoAsync("""
                @TALK
                @KOJO opening
                    @CALL arrive("mei")
                    @CALL arrive(actor: "jo", face: "normal")
                @FRAGMENT arrive(actor: string, face: string = "smile")
                    @SHOW {actor} {face} left
                    @CAPTION {actor} 到了。${unknown()}
                """, "arrival.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(["mei:smile:left", "mei 到了。${unknown()}", "jo:normal:left", "jo 到了。${unknown()}"], events);
        }
    }

    [Fact]
    public async Task RuntimeUsesTheSameStateAndLiteralTextCannotExecuteCode()
    {
        using var vm = new EraRuntime();
        var events = new List<string>();
        new RecordingCaptions(events).InstallToBackend(vm.Backend);
        await vm.LoadKojoAsync("""
            @TITLE 卷一 "引号" ${unknown()} // 字面正文
            @CAPTION (closing())
            @CAPTION("十天" + "之后")
            """, "cover.erk");
        Assert.Equal(["卷一 \"引号\" ${unknown()} // 字面正文", "(closing())", "十天之后"], events);
        Assert.Equal(Lua.LuaValueType.Nil, vm.State.Environment["io"].Type);
    }

    [Fact]
    public async Task PauseCanWaitForAHostSignalBeforeTheNextLine()
    {
        using var vm = new EraRuntime();
        var gate = new GatedTiming();
        gate.InstallToBackend(vm.Backend);
        var events = new List<string>();
        new RecordingCaptions(events).InstallToBackend(vm.Backend);
        var playing = vm.LoadKojoAsync("@PAUSE\n@CAPTION 下一幕", "pause.erk").AsTask();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(events);
        gate.Continue.SetResult();
        await playing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["下一幕"], events);
    }

    private sealed class GatedTiming : EraPacingCommands
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WaitAsync(double seconds, CancellationToken ct) => new(Task.Delay(TimeSpan.FromSeconds(seconds), ct));
        public override ValueTask PauseAsync(CancellationToken ct)
        {
            Started.SetResult();
            return new(Continue.Task.WaitAsync(ct));
        }
    }

    [Fact]
    public void VisualRoundTripPreservesDirectionsAndLiteralStageState()
    {
        var doc = ErkVisualCodec.FromSource(EraFormatter.Format(Scene, "port.erk"), "port.erk");
        var blocks = doc.Sections[0].Blocks;
        var start = ErkVisualCodec.BuildStageSnapshot(doc, blocks[4].Id);
        Assert.Equal("第一幕 归途", start.Title);
        Assert.Equal("三天后，{name} 回到了 \"旧港\"。", start.Caption);
        Assert.Equal("intro_01", start.Voice);
        Assert.Equal("left", Assert.Single(start.CharactersOnStage, a => a.Key == "mei").Position);
        var end = ErkVisualCodec.BuildStageSnapshot(doc, blocks[^1].Id);
        Assert.Empty(end.CharactersOnStage);
        Assert.Null(end.Caption);
        Assert.Null(end.Voice);
        var source = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@SHOW mei smile left", source);
        Assert.DoesNotContain("@RETURN", source);
        Assert.True(new EraCompiler().Compile(source, "port.erk").Success);
    }

    [Theory]
    [InlineData("@SHOW")]
    [InlineData("@WAIT")]
    [InlineData("@PAUSE 5")]
    [InlineData("@SHOW()")]
    [InlineData("@HIDE mei jo")]
    [InlineData("@TITLE")]
    [InlineData("@VOICE clip extra")]
    public void LiteralArgumentsAreCheckedAtTheDirective(string line)
    {
        var result = new EraCompiler().Compile("@KOJO stage\n    " + line, "port.erk");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Span.Line == 2);
    }

    [Fact]
    public async Task HostCommandsCanUseTheSameSyntaxWithoutAnyParserRegistration()
    {
        using var vm = new EraRuntime();
        var host = new KojoSubtitleTestLibrary();
        KojoSubtitleTestLibrary.RegisterToCatalog(vm.Compiler.Catalog);
        host.InstallToBackend(vm.Backend);
        var (result, _) = await vm.LoadKojoAsync("@SIGN 海风，微凉。", "shop.erk");
        Assert.Equal("海风，微凉。", host.Last);
        Assert.Equal(host.Last, Assert.Single(result.ParaTranzEntries).Original);
    }

    private sealed class Timing(List<string> events) : EraPacingCommands
    {
        public override ValueTask WaitAsync(double seconds, CancellationToken ct)
        {
            events.Add(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return ValueTask.CompletedTask;
        }

        public override ValueTask PauseAsync(CancellationToken ct)
        {
            events.Add("pause");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Audio(List<string> events) : EraAudioCommands
    {
        public override void Voice(string clip) => events.Add(clip);
        public override void StopVoice() => events.Add("stop voice");
        public override void StopBgm() => events.Add("stop bgm");
    }

    internal static IEnumerable<IEraLuaBackend> Backends()
    {
        yield return new LuaCSharpBackend(LuaTarget.Lua52);
        yield return new NLuaBackend(LuaTarget.Lua54);
        yield return new MoonSharpBackend(LuaTarget.Lua52);
        yield return NuLuaBackend.CreateLua54();
        yield return NuLuaBackend.CreateLuau();
    }
}

[EraKojoLibrary]
public sealed partial class KojoSubtitleTestLibrary
{
    public string? Last { get; private set; }

    [EraKojoCommand("SIGN", ArgumentStyle = EraKojoArgumentStyle.Text, Localized = true)]
    public void Sign(string text) => Last = text;
}
