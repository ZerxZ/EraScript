# ChibiRuby-Derived Engineering Blueprints for EraScript

Actionable pure-C# scripting engine patterns distilled from `.external/ChibiRuby` and mapped directly
to `EraScript`'s compiler, Roslyn source generator, runtime, debugger, serializer, and CLI layers.

---

## 1. Roslyn Incremental Generators & NativeAOT Rooting

**Source pattern**: `ChibiRuby.Serializer.SourceGenerator` (`ChibiRubySerializerSourceGenerator.cs`, `MRubyObjectModel.cs`) & `ChibiRuby.SourceGenerator` (`RbsGenerator.cs`).

### Mandatory Pipeline Invariants
1. **Strictly value-equatable transform models**:
   - Never return mutable `class`, `List<T>`, `ISymbol`, `SyntaxNode`, or `Compilation` from `ForAttributeWithMetadataName` / `CreateSyntaxProvider` transforms — they break Roslyn incremental caching on every keystroke.
   - Wrap collections in a `readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>` over `ImmutableArray<T>`.
   - Carry diagnostics through the cache using `LocationInfo(FilePath, TextSpan, LinePositionSpan)` + `DiagnosticInfo(Descriptor, LocationInfo?, EquatableArray<string>)` and materialize `Diagnostic.Create(...)` only inside `RegisterSourceOutput`.
   - Attach `.WithTrackingName("...")` on transform stages so incremental cache hit-rates can be unit-tested.
2. **Emit structural diagnostics instead of silently skipping**:
   - Validate `!IsPartial`, nested types, and unsupported signatures inside the transform, emitting `DiagnosticInfo` (e.g. `MustBePartial`) rather than returning `null` silently.
3. **Static NativeAOT / Trimming rooting via `[ModuleInitializer]`**:
   - Emit one assembly-level `[ModuleInitializer]` (`models.Collect().Combine(assemblyMeta)`) that eagerly invokes each generated type's static registration method (and any eager generic/collection registrations).
   - When targeting `netstandard2.0` / `netstandard2.1` hosts without `ModuleInitializerAttribute`, conditionally emit an `internal sealed class ModuleInitializerAttribute` polyfill if `compilation.GetTypeByMetadataName(...)` is null.
4. **Skip heavy disk-emitting generators during IDE design-time builds**:
   - Check `AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.DesignTimeBuild", out var dt) && dt == "true"` before writing external files (e.g., auto-emitted `.meta.lua` / `.luarc.json`).

**EraScript target**: Refactor `EraBindingGenerator.cs` mutable `TargetModel`/`MethodModel`/`PropertyModel`/`ParamModel` (`List<T>`) to value-equatable `sealed record` + `EquatableArray<T>` + `DiagnosticInfo`, and consider optional assembly-level `[ModuleInitializer]` registration for zero-reflection AOT hosts.

---

## 2. AOT-Safe Zero-Reflection Serializer / Formatter Resolution

**Source pattern**: `ChibiRuby.Serializer` (`IMRubyValueFormatter.cs`, `GeneratedResolver.cs`, `CompositeResolver.cs`).

- **O(1) dictionary-free generic dispatch**:
  ```csharp
  static class Check<T> { internal static bool Registered; }
  static class Cache<T>
  {
      internal static IEraValueFormatter<T>? Formatter;
      static Cache() { if (!Check<T>.Registered) TryFallback(typeof(T)); }
  }
  ```
- **Resolver chain**: `CompositeResolver` tries `GeneratedResolver` → `BuiltinResolver` → `PrimitiveObjectResolver` in order.
- **Zero `MakeGenericType` on AOT**: collect every member's concrete generic types (`List<Foo>`, `Dictionary<string, Bar>`, enums) in the source generator and emit eager registration statements into the static registrar.
- **Pre-encoded UTF-8 member keys**: emit `static readonly byte[] FooKeyUtf8 = [...]` per member so serialization/deserialization avoids per-call UTF-16→UTF-8 encoding.

**EraScript target**: `EraValueSerializer` for complex bidirectional C# ↔ Lua DTOs across `LuaCSharp`, `NLua`, and `MoonSharp`.

---

## 3. Zero-Boxing Tagged Values & Compile-Time UTF-8 Symbol Table

**Source pattern**: `ChibiRuby` (`MRubyValue.cs`, `Internals/TypeObjectUnion.cs`) & `ChibiRuby.SourceGenerator` (`ChibiRubySourceGenerator.cs`).

### Tagged Value Representation
- Pack immediates (`nil`, `bool`, 63-bit integer, inline `double`, interned `Symbol`) in a 64-bit `long bits` field alongside an optional managed reference (`readonly struct EraValue(long bits, object? obj)`).
- Mark hot predicates/accessors `[MethodImpl(AggressiveInlining)]`; provide implicit conversions for primitives and explicit `As<T>()` for reference payloads.
- Benefit for `EraScript`: eliminates `object?` boxing across `IEraLuaBackend` calls (`Call`, `SetTableField`, `GetGlobal`) on hot paths.

### Compile-Time FNV-1a UTF-8 Symbol Table
- Use `RegisterPostInitializationOutput` to generate a static `KnownSymbols.g.cs` for high-frequency engine/protocol keys (`__era_*`, `favor`, `traits`, `flags`, `smile`, etc.):
  - Precompute 32-bit FNV-1a hashes at compile time and emit `switch (hashCode)`.
  - **Collision safety**: inside every `case <hash>:`, always verify the full bytes with `name.SequenceEqual("..."u8)` so user identifiers with colliding 32-bit hashes can never alias a built-in symbol.

---

## 4. Zero-Closure Coroutine Scheduling & Pooled Async Signals

