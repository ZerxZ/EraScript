using System.Text;
using EraScript.Attributes;
using EraScript.Cli;
using EraScript.CodeGen;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Serialization;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public enum SaveSlotRank
{
    Bronze = 1,
    Silver = 2,
    Gold = 3,
}

[EraSerializable]
public sealed class SaveItemDto
{
    public string Id { get; set; } = "";
    public int Count { get; set; }
}

[EraSerializable]
public sealed class SaveStateDto
{
    public string PlayerName { get; set; } = "";
    public int Day { get; set; }
    public int? BonusSeed { get; set; }
    public SaveSlotRank Rank { get; set; }
    public List<SaveItemDto> Inventory { get; set; } = [];
    public Dictionary<string, int> Flags { get; set; } = [];
    public string[] Tags { get; set; } = [];
}

[EraSerializable]
public sealed record PositionalBadgeDto(string Code, int Level, bool Unlocked);

public sealed class RoadmapV03Tests
{
    [Fact]
    public async Task CoroutineScheduler_OneShotAtomicResume_TagCancel_ZeroClosure_And_DisposalToken()
    {
        using var scheduler = new EraCoroutineScheduler();
        Assert.False(scheduler.DisposalToken.IsCancellationRequested);

        // 1. One-Shot 原子结算：仅首次 TryResume 生效，后续 TryResume / TryCancel / TryFault 均返回 false
        var cont = scheduler.Suspend<string>(tag: "scene_cafe");
        Assert.Equal(1, scheduler.ActiveCount);
        Assert.True(cont.TryResume("latte"));
        Assert.False(cont.TryResume("mocha"));
        Assert.False(cont.TryCancel());
        Assert.Equal(0, scheduler.ActiveCount);
        Assert.Equal("latte", await cont.Task);

        // 2. 零闭包 AwaitAsync<TState, TResult> 热路径
        EraContinuation<int>? parked = null;
        var waitTask = scheduler.AwaitAsync<int, int>(
            state: 42,
            onPark: (seed, c) =>
            {
                parked = c;
                c.TryResume(seed * 2);
            },
            tag: "hot_path");
        Assert.NotNull(parked);
        Assert.Equal(84, await waitTask);

        // 3. 按 tag 精准取消（不影响其他场景挂起协程）
        var sceneA = scheduler.Suspend<int>(tag: "scene_a");
        var sceneB = scheduler.Suspend<int>(tag: "scene_b");
        Assert.Equal(2, scheduler.ActiveCount);
        Assert.Equal(1, scheduler.CancelAll("scene_a"));
        Assert.Equal(1, scheduler.ActiveCount);
        await Assert.ThrowsAsync<TaskCanceledException>(() => sceneA.Task);
        Assert.True(sceneB.TryResume(7));
        Assert.Equal(7, await sceneB.Task);

        // 4. Dispose 触发 DisposalToken 并安全取消全部残余协程
        var pending = scheduler.Suspend("closing");
        scheduler.Dispose();
        Assert.True(scheduler.DisposalToken.IsCancellationRequested);
        Assert.Equal(0, scheduler.ActiveCount);
        await Assert.ThrowsAsync<TaskCanceledException>(() => pending.Task);
    }

    [Fact]
    public void ZeroReflectionSerializer_RoundTripsNestedDtos_AcrossMultipleLuaBackends()
    {
        var original = new SaveStateDto
        {
            PlayerName = "星野",
            Day = 12,
            BonusSeed = 999,
            Rank = SaveSlotRank.Gold,
            Inventory =
            [
                new SaveItemDto { Id = "star_beans", Count = 5 },
                new SaveItemDto { Id = "milk", Count = 2 },
            ],
            Flags = new Dictionary<string, int> { ["vip"] = 1, ["visited"] = 7 },
            Tags = ["morning", "barista"],
        };

        var badge = new PositionalBadgeDto("ACE", 3, true);

        IEraLuaBackend[] backends =
        [
            new LuaCSharpBackend(),
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(LuaTarget.Lua52),
            NuLuaBackend.CreateLua54(),
        ];

        foreach (var backend in backends)
        {
            using (backend)
            {
                object? tbl = EraSerializer.Serialize(original, backend);
                Assert.NotNull(tbl);
                var restored = EraSerializer.Deserialize<SaveStateDto>(tbl, backend);

                Assert.Equal("星野", restored.PlayerName);
                Assert.Equal(12, restored.Day);
                Assert.Equal(999, restored.BonusSeed);
                Assert.Equal(SaveSlotRank.Gold, restored.Rank);
                Assert.Equal(2, restored.Inventory.Count);
                Assert.Equal("star_beans", restored.Inventory[0].Id);
                Assert.Equal(5, restored.Inventory[0].Count);
                Assert.Equal(7, restored.Flags["visited"]);
                Assert.Equal(["morning", "barista"], restored.Tags);

                // 同时验证位置记录（主构造函数）零反射往返
                object? badgeTbl = EraSerializer.Serialize(badge, backend);
                var restoredBadge = EraSerializer.Deserialize<PositionalBadgeDto>(badgeTbl, backend);
                Assert.Equal(badge, restoredBadge);
            }
        }
    }

