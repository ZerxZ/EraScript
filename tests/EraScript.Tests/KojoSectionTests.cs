using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Runtime;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoSectionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("@RETURN")]
    [InlineData("@RETURN true")]
    [InlineData("@RETURN // 演出结束")]
    public async Task ScriptEndAndBareReturnAreHandled(string ending)
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new LuaTable());
        await vm.LoadKojoAsync($$"""
            @TALK(PRIORITY: 100)
            @KOJO welcome
                mei.normal: 早安。
                {{ending}}

            @TALK(PRIORITY: 10)
            @KOJO fallback
                mei.normal: 你好。
            """, "shop.erk");
        Assert.Equal(1, await vm.Hooks.InvokeAsync(vm.State, "Talk", stopOnHandled: true));
        Assert.Equal("早安。", Assert.Single(vm.SayHistory).Text);
        Assert.Equal(2, await vm.Hooks.InvokeAsync(vm.State, "Talk"));
    }

    [Fact]
    public async Task EarlyExitEndsOnlyTheCurrentSectionAndJumpForwardsTheResult()
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("mei", new LuaTable());
        await vm.LoadKojoAsync("""
            @KOJO helper
                mei.normal: 到此为止。
                @RETURN
                mei.normal: 不应播放。
            @KOJO outro
                @RETURN "done"
            @EVENT("greet")
            @KOJO welcome
                @CALL helper
                @IF true
                    mei.normal: 下一句。
                @JUMP outro
            """, "visit.erk");
        var hook = Assert.Single(vm.Hooks.GetHooks("Event"));
        var result = await vm.CallAsync(hook.Handler);
        Assert.Equal("done", Assert.Single(result).Read<string>());
        Assert.Equal(["到此为止。", "下一句。"], vm.SayHistory.Select(s => s.Text));
    }

    [Fact]
    public async Task FalseDelegatesToTheNextHookAndErsKeepsOrdinaryReturns()
    {
        using var vm = new EraRuntime();
        await vm.LoadKojoAsync("""
            @TALK(PRIORITY: 30)
            @KOJO first
                @RETURN false
            @TALK(PRIORITY: 20)
            @KOJO next_line
                @IF true
                    @RETURN
                @RETURN false
            @TALK(PRIORITY: 10)
            @KOJO last
                @RETURN false
            """, "queue.erk");
        Assert.Equal(2, await vm.Hooks.InvokeAsync(vm.State, "Talk", stopOnHandled: true));
        var (_, returns) = await vm.ExecuteAsync("function ordinary() { return }\nreturn ordinary()", "script.ers");
        Assert.Empty(returns);
        Assert.Equal(["@RETURN"], EraBuiltInKojo.DefaultCatalog.GetPrefixes(EraKojoDirectiveKind.ReturnAction));
    }
}
