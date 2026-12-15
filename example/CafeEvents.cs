using EraScript.Runtime;
using Lua;

namespace EraScript.Example;

internal static class CafeEvents
{
    public static async Task RunAsync(bool interactive)
    {
        using var vm = new EraRuntime();
        vm.SetCharacter("aria", new LuaTable());
        var file = Path.Combine(AppContext.BaseDirectory, "story", "events.erk");
        await vm.LoadKojoAsync(await File.ReadAllTextAsync(file), file);
        var filter = vm.EventFilter;
        filter.SetEnabled("NTR", false);

        if (!interactive)
        {
            await PlayAsync();
            filter.SetEnabled("纯爱", false);
            await PlayAsync();
            filter.SetEnabled("NTR", true);
            await PlayAsync();
            await PlayAsync();
            return;
        }

        while (true)
        {
            Console.WriteLine($"{Status()}   1 切换纯爱   2 切换 NTR   回车触发打烊事件   q 退出");
            switch (Console.ReadLine())
            {
                case "1": Toggle("纯爱"); break;
                case "2": Toggle("NTR"); break;
                case "": await PlayAsync(); break;
                case null or "q": return;
            }
        }

        void Toggle(string tag) => filter.SetEnabled(tag, !filter.IsEnabled(tag));
        string State(string tag) => filter.IsEnabled(tag) ? "开" : "关";
        string Status() => $"[纯爱 {State("纯爱")} | NTR {State("NTR")}]";

        async Task PlayAsync()
        {
            int before = vm.SayHistory.Count;
            await vm.InvokeEventAsync("after_close");
            foreach (var line in vm.SayHistory.Skip(before))
                Console.WriteLine($"{Status()}  {line.Text}");
        }
    }
}