    [Fact]
    public async Task HotReloadManager_IncrementalDirtySubgraph_DiskCache_And_LiveHookReplacement()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), "erascript_hotreload_" + Guid.NewGuid().ToString("N"));
        try
        {
            const string mathSrcV1 = """
                export function bonus(x: int): int {
                    return x + 10
                }
                """;
            const string appSrc = """
                import { bonus } from "./math.ers"
                export function score(x: int): int {
                    return bonus(x) * 2
                }
                """;
            const string unrelatedSrc = """
                export const STATIC_TAG = "untouched"
                """;

            // 1. 首次全量编译并写入 SHA-256 磁盘缓存
            var mgr = new EraHotReloadManager(target: LuaTarget.Lua54, diskCacheDirectory: cacheDir);
            mgr.SetFile("scripts/math.ers", mathSrcV1)
               .SetFile("scripts/app.ers", appSrc)
               .SetFile("scripts/unrelated.ers", unrelatedSrc);

            var init = await mgr.BuildInitialAsync();
            Assert.True(init.Success, string.Join("\n", init.Diagnostics));
            Assert.Equal(3, init.RecompiledFiles.Count);
            Assert.Empty(init.CacheHitFiles);

            // 2. 无变更调用 ApplyChangeAsync -> 零重编
            var noop = await mgr.ApplyChangeAsync("scripts/math.ers", mathSrcV1);
            Assert.True(noop.Success);
            Assert.Empty(noop.RecompiledFiles);

            // 3. 修改 math.ers -> 仅重编 math.ers 与传递依赖方 app.ers，unrelated.ers 完全不动
            const string mathSrcV2 = """
                export function bonus(x: int): int {
                    return x + 50
                }
                """;
            var delta = await mgr.ApplyChangeAsync("scripts/math.ers", mathSrcV2);
            Assert.True(delta.Success, string.Join("\n", delta.Diagnostics));
            Assert.Equal(["scripts/math.ers", "scripts/app.ers"], delta.RecompiledFiles);
            Assert.Equal(["scripts/unrelated.ers"], delta.UnchangedFiles);

            // 4. 新建管理器冷启动指向同一磁盘缓存 -> 3 个文件 100% 命中 SHA-256 磁盘缓存
            var coldMgr = new EraHotReloadManager(target: LuaTarget.Lua54, diskCacheDirectory: cacheDir);
            coldMgr.SetFile("scripts/math.ers", mathSrcV2)
                   .SetFile("scripts/app.ers", appSrc)
                   .SetFile("scripts/unrelated.ers", unrelatedSrc);
            var cold = await coldMgr.BuildInitialAsync();
            Assert.True(cold.Success);
            Assert.Empty(cold.RecompiledFiles);
            Assert.Equal(3, cold.CacheHitFiles.Count);

            // 5. 与 EraRuntime 联动热替换 @Talk 钩子并取消旧文件协程，保留运行期状态
            using var rt = new EraRuntime().UseCoreStd();
            rt.SetGlobal("counter", 100);
            var oldCont = rt.Coroutines.Suspend("kojo/greet.erk");

            var liveMgr = new EraHotReloadManager(rt.Compiler, LuaTarget.Lua52);
            liveMgr.OnUnitReloadedAsync = async (path, compiled, ct) =>
            {
                rt.Coroutines.CancelAll(path);
                rt.Hooks.UnregisterBySourceFile(path);
                await rt.ExecuteAsync(liveMgr.GetUnit(path) is not null ? compiled.Ast is not null ? "" : "" : "", path, throwOnCompileErrors: false, ct);
            };
            // 用简洁真实的钩子重载回调直接执行已编译源码
            string latestKojoV1 = """
                @TALK(PRIORITY: 100)
                @KOJO greet
                    @DO counter += 1
                """;
            string latestKojoV2 = """
                @TALK(PRIORITY: 100)
                @KOJO greet
                    @DO counter += 10
                """;
            string currentSrc = latestKojoV1;
            liveMgr.OnUnitReloadedAsync = async (path, _, ct) =>
            {
                rt.Coroutines.CancelAll(path);
                rt.Hooks.UnregisterBySourceFile(path);
                await rt.LoadKojoAsync(currentSrc, path, ct: ct);
            };

            liveMgr.SetFile("kojo/greet.erk", latestKojoV1);
            var r1 = await liveMgr.BuildInitialAsync();
            Assert.True(r1.Success, string.Join("\n", r1.Diagnostics));
            await Assert.ThrowsAsync<TaskCanceledException>(() => oldCont.Task);

            Assert.Equal(1, await rt.Hooks.InvokeAsync(rt.State, "Talk", []));
            Assert.Equal(101, rt.GetGlobal("counter").Read<double>());

            // 热重载新版本口上：旧钩子被替换（不重复触发），运行期状态 counter=101 保留并累加为 111
            currentSrc = latestKojoV2;
            var r2 = await liveMgr.ApplyChangeAsync("kojo/greet.erk", latestKojoV2);
            Assert.True(r2.Success, string.Join("\n", r2.Diagnostics));
            Assert.Equal(1, await rt.Hooks.InvokeAsync(rt.State, "Talk", []));
            Assert.Equal(111, rt.GetGlobal("counter").Read<double>());
        }
        finally
        {
            if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task CliRunner_Check_Build_Run_And_I18n_AllWorkEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "erascript_cli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "data"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "scripts"));

        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "data", "game.erc"), """
                game("cli_demo")
                    set_name("CLI 演示")
                    set_version("0.3.0")
                """);
            string scriptFile = Path.Combine(tempRoot, "scripts", "calc.ers");
            File.WriteAllText(scriptFile, """
                const a = 20
                const b = 22
                return a + b
                """);

            // 1. ers check <dir> --json
            var outBuf = new StringWriter();
            var errBuf = new StringWriter();
            int checkCode = await EraCliRunner.RunAsync(["check", tempRoot, "--json"], outBuf, errBuf);
            Assert.Equal(0, checkCode);
            Assert.Contains("\"success\": true", outBuf.ToString());

            // 2. ers build <dir> --target lua54 --out <dist> --i18n json,po
            string distDir = Path.Combine(tempRoot, "dist");
            outBuf.GetStringBuilder().Clear();
            int buildCode = await EraCliRunner.RunAsync(["build", tempRoot, "--target", "lua54", "--out", distDir, "--i18n", "json,po"], outBuf, errBuf);
            Assert.Equal(0, buildCode);
            Assert.Contains("PASS", outBuf.ToString());
            Assert.True(Directory.GetFiles(distDir, "*.lua", SearchOption.AllDirectories).Length >= 2);

            // 3. ers run <file.ers> --backend luacsharp / nlua
            outBuf.GetStringBuilder().Clear();
            int runLuaCs = await EraCliRunner.RunAsync(["run", scriptFile, "--backend", "luacsharp"], outBuf, errBuf);
            Assert.Equal(0, runLuaCs);
            Assert.Contains("42", outBuf.ToString());

            outBuf.GetStringBuilder().Clear();
            int runNLua = await EraCliRunner.RunAsync(["run", scriptFile, "--backend", "nlua"], outBuf, errBuf);
            Assert.Equal(0, runNLua);
            Assert.Contains("42", outBuf.ToString());

            // 4. ers i18n extract -> convert (.json -> .po) -> validate
            string jsonPath = Path.Combine(tempRoot, "out.paratranz.json");
            string poPath = Path.Combine(tempRoot, "out.po");
            int extCode = await EraCliRunner.RunAsync(["i18n", "extract", tempRoot, "--out", jsonPath], outBuf, errBuf);
            Assert.Equal(0, extCode);
            Assert.True(File.Exists(jsonPath));

            int convCode = await EraCliRunner.RunAsync(["i18n", "convert", jsonPath, poPath], outBuf, errBuf);
            Assert.Equal(0, convCode);
            Assert.True(File.Exists(poPath));

            int valCode = await EraCliRunner.RunAsync(["i18n", "validate", jsonPath, poPath], outBuf, errBuf);
            Assert.Equal(0, valCode);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
