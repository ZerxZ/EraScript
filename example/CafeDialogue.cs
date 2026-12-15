using EraScript.Kojo;
using EraScript.Runtime;
using Lua;

namespace EraScript.Example;

/// <summary>控制台逐段输出台词。没有音频和输入设备时，将配音、等待等请求写入时间线。</summary>
internal static class CafeDialogue
{
    internal static void Install(EraRuntime runtime, GuestProfile guest, List<string> timeline)
    {
        var player = new EraDialoguePlayer(runtime.Backend, runtime.Compiler.Catalog.KojoCatalog);
        runtime.UseSayHandler(async (request, ct) =>
        {
            string speaker = request.Speaker.TryRead<LuaTable>(out var actor) && actor["call_name"].TryRead<string>(out var name)
                ? name : actor is not null && actor["name"].TryRead<string>(out var fallback) ? fallback : "???";
            var plan = player.Plan(request.Text, request.Options);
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
                }
                else if (step.Kind == EraDialogueStepKind.Delay)
                    timeline.Add($"停顿 {step.Seconds:G} 秒");
                else if (step.Kind == EraDialogueStepKind.Voice)
                    timeline.Add($"配音 {step.Value}");
                else if (step.Kind != EraDialogueStepKind.Confirm)
                    timeline.Add($"{step.Kind} {step.Value}".TrimEnd());
                return ValueTask.CompletedTask;
            }, ct);
            Console.WriteLine();
        });
    }
}
