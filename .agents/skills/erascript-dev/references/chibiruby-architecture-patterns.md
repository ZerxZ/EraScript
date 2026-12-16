# Engineering patterns for EraScript maintainers

These notes map ChibiRuby-inspired design ideas to the actual EraScript implementation. Source paths are relative to the upstream repository. The optional experiments at the end do not require a separate checkout.

## Incremental generation

| Concern | Implementation to inspect | Behavioral check |
| --- | --- | --- |
| Host binding | `src/EraScript.Generators/Binding/EraBindingGenerator.cs` | Bind optional arguments, cancellation and a writable host property. Verify generated signatures and table write-back |
| Configs | `src/EraScript.Generators/Config/` (`Extraction`, `Rules`, `Hydration`, `Descriptors`), `src/EraScript/Config/` | Hydrate a declaration with defaults, then set, add and remove collection entries. Check the workspace registry and LSP against the same descriptor |
| Kojo | `src/EraScript.Generators/Kojo/` (`Hooks`, `Libraries`, `HookEmission`, `LibraryEmission`), `src/EraScript/Kojo/` | Resolve a hook alias and positional argument, call an action via both install methods and inspect extracted text |
| Serialization | `src/EraScript.Generators/Serialization/EraSerializerGenerator.cs`, `src/EraScript/Serialization/EraSerialization.cs` | Round-trip a DTO with supported collections through two different VM implementations |

The four per-type generators compare their transform models by value. For binding and serialization, `EquatableList<T>` compares members in order. Never mutate a list once the transform publishes it. `EraRegistryGenerator` collects the descriptors for an explicitly selected assembly or group. `EraDiagnosticsGenerator` reports declaration errors separately. When adding a property, trace extraction, equality, descriptor construction and consumer behavior. A description-only edit may need to invalidate completion metadata even if runtime code is unchanged. Avoid retaining compiler symbols in cached models. For an incremental test, compare an unchanged build, an unrelated edit and a meaningful attribute change.

For a registry, keep group membership and export names in the candidate selection step. Compare the selected members and their conflicts before emitting source. A field rename can change a config descriptor while leaving the registration call intact. A conflict needs the current Roslyn location even when both exported names stay unchanged. Verify both cases with a second run of the same generator driver.

`[EraSerializable]` generates `IEraFormatter<T>` registrations through a module initializer. Check `EraFormatterRegistry.Global`, `IEraFormatterResolver` and `EraSerializer.Serialize` / `Deserialize` before adding a resolver. Config and command descriptors use explicit `RegisterToCatalog` on the consuming catalog. Bindings should stay local to the chosen host and VM.

## Async lifecycle and debugging

- `src/EraScript/Runtime/EraCoroutineScheduler.cs` owns one-shot continuations. Preserve the atomic transition and remove the slot before completing its task. Test double resume, cancellation by tag, immediate resuspension and disposal. `AwaitAsync<TState, TResult>` accepts explicit state for callbacks.
- `src/EraScript/Debugging/EraDebugger.cs` owns breakpoints, frames and pending steps. The host supplies maps and execution locations through `RegisterSourceMap` and `OnLineAsync`. Use `isLuaLine: true` only for Lua positions. Exercise a conditional stop, continue, a disconnect during pause and a subsequent line with no client.
- `EraDapServer.cs` contains `EraDapSession`, which handles transport and requests. Keep the session and execution callback connected to the same debugger. See `RoadmapV04ToV10Tests.cs` for direct tests of the core and protocol.
- `ReloadSources` stages file edits. `ReloadLayout` compares pre-merge declarations before reusing the dependency graph. `ConfigValueEdits` accepts a scalar change only when the previous schema and dependency graph are still valid. Keep inherited values and descriptor references on the full validation path. When structure changes, `ReloadPlanner` follows edges in both the previous and current graphs. Test a new import binding at the same path, then redirect it and edit the former provider. Compare diagnostics, exports, Lua and source maps against a clean build.
- Rebuild project declarations from the host baseline and current configs. `CatalogReads` captures implicit dependencies. Refresh those edges after each analysis, preserving any overlapping explicit imports. Cached Lua still passes through file analysis. `EraHotReloadManager` calls `OnUnitRemovedAsync` for retired paths before `OnUnitReloadedAsync` for successful units. The host owns cleanup, module replacement and state migration.

## Compiler and editor snapshots

- `HostTypeCatalog.SchemaBatch` collects registry changes until publication. Test that later host registrations leave previously returned registry member maps intact. Preserve declaration order when a character and a registry share a global name.
- The LSP resolves schemas through the VFS once per directory per scan. `ConfigEntitySet` preserves the position of the first declaration and the value of the last. Check a hidden edit followed by removal of the overriding declaration. Old views must keep their original values.
- `CompilationCache` stores successful results per compiler. Hold its lock only while changing the lookup table or recency list. Entry limits cap the result count. Measure memory separately for workloads with large syntax trees.

## Packaging and capabilities

`ers pack <dir> --out <file> --target lua52` selects C# embedding for a `.cs` suffix and binary output otherwise. To preserve registrations from a custom build use `EraBundle.FromBuildResult(build, target)`. Check `ToBytes` / `FromBytes`, entry ordering, virtual paths, maps and a real `LoadBundleAsync` call. Choose the target before emission. Setting the target field on a bundle cannot translate existing Lua code.

Keep VM capabilities opt-in. Avoid opening Lua standard libraries to satisfy a helper. Check `EraRuntimeBootstrap`, the host bridge and `UseCoreStd` first. Compiler-inserted quota checks only run in code emitted with sandbox instrumentation. Review the build path and the execution path together.

## Optional design experiments

For a measured allocation issue, compare tagged values or pre-encoded symbol keys with the existing `IEraLuaBackend` contract. Verify collisions by checking bytes and test numeric precision and reference lifetime. For a scheduler experiment, compare pooled value-task sources with existing one-shot task semantics, including cancellation and multiple consumers. For distribution tooling, test temporary-file replacement under interrupted writes before promising atomic publication. These options require implementation and measurement.
