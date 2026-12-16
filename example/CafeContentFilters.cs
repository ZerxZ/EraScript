using EraScript.FileSystem;
using EraScript.Modding;
using EraScript.Runtime;

namespace EraScript.Example;

internal static class CafeContentFilters
{
    public static async Task RunAsync()
    {
        var root = AppContext.BaseDirectory;
        var packages = EraModManager.DiscoverModsFromDirectory(Path.Combine(root, "mods"));
        var data = await File.ReadAllTextAsync(Path.Combine(root, "filters", "cafe.erc"));
        var script = await File.ReadAllTextAsync(Path.Combine(root, "filters", "cafe.ers"));

        // 每组偏好重新挂载 Mod、安装配置和执行模块初始化。
        foreach (string? disabled in new string?[] { null, "庆典", "茶艺", "日常" })
        {
            using var vm = new EraRuntime();
            if (disabled != null) vm.EventFilter.SetEnabled(disabled, false);
            var (_, resolution, _) = EraModManager.CreateWorkspaceWithMods(
                "cafe", new EraMemoryFileSystem(), packages,
                new EraModLoadOptions { EventFilter = vm.EventFilter, CurrentGameVersion = "0.2.0" });
            if (!resolution.Success)
                throw new InvalidDataException(string.Join("\n", resolution.Diagnostics));

            await vm.ExecuteAsync(data, "cafe.erc");
            await vm.ExecuteAsync(script, "cafe.ers");
            var count = await vm.InvokeEventAsync("tea_party");
            Console.WriteLine($"[{(disabled == null ? "全部开启" : $"关闭{disabled}")}] " +
                $"已挂载 {resolution.OrderedMods.Count} 个 Mod，已注册 {vm.Configs.All.Count} 个道具，茶会触发 {count} 次");
        }
    }
}
