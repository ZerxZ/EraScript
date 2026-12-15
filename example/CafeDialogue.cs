using System.Text;
using EraScript.Kojo;
using EraScript.Runtime;
using Lua;

namespace EraScript.Example;

/// <summary>控制台逐段输出台词。没有音频和输入设备时，将配音、等待等请求写入时间线。</summary>
internal static class CafeDialogue
{
    // 控制台只展示宿主命中的资源名。游戏可以换成自己的音频资源目录。
    private static string? FindVoice(string locale, string key) => (locale, key) switch
    {
        ("zh", "cafe.welcome") => "zh/cafe.welcome",
        ("ja", "cafe.welcome") => "ja/cafe.welcome",
        ("", "cafe.serve") => "cafe.serve",
        _ => null
    };

    internal static void Install(EraRuntime runtime, GuestProfile guest, CafeStageGlobals stage)
    {
        var timeline = stage.Timeline;
        var player = new EraDialoguePlayer(runtime.Backend, runtime.Compiler.Catalog.KojoCatalog);
        runtime.UseSayHandler(async (request, ct) =>
        {
            var plan = player.Plan(request.Text, request.Options);
            string speaker = plan.SpeakerName(NameOf(request.Speaker), id => NameOf(runtime.State.Environment[id]));
            var displayed = new StringBuilder();
            if (plan.Speed != 1) timeline.Add($"语速 {plan.Speed:G} 倍");
            Console.Write($"  [{speaker}({request.Expression})] ");
            await plan.PlayAsync((step, _) =>
            {
                if (step.Kind == EraDialogueStepKind.Text)
                {
                    // 分段后替换变量，玩家名字里的方括号不会变成指令。
                    string text = step.Value.Replace("{player}", guest.Name, StringComparison.Ordinal);
                    if (request.Options is not null)
                        foreach (var kv in request.Options)
                            text = text.Replace($"{{{kv.Key}}}", kv.Value.ToString(), StringComparison.Ordinal);
                    Console.Write(text);
                    displayed.Append(text);
                }
                else if (step.Kind == EraDialogueStepKind.Delay)
                    timeline.Add($"停顿 {step.Seconds:G} 秒");
                else if (step.Kind == EraDialogueStepKind.Voice)
                {
                    if (EraVoiceResolver.Resolve(step.Value, "zh-Hans", FindVoice) is { } voice)
                        timeline.Add($"配音 {voice}");
                }
                else if (step.Action is { } action)
                    timeline.Add($"行内演出 @{action.Directive} {string.Join(" ", action.Arguments)}".TrimEnd());
                else if (step.Kind != EraDialogueStepKind.Confirm)
                    timeline.Add($"{step.Kind} {step.Value}".TrimEnd());
                return ValueTask.CompletedTask;
            }, ct);
            stage.Backlog.RecordLine(plan, speaker, request.Expression, displayed.ToString());
            Console.WriteLine();
        });
    }

    private static string NameOf(LuaValue value) =>
        value.TryRead<LuaTable>(out var actor) && actor["call_name"].TryRead<string>(out var name)
            ? name : actor is not null && actor["name"].TryRead<string>(out var fallback) ? fallback : "???";

    internal static void InstallMenu(EraRuntime runtime, EraDialogueBacklog log, bool interactive)
    {
        runtime.RegisterFunction("nar", (ctx, _) =>
        {
            string text = ctx.GetArgument<string>(0);
            Console.WriteLine($"  [旁白] {text}");
            log.RecordNarration(text);
            return ValueTask.FromResult(0);
        });
        runtime.RegisterFunction("ask", (ctx, _) =>
        {
            var menu = EraChoiceMenu.Read(runtime.Backend, ctx.GetArgument<LuaTable>(0));
            string picked = PickChoice(menu, interactive);
            log.RecordChoice(menu, picked);
            ctx.Return(picked);
            return ValueTask.FromResult(1);
        });
    }

    private static string PickChoice(EraChoiceMenu menu, bool interactive)
    {
        var available = menu.Choices;
        Console.WriteLine("  [选项列表]");
        for (int i = 0; i < available.Count; i++)
        {
            var item = available[i];
            string suffix = item.Locked ? $" [已锁定: {item.Reason}]" : "";
            Console.WriteLine($"    {i + 1}. {item.Label}{suffix}");
        }

        if (interactive)
        {
            while (true)
            {
                Console.Write("  请输入选项编号: ");
                string? raw = Console.ReadLine();
                if (int.TryParse(raw, out int idx) && idx >= 1 && idx <= available.Count && !available[idx - 1].Locked)
                {
                    return available[idx - 1].Id;
                }

                Console.WriteLine("  无效或已锁定的选项，请重新选择。");
            }
        }

        var autoPick = menu.Selected("special") ?? available.First(x => !x.Locked);
        Console.WriteLine($"  [自动选择] -> {autoPick.Label} ({autoPick.Id})");
        return autoPick.Id;
    }
}
