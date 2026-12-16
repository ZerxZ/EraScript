using EraScript.CodeGen;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using Xunit;

namespace EraScript.Tests;

/// <summary>同一份输入分别经过 LuaCSharp 专用入口和各个通用后端，只比较宿主可见的结果。</summary>
public sealed class RuntimeContractTests
{
    private static IEnumerable<Session> Sessions()
    {
        yield return new Session(null);
        foreach (var backend in KojoStageTests.Backends()) yield return new Session(backend);
    }

    private sealed class Session(IEraLuaBackend? backend) : IDisposable
    {
        private readonly EraRuntime? _runtime = backend == null ? new EraRuntime() : null;
        private readonly EraEngine? _engine = backend == null ? null : new EraEngine(backend);
        public EraEventFilter Filter => _runtime?.EventFilter ?? _engine!.EventFilter;
        public EraCoroutineScheduler Coroutines => _runtime?.Coroutines ?? _engine!.Coroutines;
        public IEraLuaBackend Backend => _runtime?.Backend ?? _engine!.Backend;

        public async Task Load(string source, string file)
        {
            if (_runtime != null) await _runtime.ExecuteAsync(source, file);
            else await _engine!.ExecuteAsync(source, file);
        }

        public ValueTask LoadBundle(EraBundle bundle) =>
            _runtime?.LoadBundleAsync(bundle) ?? _engine!.LoadBundleAsync(bundle);

        public async Task Install(EraCompileResult compiled, string file)
        {
            if (_runtime != null)
            {
                var values = await _runtime.ExecuteCompiledAsync(compiled, file);
                if (values.Length > 0) _runtime.RegisterModule(file, values[0]);
            }
            else
            {
                var values = await _engine!.ExecuteCompiledAsync(compiled, file);
                if (values.Length > 0) _engine.RegisterModule(file, values[0]);
            }
        }

        public bool Invalidate(string file) =>
            _runtime?.InvalidateModule(file) ?? _engine!.InvalidateModule(file);

        public void ResolveWith(Func<string, string?> resolver)
        {
            if (_runtime != null) _runtime.UseModuleResolver(resolver);
            else _engine!.UseModuleResolver(resolver);
        }

        public void Mount(IEraFileSystem files)
        {
            if (_runtime != null) _runtime.UseFileSystem(files);
            else _engine!.UseFileSystem(files);
        }

        public void LimitSteps(int steps)
        {
            var limits = new EraSandboxLimits(MaxSteps: steps);
            if (_runtime != null) _runtime.UseSandboxLimits(limits);
            else _engine!.UseSandboxLimits(limits);
        }

        public ValueTask<int> Visit(bool stop = true, CancellationToken ct = default) =>
            _runtime?.InvokeEventAsync("visit", stopOnHandled: stop, ct: ct)
            ?? _engine!.InvokeEventAsync("visit", stopOnHandled: stop, ct: ct);

        public IEnumerable<string> Eligible() =>
            _runtime?.Hooks.GetEligibleHooks("Event").Select(h => h.FunctionName)
            ?? _engine!.GetEligibleHooks("Event").Select(h => h.FunctionName);

        public IEnumerable<string?> Sources() =>
            _runtime?.Hooks.GetHooks("Event").Select(h => h.SourceFile)
            ?? _engine!.GetHooks("Event").Select(h => h.SourceFile);

        public int Unregister(string file) =>
            _runtime?.Hooks.UnregisterBySourceFile(file) ?? _engine!.UnregisterHooksBySourceFile(file);

        public void Dispose()
        {
            _runtime?.Dispose();
            _engine?.Dispose();
        }
    }

    private const string Events = """
        @Event("other", priority: 100, once: true)
        function unrelated() { return true }
        @TAGS("festival")
        @Event("visit", priority: 50, once: true)
        function special() { return true }
        @Event("visit", priority: 10, once: true)
        function pass() { return false }
        @Event(event_id: "visit", once: true)
        function fallback() { return true }
        """;