**Source pattern**: `ChibiRuby` (`MRubyFiberScheduler.cs`, `Internals/MultiConsumerValueTaskSource.cs`).

### Coroutine / Async Bridge Rules
1. **Zero-closure overload**: always provide `Await<TState>(TState state, Func<Runtime, TState, ValueTask<T>> body)` alongside the convenience delegate so hot paths can pass `static` lambdas with zero closure allocation.
2. **Eliminate "Resume-before-Suspend" races**: inside `Suspend()`:
   - Add the `TaskCompletionSource` to `ConcurrentDictionary<Fiber, TCS>` first (throwing `AlreadyParked` if already present).
   - Start an internal async helper whose **first statement is `await Task.Yield()`**, guaranteeing the caller's `Yield()` completes before any settlement resumes the VM frame.
3. **Atomic `TryRemove` BEFORE `TrySet*` (Critical)**:
   ```csharp
   if (blocked.TryRemove(fiber, out var tcs))
       tcs.TrySetResult(value);
   ```
   A synchronous TCS continuation can immediately resume the script and call `Suspend()` again. Removing the slot *before* settling ensures re-parking never collides with the old entry and enforces strict one-shot settlement.
4. **Lifecycle cancellation**: hold a `CancellationTokenSource` (`DisposalToken`) on the scheduler; on `Dispose()` (scene switch / hot-reload), cancel `DisposalToken` and `TrySetCanceled()` every parked entry.
5. **Pooled multi-consumer `IValueTaskSource<T>`**:
   - Pool `WaiterNode` instances wrapping `ManualResetValueTaskSourceCore<T>` in a `ConcurrentQueue<WaiterNode>`, resetting and returning in `GetResult`'s `finally`.
   - When notifying waiters, copy active nodes into an `ArrayPool<WaiterNode>.Shared` buffer **inside the lock**, clear the list, release the lock, then notify and return the rented array **outside the lock** to avoid re-entrancy deadlocks.

---

## 5. Protocol-Agnostic Debugger Core & Thin TCP DAP Server

**Source pattern**: `ChibiRuby/IMRubyDebuggerHook.cs`, `ChibiRuby.Debugger/MRubyDebugger.cs`, `ChibiRuby.Debugger.Dap/MRubyDapServer.cs`.

### Layered Architecture
- **VM Hook (`IEraDebuggerHook`)**: nullable property on runtime (`null` when no debugger attached → single null check). When attached, `OnLine(file, line)` / `OnDebuggerBreak()` must early-out immediately via:
  - `volatile int breakpointFileCount == 0 && stepRequest is null`
  - `evalInProgress` re-entrancy guard (prevents REPL/watch evaluation from re-triggering breakpoints)
  - Line-boundary deduplication (don't re-fire multiple times on the same source line).
- **Protocol-Agnostic Core (`EraDebugger`)**:
  - Cross-thread suspension pump using bounded `BlockingCollection<DebugCommand>(64)` (`EvalCommand`, `ContinueCommand`, `DisconnectCommand`), callable from any transport thread (DAP, CLI REPL, in-editor UI).
  - **Disconnect anti-hang guard (`hadAttachedClient`)**:
    - On first boot before any client connects, `debugger` / breakpoint blocks on `ManualResetEventSlim clientReady`.
    - Once a client attaches (`hadAttachedClient = true`), calling `DetachClient()` pushes `ContinueCommand.Instance` to wake any suspended frame, and subsequent stops with no attached client immediately return (no-op) so disconnecting VS Code / Rider never deadlocks the host process.
  - **Step depth tracking**: store `CallDepthAtRequest` when arming `StepIn` (`true`), `StepOver` (`depth <= target`), or `StepOut` (`depth < target`).
  - **Flexible path matching** (essential for `EraSourceMap` virtual paths vs IDE absolute paths): match in order: exact → `Path.GetFullPath` normalized → separator-boundary suffix match (`PathsLooselyEqual`).
  - **REPL Eval safety**: snapshot & restore VM call state on exception so failed watch/REPL expressions never corrupt the suspended frame.
- **Thin TCP DAP Server (`EraDapServer`)**:
  - Single sequential session per VM over `TcpListener(IPAddress.Loopback, 4711)` + `System.IO.Pipelines` (`PipeReader`/`PipeWriter`).
  - On `Dispose()`, send `terminated(restart: true)` with a bounded timeout (e.g. `500ms`) before closing the socket so IDEs cleanly auto-reconnect on hot-restart without hanging teardown.

---

## 6. Atomic Pre-Compilation CLI & Dual-Track Distribution

**Source pattern**: `ChibiRuby.Cli/Program.cs`.

- **Atomic output creation**: finish compiling and materialize the output buffer *before* calling `File.Create(outputPath)`, so compile errors never truncate or leave empty artifacts on disk.
- **Dual output formats**:
  - `--format lua` / `binary`: standard build artifacts for mods & dynamic loading.
  - `--format csharp` (`--csharp-namespace`, `--csharp-class-name`): emit compiled chunks as static C# `ReadOnlySpan<byte>` / `byte[]` (zero startup I/O, zero runtime compiler dependency for release builds).
  - `--dump`: inspect emitted Lua / AST / SourceMap / ParaTranz entries directly to stdout (`-o -`).

---

## 7. Strict Opt-In Capability Isolation

**Source pattern**: `ChibiRuby` (core pure VM) vs `ChibiRuby.NIO` (`DefineIO`, `DefineHttp`, `DefineJson`).

- Keep the core runtime completely devoid of filesystem, network, process, or host-escape primitives.
- Ship optional capabilities as physically separate opt-in assemblies/extension methods (`UseCoreStd()`, `UseWorkspace()`, future `EraScript.Runtime.IO` / `Http` / `Json`), matching EraScript's zero-Lua-stdlib sandbox invariant.
