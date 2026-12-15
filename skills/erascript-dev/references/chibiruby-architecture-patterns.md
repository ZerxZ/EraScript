# Engineering patterns for EraScript maintainers

These notes map ChibiRuby-inspired design ideas to the actual EraScript implementation. Source paths are relative to the upstream repository. The optional experiments at the end do not require a separate checkout.

## Incremental generation

| Concern | Implementation to inspect | Behavioral check |
| --- | --- | --- |
| Host binding | `src/EraScript.Generators/Binding/EraBindingGenerator.cs` | Bind optional arguments, cancellation and a writable host property. Verify generated signatures and table write-back |
| Configs | `src/EraScript.Generators/Config/EraConfigGenerator.cs`, `src/EraScript/Config/` | Hydrate a declaration with defaults, then set, add and remove collection entries. Check the workspace registry and LSP against the same descriptor |
| Kojo | `src/EraScript.Generators/Kojo/EraKojoGenerator.cs`, `src/EraScript/Kojo/` | Resolve a hook alias and positional argument, call an action via both install methods and inspect extracted text |
| Serialization | `src/EraScript.Generators/Serialization/EraSerializerGenerator.cs`, `src/EraScript/Serialization/EraSerialization.cs` | Round-trip a DTO with supported collections through two different VM implementations |

The four per-type generators compare their transform models by value. For binding and serialization, `EquatableList<T>` compares members in order. Never mutate a list once the transform publishes it. `EraRegistryGenerator` collects the descriptors for an explicitly selected assembly or group. `EraDiagnosticsGenerator` reports declaration errors separately. When adding a property, trace extraction, equality, descriptor construction and consumer behavior. A description-only edit may need to invalidate completion metadata even if runtime code is unchanged. Avoid retaining compiler symbols in cached models. For an incremental test, compare an unchanged build, an unrelated edit and a meaningful attribute change.

`[EraSerializable]` generates `IEraFormatter<T>` registrations through a module initializer. Check `EraFormatterRegistry.Global`, `IEraFormatterResolver` and `EraSerializer.Serialize` / `Deserialize` before adding a resolver. Config and command descriptors use explicit `RegisterToCatalog` on the consuming catalog. Bindings should stay local to the chosen host and VM.

## Async lifecycle and debugging

- `src/EraScript/Runtime/EraCoroutineScheduler.cs` owns one-shot continuations. Preserve the atomic transition and remove the slot before completing its task. Test double resume, cancellation by tag, immediate resuspension and disposal. `AwaitAsync<TState, TResult>` accepts explicit state for callbacks.
- `src/EraScript/Debugging/EraDebugger.cs` owns breakpoints, frames and pending steps. The host supplies maps and execution locations through `RegisterSourceMap` and `OnLineAsync`. Use `isLuaLine: true` only for Lua positions. Exercise a conditional stop, continue, a disconnect during pause and a subsequent line with no client.
- `EraDapServer.cs` contains `EraDapSession`, which handles transport and requests. Keep the session and execution callback connected to the same debugger. See `RoadmapV04ToV10Tests.cs` for direct tests of the core and protocol.
- `ReloadPlanner` selects files using the previous and current invalidation graphs. `ReloadSources` stages file edits. `EraHotReloadManager` calls `OnUnitRemovedAsync` for retired paths before `OnUnitReloadedAsync` for successful units. Rebuild project declarations from the host baseline and current config files. `CatalogReads` captures dependencies that are absent from explicit imports. Cached output still passes through file analysis. Source maps retain file, line, column and length. The host owns cleanup, module replacement and state migration. Ensure path tags match and avoid running duplicate hook handlers.

## Packaging and capabilities

`ers pack <dir> --out <file> --target lua52` selects C# embedding for a `.cs` suffix and binary output otherwise. To preserve registrations from a custom build use `EraBundle.FromBuildResult(build, target)`. Check `ToBytes` / `FromBytes`, entry ordering, virtual paths, maps and a real `LoadBundleAsync` call. Choose the target before emission. Setting the target field on a bundle cannot translate existing Lua code.

Keep VM capabilities opt-in. Avoid opening Lua standard libraries to satisfy a helper. Check `EraRuntimeBootstrap`, the host bridge and `UseCoreStd` first. Compiler-inserted quota checks only run in code emitted with sandbox instrumentation. Review the build path and the execution path together.

## Optional design experiments

For a measured allocation issue, compare tagged values or pre-encoded symbol keys with the existing `IEraLuaBackend` contract. Verify collisions by checking bytes and test numeric precision and reference lifetime. For a scheduler experiment, compare pooled value-task sources with existing one-shot task semantics, including cancellation and multiple consumers. For distribution tooling, test temporary-file replacement under interrupted writes before promising atomic publication. These options require implementation and measurement.