    [Fact]
    public async Task DisabledAndUnrelatedHandlersRetainOnceUntilActuallyDispatched()
    {
        foreach (var session in Sessions())
        using (session)
        {
            await session.Load(Events, "visit.ers");
            session.Filter.SetEnabled("festival", false);
            Assert.Equal(["unrelated", "pass", "fallback"], session.Eligible());
            Assert.Equal(2, await session.Visit());
            Assert.Equal(0, await session.Visit());
            session.Filter.Reset();
            Assert.Equal(1, await session.Visit());
            Assert.Equal(["unrelated"], session.Eligible());
            await session.Load(Events, "again.ers");
            Assert.Equal(3, await session.Visit(stop: false));
            Assert.Equal(["unrelated", "unrelated"], session.Eligible());
        }
    }

    [Fact]
    public async Task EqualPriorityPreservesRegistrationOrderBetweenFiles()
    {
        var names = Enumerable.Range(0, 24).Select(i => $"handler{i}").ToArray();
        foreach (var session in Sessions())
        using (session)
        {
            foreach (var group in names.Chunk(12))
                await session.Load(string.Join('\n', group.Select(name =>
                    $"@Event(\"visit\", once: true)\nfunction {name}() {{ return true }}")), group[0] + ".ers");
            Assert.Equal(names, session.Eligible());
            Assert.Equal(1, await session.Visit());
            Assert.Equal(names.Skip(1), session.Eligible());
        }
    }

