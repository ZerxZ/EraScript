using EraScript.Kojo;
using EraScript.Runtime.Abstractions;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoVoiceTests
{
    [Fact]
    public void FallbackVisitsEachParentOnceAndStopsAtFirstMatch()
    {
        var tried = new List<string>();
        string? Find(string tag, string id)
        {
            tried.Add(tag);
            return tag == "en" ? $"audio/{tag}/{id}" : null;
        }

        Assert.Equal("audio/en/welcome", EraVoiceResolver.Resolve("welcome", "ZH_Hans_CN", Find, "en-GB"));
        Assert.Equal(["zh-hans-cn", "zh-hans", "zh", "en-gb", "en"], tried);
        tried.Clear();
        Assert.Null(EraVoiceResolver.Resolve("other", "zh-CN", Find, "zh"));
        Assert.Equal(["zh-cn", "zh", ""], tried);
        tried.Clear();
        Assert.Null(EraVoiceResolver.Resolve(null, "en", Find));
        Assert.Empty(tried);
    }

    [Fact]
    public async Task VoiceOverridesIdWithoutChangingBookmarksOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            var player = new EraDialoguePlayer(backend);
            var plans = new List<EraDialoguePlan>();
            vm.UseSayHandler((req, _) =>
            {
                plans.Add(player.Plan(req.Text, req.Options));
                return ValueTask.CompletedTask;
            });
            await vm.LoadKojoAsync("""
                @TALK
                @KOJO opening
                    mei:
                        欢迎。 [ID: shop.welcome, VOICE: hello]
                        好久不见。 [ID: shop.time]
                        坐吧。
                """, "shop.erk");
            await vm.InvokeHooksAsync("Talk");
            Assert.Equal(["hello", "shop.time", null], plans.Select(p => p.VoiceKey));
            var mark = new EraDialogueCursor(plans[0], "shop").Capture();
            Assert.Equal("hello", EraVoiceResolver.Resolve(plans[0].VoiceKey, "fr-FR",
                (tag, id) => tag == "" ? id : null));
            Assert.Equal(mark, new EraDialogueCursor(plans[0], "shop").Capture());
        }
    }
}
