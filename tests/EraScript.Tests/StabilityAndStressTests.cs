using EraScript.CodeGen;
using EraScript.FileSystem;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

/// <summary>
/// 长周期稳定性、缓存有界驻留、异常恢复、大规模工程并发与全后端一致性压力测试。
/// </summary>
public sealed class StabilityAndStressTests
{
    [Fact]
    public async Task HotReload_LongRunningChurnWithFaultInjection_KeepsBoundedCacheAndZeroHookLeaks()
    {
        var compiler = new EraCompiler
        {
            CacheCapacity = 24,
            CacheByteCapacity = 512 * 1024,
        };

        var vfs = new EraMemoryFileSystem(readOnly: false)
            .AddFile("data/items.erc", "item(\"tea\")\n    set_name(\"星光红茶\")\n    set_price(10)")
            .AddFile("scripts/math.ers", "export function calc(x: int): int { return x + 1 }")
            .AddFile("scripts/hook.ers", """
                import { calc } from "./math.ers"
                @Event("tick")
                function on_tick(): bool {
                    last_value = calc(1)
                    return true
                }
                """);

        using var runtime = new EraRuntime().UseFileSystem(vfs);
        using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua52)).UseFileSystem(vfs);

        var manager = new EraHotReloadManager(compiler, LuaTarget.Lua52)
        {
            OnUnitRemovedAsync = (path, _) =>
            {
                runtime.Hooks.UnregisterBySourceFile(path);
                runtime.InvalidateModule(path);
                engine.UnregisterHooksBySourceFile(path);
                engine.InvalidateModule(path);
                return ValueTask.CompletedTask;
            },
            OnUnitReloadedAsync = async (path, compiled, ct) =>
            {
                runtime.Hooks.UnregisterBySourceFile(path);
                runtime.InvalidateModule(path);
                var rtVals = await runtime.ExecuteCompiledAsync(compiled, path, ct);
                if (rtVals.Length > 0) runtime.RegisterModule(path, rtVals[0]);

                engine.UnregisterHooksBySourceFile(path);
                engine.InvalidateModule(path);
                var engVals = await engine.ExecuteCompiledAsync(compiled, path, ct);
                if (engVals.Length > 0) engine.RegisterModule(path, engVals[0]);
            }
        };

        manager.SetFile("data/items.erc", "item(\"tea\")\n    set_name(\"星光红茶\")\n    set_price(10)");
        manager.SetFile("scripts/math.ers", "export function calc(x: int): int { return x + 1 }");
        manager.SetFile("scripts/hook.ers", """
            import { calc } from "./math.ers"
            @Event("tick")
            function on_tick(): bool {
                last_value = calc(1)
                return true
            }
            """);

        var initial = await manager.BuildInitialAsync();
        Assert.True(initial.Success, string.Join("\n", initial.Diagnostics));

        // 连续 120 轮混合变更：正常标量编辑、跨模块修改、注入语法/类型错误后恢复、增删重命名
        for (int round = 1; round <= 120; round++)
        {
            if (round % 15 == 0)
            {
                // 注入语法错误，确认失败后不破坏既有运行时钩子且下次编辑可完整恢复
                var broken = await manager.ApplyChangeAsync("scripts/math.ers", "export function calc(x: int): int { return ");
                Assert.False(broken.Success);
            }

            string ercSrc = $"item(\"tea\")\n    set_name(\"星光红茶 v{round}\")\n    set_price({10 + round})";
            string mathSrc = $"export function calc(x: int): int {{ return x + {round} }}";
            vfs.AddFile("data/items.erc", ercSrc);
            vfs.AddFile("scripts/math.ers", mathSrc);
            manager.SetFile("data/items.erc", ercSrc);
            manager.SetFile("scripts/math.ers", mathSrc);
            var step = await manager.ApplyChangesAsync();
            Assert.True(step.Success, $"第 {round} 轮恢复失败: {string.Join("\n", step.Diagnostics)}");

            if (round % 20 == 0)
            {
                string tempPath = $"scripts/ephemeral_{round}.ers";
                var added = await manager.ApplyChangeAsync(tempPath, $"@Event(\"tick\")\nfunction temp_{round}(): bool {{ return false }}");
                Assert.True(added.Success, string.Join("\n", added.Diagnostics));
                Assert.Equal(2, runtime.Hooks.GetHooks("Event").Count);
                Assert.Equal(2, engine.GetHooks("Event").Count);

                manager.RemoveFile(tempPath);
                var removed = await manager.ApplyChangesAsync();
                Assert.True(removed.Success, string.Join("\n", removed.Diagnostics));
                Assert.Contains(tempPath, removed.RemovedFiles);
            }

            // 缓存容量与估算字节预算始终受控
            Assert.InRange(compiler.CacheEntryCount, 0, compiler.CacheCapacity);
            Assert.InRange(compiler.EstimatedCacheBytes, 0, compiler.CacheByteCapacity);

            // 两套运行时均无钩子泄漏，且执行结果严格一致
            Assert.Single(runtime.Hooks.GetHooks("Event"));
            Assert.Single(engine.GetHooks("Event"));
            Assert.Equal(1, await runtime.InvokeEventAsync("tick"));
            Assert.Equal(1, await engine.InvokeEventAsync("tick"));
            Assert.Equal(1 + round, Convert.ToInt32(runtime.GetGlobal("last_value").Read<double>()));
            Assert.Equal(1 + round, Convert.ToInt32(engine.Backend.GetGlobal("last_value")));
        }
    }

    [Fact]
    public async Task AllBackends_SustainedSandboxRecovery_HostFaultRecovery_AndStateParity()
    {
        IEraLuaBackend[] engineBackends =
        [
            new LuaCSharpBackend(),
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(),
            NuLuaBackend.CreateLua54(),
            NuLuaBackend.CreateLuau(),
        ];

        // 1. EraRuntime 同步/异步挂起、沙箱越界恢复、宿主异常恢复与状态一致
        using (var rt = new EraRuntime())
        {
            await VerifyRuntimeStressAsync(rt);
        }

        // 2. 五种 IEraLuaBackend 后端全量一致性与故障恢复
        foreach (var backend in engineBackends)
        {
            using (backend)
            using (var engine = new EraEngine(backend))
            {
                await VerifyEngineStressAsync(engine);
            }
        }
    }

    private static async Task VerifyRuntimeStressAsync(EraRuntime rt)
    {
        rt.UseSandboxLimits(new EraSandboxLimits(MaxSteps: 200));
        rt.SetCharacter("mei", new Lua.LuaTable());
        rt.Backend.RegisterFunction("host_fail", (_, _) => throw new InvalidOperationException("simulated_host_boom"));
        rt.Backend.RegisterFunction("host_wait", async (args, ct) =>
        {
            var cont = rt.Coroutines.Suspend<int>("stress");
            Assert.True(cont.TryResume(Convert.ToInt32(args[0]) + 10));
            return await cont.Task.WaitAsync(ct);
        });

        await rt.LoadKojoAsync("""
            @STATE counter = 0
            @TALK
            @KOJO step
                @SET counter = counter + 1
            """, "stress.erk");

        for (int i = 1; i <= 25; i++)
        {
            // 触发沙箱步数超限，随后立即恢复正常执行
            await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
                await rt.ExecuteAsync("let s = 0\nwhile (true) { s = s + 1 }", $"loop_{i}.ers"));

            // 触发宿主异常，随后立即恢复正常执行
            var hostErr = await Record.ExceptionAsync(async () =>
                await rt.ExecuteAsync("host_fail()", $"boom_{i}.ers"));
            Assert.NotNull(hostErr);

            // 正常异步挂起 + 状态递增 + 快照恢复
            var (_, waited) = await rt.ExecuteAsync($"return host_wait({i})", $"ok_{i}.ers");
            Assert.Equal(i + 10, Convert.ToInt32(waited[0].Read<double>()));
            await rt.Hooks.InvokeAsync(rt.State, "Talk");
            Assert.Equal(i, Convert.ToInt32(rt.StoryState.Capture()["counter"]));
        }

        var snap = rt.StoryState.Capture();
        rt.StoryState.Reset();
        Assert.Equal(0, Convert.ToInt32(rt.StoryState.Capture()["counter"]));
        rt.StoryState.Restore(snap);
        Assert.Equal(25, Convert.ToInt32(rt.StoryState.Capture()["counter"]));
        Assert.Equal(0, rt.Coroutines.CancelAll("stress"));
    }

    private static async Task VerifyEngineStressAsync(EraEngine engine)
    {
        engine.UseSandboxLimits(new EraSandboxLimits(MaxSteps: 200));
        engine.SetCharacter("mei", engine.Backend.CreateTable());
        engine.Backend.RegisterFunction("host_fail", (_, _) => throw new InvalidOperationException("simulated_host_boom"));
        if (engine.Backend.SupportsAsyncHostCalls)
        {
            engine.Backend.RegisterFunction("host_wait", async (args, ct) =>
            {
                var cont = engine.Coroutines.Suspend<int>("stress");
                Assert.True(cont.TryResume(Convert.ToInt32(args[0]) + 10));
                return await cont.Task.WaitAsync(ct);
            });
        }

        await engine.LoadKojoAsync("""
            @STATE counter = 0
            @TALK
            @KOJO step
                @SET counter = counter + 1
            """, "stress.erk");

        for (int i = 1; i <= 25; i++)
        {
            await Assert.ThrowsAsync<EraSandboxLimitException>(async () =>
                await engine.ExecuteAsync("let s = 0\nwhile (true) { s = s + 1 }", $"loop_{i}.ers"));

            var hostErr = await Record.ExceptionAsync(async () =>
                await engine.ExecuteAsync("host_fail()", $"boom_{i}.ers"));
            Assert.NotNull(hostErr);

            if (engine.Backend.SupportsAsyncHostCalls)
            {
                var (_, waited) = await engine.ExecuteAsync($"return host_wait({i})", $"ok_{i}.ers");
                Assert.Equal(i + 10, Convert.ToInt32(waited[0]));
            }
            else
            {
                var (_, calc) = await engine.ExecuteAsync($"return {i} + 10", $"ok_{i}.ers");
                Assert.Equal(i + 10, Convert.ToInt32(calc[0]));
            }

            await engine.InvokeHooksAsync("Talk");
            Assert.Equal(i, Convert.ToInt32(engine.StoryState.Capture()["counter"]));
        }

        var snap = engine.StoryState.Capture();
        engine.StoryState.Reset();
        Assert.Equal(0, Convert.ToInt32(engine.StoryState.Capture()["counter"]));
        engine.StoryState.Restore(snap);
        Assert.Equal(25, Convert.ToInt32(engine.StoryState.Capture()["counter"]));
        Assert.Equal(0, engine.Coroutines.CancelAll("stress"));
    }

    [Fact]
    public async Task LargeScaleMixedProject_BuildsPacksLoadsBundle_AndConvergesUnderConcurrentLspChurn()
    {
        var dir = Directory.CreateTempSubdirectory("EraScript.ScaleStress.");
        try
        {
            var ws = EraWorkspace.Create("scale_stress", new EraWorkspaceOptions { TargetLua = LuaTarget.Lua52 });
            string dataDir = Path.Combine(dir.FullName, "data");
            string scriptDir = Path.Combine(dir.FullName, "scripts");
            string kojoDir = Path.Combine(dir.FullName, "kojo");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(scriptDir);
            Directory.CreateDirectory(kojoDir);

            // 构造 160 份混合项目（40 .erc + 80 .ers + 40 .erk）
            string baseScriptPath = Path.Combine(scriptDir, "core.ers");
            const string baseScript = "export function shared_scale(v: int): int { return v * 2 }";
            await File.WriteAllTextAsync(baseScriptPath, baseScript);
            ws.AddBuildString("scripts/core.ers", baseScript);

            for (int i = 0; i < 40; i++)
            {
                string erc = $"item(\"item_{i}\")\n    set_name(\"道具 {i}\")\n    set_price({i + 1})";
                await File.WriteAllTextAsync(Path.Combine(dataDir, $"item_{i}.erc"), erc);
                ws.AddBuildString($"data/item_{i}.erc", erc);
            }

            for (int i = 0; i < 79; i++)
            {
                string ers = $"import {{ shared_scale }} from \"./core.ers\"\nexport const val_{i} = shared_scale({i + 1})";
                await File.WriteAllTextAsync(Path.Combine(scriptDir, $"mod_{i}.ers"), ers);
                ws.AddBuildString($"scripts/mod_{i}.ers", ers);
            }

            for (int i = 0; i < 40; i++)
            {
                string erk = $"@FILE_TAGS(\"stress\")\n@TEXT line_{i}: 第 {i} 章静态台词\n@KOJO ch_{i}\n    > 第 {i} 章旁白。";
                await File.WriteAllTextAsync(Path.Combine(kojoDir, $"ch_{i}.erk"), erk);
                ws.AddBuildString($"kojo/ch_{i}.erk", erk);
            }

            // 1. 全量编译 + EraBundle v4 打包 + 二进制往返 + 零解析装载
            var build = await ws.BuildAsync();
            Assert.True(build.Success, string.Join("\n", build.Diagnostics.Take(5)));
            Assert.Equal(160, build.Units.Count);

            byte[] bytes = EraBundle.FromBuildResult(build, LuaTarget.Lua52).ToBytes();
            var bundle = EraBundle.FromBytes(bytes);
            Assert.Equal(160, bundle.Entries.Count);

            using var rt = new EraRuntime();
            await rt.LoadBundleAsync(bundle);
            Assert.Equal(40, rt.Configs.GetByKind("item").Count);

            using var nluaEngine = new EraEngine(new NLuaBackend(LuaTarget.Lua52));
            await nluaEngine.LoadBundleAsync(bundle);
            Assert.Equal(40, nluaEngine.Configs.Count);

            // 2. LSP 并发扫描取消 + 连续编辑 + 并发引用查询最终收敛
            var lsp = new EraLspWorkspace();
            await lsp.SetWorkspaceRootsAsync([dir.FullName]);
            Assert.Equal(40, lsp.Items.Count);

            var features = new EraLspFeatures(lsp);
            string baseUri = EraLspWorkspace.FilePathToUri(baseScriptPath);
            string consumerPath = Path.Combine(scriptDir, "mod_0.ers");
            string consumerUri = EraLspWorkspace.FilePathToUri(consumerPath);
            lsp.OpenDocument(baseUri, baseScript);
            lsp.OpenDocument(consumerUri, await File.ReadAllTextAsync(consumerPath));

            var writerTask = Task.Run(() =>
            {
                for (int i = 1; i <= 40; i++)
                {
                    lsp.UpdateDocument(consumerUri, $"import {{ shared_scale }} from \"./core.ers\"\nexport const val_0 = shared_scale({i})");
                }
            });

            var readerTasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < 15; i++)
                {
                    var doc = lsp.AnalyzeDocument(baseUri);
                    Assert.NotNull(doc);
                    using var cts = new CancellationTokenSource();
                    if ((worker + i) % 5 == 0) cts.Cancel();
                    try
                    {
                        var refs = features.GetReferences(doc!, new LspPosition(0, 18), includeDeclaration: true, cts.Token);
                        Assert.True(refs.Count >= 1);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            })).ToArray();

            await Task.WhenAll([writerTask, .. readerTasks]);

            // 最终稳定态精确命中：1 处导出 + 79 个模块 * (1 import + 1 call) = 159 处引用
            var finalDoc = lsp.AnalyzeDocument(baseUri)!;
            var finalRefs = features.GetReferences(finalDoc, new LspPosition(0, 18), includeDeclaration: true);
            Assert.Equal(159, finalRefs.Count);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