    [Fact]
    public async Task CancellationBeforeDispatchDoesNotConsumeOnce()
    {
        foreach (var session in Sessions())
        using (session)
        {
            await session.Load(Events, "visit.ers");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                session.Visit(ct: new CancellationToken(canceled: true)).AsTask());
            Assert.Contains("special", session.Eligible());
            Assert.Equal(1, await session.Visit());
            Assert.DoesNotContain("special", session.Eligible());
        }
    }

    [Fact]
    public async Task CachedImportAndReloadKeepHookOwnersSeparate()
    {
        const string module = """
            @Event("visit")
            function extra() { return false }
            export function enabled() { return true }
            """;
        const string root = """
            import { enabled } from "lib.ers"
            @Event("visit")
            function main() { return enabled() }
            """;
        foreach (var session in Sessions())
        using (session)
        {
            int reads = 0;
            session.ResolveWith(path =>
            {
                Assert.Equal("lib.ers", path);
                reads++;
                return module;
            });
            await session.Load(root, "first.ers");
            await session.Load(root, "second.ers");
            Assert.Equal(1, reads);
            Assert.Equal(["lib.ers", "first.ers", "second.ers"], session.Sources());
            Assert.Equal(2, await session.Visit());
            Assert.Equal(1, session.Unregister("FIRST.ers"));
            Assert.Equal(0, session.Unregister("first.ers"));
            Assert.Equal(1, session.Unregister("lib.ers"));
            Assert.Equal(["second.ers"], session.Sources());
            Assert.Equal(1, await session.Visit());
            await session.Load(module, "lib.ers");
            Assert.Equal(["second.ers", "lib.ers"], session.Sources());
        }
    }

    [Fact]
    public async Task PreinstalledModuleExportsAvoidDuplicateInitialization()
    {
        const string module = """
            @Event("visit")
            function handler() { return true }
            export function enabled() { return true }
            """;
        foreach (var session in Sessions())
        using (session)
        {
            var compiled = new EraCompiler().Compile(module, "gate.ers",
                emitOptions: EraEmitOptions.ForTarget(session.Backend.TargetLua));
            await session.Install(compiled, "gate.ers");
            session.ResolveWith(_ => throw new InvalidOperationException("Unexpected reload"));
            await session.Load("import { enabled } from \"gate.ers\"\nreturn enabled()", "main.ers");
            Assert.Equal(["gate.ers"], session.Sources());
            Assert.Equal(1, await session.Visit(stop: false));
        }
    }

    [Fact]
    public async Task ReloadInvalidatesOnlyTheChangedExportAndReinstallsItsImporter()
    {
        const string main = """
            import { enabled } from "gate.ers"
            import { check } from "other.ers"
            @Event("visit", priority: 10)
            function visit() { return enabled() && check() }
            @Event("visit")
            function fallback() { return true }
            """;
        foreach (var session in Sessions())
        using (session)
        {
            var compiled = new EraCompiler().Compile(main, "main.ers",
                emitOptions: EraEmitOptions.ForTarget(session.Backend.TargetLua));
            int reads = 0;
            bool open = false;
            session.ResolveWith(path =>
            {
                reads++;
                if (path == "other.ers") return "export function check() { return true }";
                return open ? "export function enabled() { return true }" : "export function enabled() { return false }";
            });
            await session.Install(compiled, "main.ers");
            Assert.Equal(2, await session.Visit());
            open = true;
            Assert.True(session.Invalidate("gate.ers"));
            Assert.False(session.Invalidate("gate.ers"));
            Assert.Equal(2, await session.Visit());
            Assert.Equal(2, session.Unregister("main.ers"));
            await session.Install(compiled, "main.ers");
            Assert.Equal(1, await session.Visit());
            Assert.Equal(3, reads);
        }
    }

    [Fact]
    public async Task BundleImportsResolveRelativeToTheEntryEvenWithDuplicateFileNames()
    {
        var compiler = new EraCompiler();
        EraBundleEntry Entry(string file, string source)
        {
            var result = compiler.Compile(source, file, emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua52));
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return new EraBundleEntry(file, result.FileKind, result.LuaCode, result.SourceMap);
        }
        var bundle = new EraBundle("events", LuaTarget.Lua52, [
            Entry("a/lib.ers", "export function handled() { return false }"),
            Entry("b/lib.ers", "export function handled() { return true }"),
            Entry("a/story.ers", """
                import { handled } from "./lib.ers"
                @Event("visit", priority: 10)
                function story() { return handled() }
                """),
            Entry("fallback.ers", "@Event(\"visit\")\nfunction fallback() { return true }")
        ]);
        foreach (var session in Sessions())
        using (session)
        {
            await session.LoadBundle(bundle);
            Assert.Equal(["a/story.ers", "fallback.ers"], session.Sources());
            Assert.Equal(2, await session.Visit());
            Assert.Equal(1, session.Unregister("a/story.ers"));
            Assert.Equal(["fallback.ers"], session.Sources());
            Assert.True(session.Invalidate("a/lib.ers"));
            int reads = 0;
            session.ResolveWith(_ =>
            {
                reads++;
                return "export function handled() { return false }";
            });
            await session.Load("import { handled } from \"./lib.ers\"\nreturn handled()", "alias.ers");
            Assert.Equal(0, reads);
            Assert.True(session.Invalidate("b/lib.ers"));
            await session.Load("import { handled } from \"./lib.ers\"\nreturn handled()", "reload.ers");
            Assert.Equal(1, reads);
        }
    }

    [Fact]
    public async Task VirtualImportsResolvePerDirectoryAndCacheByResolvedPath()
    {
        const string main = """
            import { value } from "./lib.ers"
            @Event("visit")
            function main() { return value() }
            """;
        const string library = """
            @Event("other")
            function extra() { return true }
            export function value() { return false }
            """;
        var files = new EraMemoryFileSystem(readOnly: true)
            .AddFile("a/lib.ers", library).AddFile("b/lib.ers", library);
        foreach (var session in Sessions())
        using (session)
        {
            session.Mount(files);
            await session.Load(main, "a/main.ers");
            await session.Load(main, "a/next.ers");
            await session.Load(main, "b/main.ers");
            Assert.Equal(["a/lib.ers", "a/main.ers", "a/next.ers", "b/lib.ers", "b/main.ers"], session.Sources());
            Assert.Equal(3, await session.Visit());
        }
    }

    [Fact]
    public async Task ImportsShareTheStepBudgetAndRestoreTheCallerForDiagnostics()
    {
        const string loop = "let i = 0\nwhile (i < 4) { i += 1 }";
        foreach (var session in Sessions())
        using (session)
        {
            session.LimitSteps(6);
            session.ResolveWith(_ => loop + "\nexport function extra() { return true }");
            var ex = await Assert.ThrowsAsync<EraSandboxLimitException>(() =>
                session.Load("import { extra } from \"lib.ers\"\n" + loop, "caller.ers"));
            Assert.Equal("caller.ers", ex.SourceFile);
            Assert.Equal(7, ex.StepsExecuted);
            await session.Load(loop, "fresh.ers");
        }
    }

    [Fact]
    public async Task HostFailureDoesNotCacheAnIncompleteModuleOrLoseTheCallingFile()
    {
        const string main = """
            import { enabled } from "gate.ers"
            @Event("visit")
            function main() { return enabled() }
            """;
        foreach (var session in Sessions())
        using (session)
        {
            int calls = 0;
            session.Backend.RegisterFunction("read_gate", (_, _) =>
            {
                if (++calls == 1) throw new InvalidOperationException("gate unavailable");
                return ValueTask.FromResult<object?>(true);
            });
            session.ResolveWith(_ => "const open = read_gate()\nexport function enabled() { return open }");
            var failure = await Record.ExceptionAsync(() => session.Load(main, "first.ers"));
            Assert.NotNull(failure);
            Assert.Equal(1, calls);
            await session.Load(main, "retry.ers");
            Assert.Equal(2, calls);
            Assert.Equal(["retry.ers"], session.Sources());
            Assert.Equal(1, await session.Visit());
        }
    }

    [Fact]
    public async Task IncludesAreExecutedEveryTimeEvenAfterAnImportIsCached()
    {
        foreach (var session in Sessions())
        using (session)
        {
            int reads = 0;
            session.ResolveWith(_ =>
            {
                reads++;
                return "@Event(\"visit\")\nfunction extra() { return true }\nexport function enabled() { return true }";
            });
            await session.Load("import { enabled } from \"lib.ers\"\nreturn enabled()", "main.ers");
            await session.Load("includes(\"lib.ers\")", "a.erc");
            await session.Load("includes(\"lib.ers\")", "b.erc");
            Assert.Equal(3, reads);
            Assert.Equal(3, await session.Visit(stop: false));
        }
    }

    [Fact]
    public async Task NullAndZeroBasedArraysSurviveTheModuleBoundary()
    {
        const string source = """
            import { first } from "lib.ers"
            @Event("visit", priority: 10)
            function read() { return first([7, 9]) == 7 && first([null]) == null }
            @Event("visit")
            function fallback() { return true }
            """;
        foreach (var session in Sessions())
        using (session)
        {
            session.ResolveWith(_ => "export function first(values: any[]): any { return values[0] }");
            await session.Load(source, "arrays.ers");
            Assert.Equal(1, await session.Visit());
        }
    }

    [Fact]
    public async Task ARealSuspendedHostCallResumesWithTheRequestedValue()
    {
        foreach (var session in Sessions())
        using (session)
        {
            if (!session.Backend.SupportsAsyncHostCalls) continue;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = session.Coroutines.Suspend<bool>("visit");
            session.Backend.RegisterFunction("wait_for_choice", async (_, _) =>
            {
                started.TrySetResult();
                return await pending.Task;
            });
            await session.Load("""
                @Event("visit", priority: 10)
                function ask() { return wait_for_choice() }
                @Event("visit")
                function fallback() { return true }
                """, "wait.ers");
            var visit = session.Visit().AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(visit.IsCompleted);
            Assert.True(pending.TryResume(true));
            Assert.Equal(1, await visit.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task PendingCallsAreOwnedByTheSessionAndCanBeCancelledByTag()
    {
        foreach (var session in Sessions())
        {
            Task<int> pending;
            using (session)
            {
                var active = session.Coroutines.Suspend<int>("visit");
                var cancelled = session.Coroutines.Suspend<int>("shop");
                pending = session.Coroutines.Suspend<int>("visit").Task;
                Assert.Equal(1, session.Coroutines.CancelAll("shop"));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Task);
                Assert.True(active.TryResume(42));
                Assert.False(active.TryResume(99));
                Assert.Equal(42, await active.Task);
                Assert.False(pending.IsCompleted);
            }
            Assert.True(pending.IsCanceled);
        }
    }
}
