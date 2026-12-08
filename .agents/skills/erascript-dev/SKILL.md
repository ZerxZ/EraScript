---
name: erascript-dev
description: >
  Develop and maintain the EraScript compiler, type checker, Lua code generator, Roslyn
  source generator (EraScript.Generators), EraWorkspace, localization codecs, and pluggable
  Lua VM backends (LuaCSharp / NuLua / NLua / MoonSharp) inside the EraScript repository. Use when
  adding new .ers / .erc / .erk language features, diagnostics, LuaTarget dialects, IEraLuaBackend
  adapters, LSP/DAP features, or fixing compiler/emitter/generator bugs. Not for writing game .ers
  scripts or binding game APIs (`erascript`).
---

# EraScript Compiler & Runtime Development

Maintainer runbook for the standalone `EraScript` repository (`C:\RiderProject\EraScript`).

## Architectural Invariants (Non-Negotiable)

1. **Zero engine or game coupling**: never reference `Godot.*`, `UnityEngine.*`, or game-specific
   namespaces (`EgoPro.*`). Keep `EraScript` / `EraScript.Runtime.*` pure .NET 10 and
   `EraScript.Generators` pure `netstandard2.0`.
2. **Zero Lua stdlib exposure**: every VM backend (`EraRuntime`, `LuaCSharpBackend`,
   `NLuaBackend`, `MoonSharpBackend`) must strip `os`, `io`, `debug`, `package`, `require`,
   `dofile`, `loadfile`, `string`, `table`, `math`. Only minimal safe primitives
   (`setmetatable`, `getmetatable`, `next`, `type`) may remain for `__era_*` intrinsics.
3. **Zero-reflection single source of truth**: add new runtime modules, host types, serializers, `.erc` config schemas, or `.erk` kojo hooks/directives/stage commands via `[EraModule]` / `[EraGlobal]` / `[EraHostType]` / `[EraSerializable]` / `[EraConfig]` / `[EraKojoHook]` / `[EraKojoLibrary]` in `EraScript.Generators` instead of duplicating manual `LuaFunction` wrappers, `.erc`/`.erk` desugar & keyword tables, AST hydration `switch` blocks, grammar regex lists, and `HostTypeCatalog` / LSP entries.
4. **0 warnings, 0 errors**: `Directory.Build.props` sets `<Nullable>enable</Nullable>` and
   `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

## Compiler Pipeline & Source Map (SRP Modularized)

| Stage | Primary Files | Key Responsibilities |
| :--- | :--- | :--- |
| 1. Lexer | `src/EraScript/Lexing/EraToken.cs`, `EraLexer.cs` | `ReadOnlySpan<char>` tokenization, `SourceSpan`, `BuiltInConfigKinds` (domain metadata only — zero `.erc` lexer keywords!), `ERA001`–`ERA005` |
| 2. AST | `src/EraScript/Ast/AstNodes.cs`, `EraFileKind.cs` | Immutable `sealed record` AST nodes (`DefaultsDecl` with `TargetKind`/`ResetInherited`, `ConfigEntry`, etc.) + three-file role model |
| 3. Parser | `src/EraScript/Parsing/EraParser.cs`, `ErcXmakeDesugarer.cs`, `EraParser.Recovery.cs`, `ErkKojoParser.cs` (+ `Directives`, `Scanning`), `src/EraScript/Config/` (`EraBuiltInConfigs.cs`, `EraConfigDescriptors.cs`), `src/EraScript/Kojo/` (`EraBuiltInKojo.cs`, `EraKojoDescriptors.cs`) | Pidgin combinators for `.ers`/`.erc`, table-driven `[EraConfig]` Xmake `.erc` desugaring (legacy brace `.erc` abolished!), multi-error recovery, and table-driven `[EraKojoHook]`/`[EraKojoLibrary]` `.erk` kojo frontend |
| 4. Semantics | `src/EraScript/Semantics/EraType.cs`, `HostTypeCatalog.cs` (+ `ConfigSchema`), `EraTypeChecker.cs` (+ `Declarations`, `Statements`, `Expressions`, `Calls`, `Configs`), `ComptimeEvaluator.cs` | Gradual type inference, `[EraConfig]`/`[EraKojoLibrary]`-driven schema export & validation (`ERA222`/`ERA228`/`ERA229`), flow narrowing, `Result<T, E>`, `#assert`/`#run`/`#complete`/`#through`, boundary enforcement (`ERA217`–`ERA219`) |
| 5. Localization | `src/EraScript/Localization/ParaTranzExtractor.cs`, `LocalizationFormats.cs` | AST dialogue/config (`labels` + `${expr}` templates) extraction, round-trip ParaTranz JSON / PO / CSV / TSV / Godot CSV (`ERA302`–`ERA303`) |
| 6. CodeGen & LuaInterop | `src/EraScript/CodeGen/LuaEmitter.cs` (+ `Declarations`, `Statements`, `Expressions`), `SourceMap.cs`, `src/EraScript/LuaInterop/LuaAnnotationLoader.cs` (+ `Inference`, `SyntaxUtils`) | 6-target Lua emission, O(1) `switch`/`match` dispatch tables, 200-local spill, Unicode SourceMap demangling, EmmyLua/LuaLS & `.luarc.json` interop |
| 7. Workspace | `src/EraScript/Workspace/EraWorkspaceModels.cs`, `EraWorkspace.cs` (+ `Dependencies`, `ConfigDefaults`), `src/EraScript.Runtime/Workspace/EraBuildDslGlobals.cs` (+ `Execution`) | Isolated workspaces, `CheckAsync()`, DAG topological sort, directory `_defaults.erc` auto-include & `extends` resolution, `build.ers` DSL |
| 8. LSP & Grammars | `src/EraScript.Lsp/Grammars/EraGrammarSpec.cs` (single source for TextMate/CodeMirror/highlight.js), `Services/EraLspFeatures.cs` (+ `Completion`, `Navigation`, `TypeResolution`, `LookupAndUtils`), `EraLspWorkspace.cs` (+ `Indexing`, `Analysis`) | Single-source 3-editor grammar generation & `[EraConfig]`/`[EraKojo*]`-driven modular LSP language services |
| 9. Generators & Runtimes | `src/EraScript.Generators/` (`EraBindingGenerator.cs`, `EraSerializerGenerator.cs`, `EraConfigGenerator.cs`, `EraKojoGenerator.cs`), `src/EraScript/Runtime/` (`IEraLuaBackend`, `EraEngine`, `EraRuntimeBootstrap`, `EraRuntimeHelpers`, `EraFlowPrimitives`), `EraScript.Runtime.*` (`LuaCSharp`, `NuLua`, `NLua`, `MoonSharp`) | Zero-reflection Roslyn bindings, serializers, `.erc` config & `.erk` kojo desugar/hydration generators, shared runtime helpers, `Flow` stage loop, 4 sandboxed Lua VM backends |

## Workflow for Adding a Language Feature

1. **Design check**: verify the feature does not break zero-Lua-stdlib, zero-mandatory-types,
   or 6-target Lua emission (`Lua51` has no `goto`; `Lua54` emits `<const>`; `Luau` supports
   native `continue`, compound assignments, and inline `if..then..else`).
2. **Update in strict pipeline order**:
   - `EraToken.cs` & `EraLexer.cs` (only if new tokens/keywords are required; keep context keywords
     like `item`/`flag`/`location` usable as identifiers!).
   - `AstNodes.cs` (add immutable `sealed record` nodes with `SourceSpan`).
   - `EraParser.cs` (beware `<T>` vs `<` less-than ambiguity: only commit generic type args via
     `Try(...)` when followed by `(` or type context).
   - `EraType.cs` & `EraTypeChecker.cs` (update inference, `ExprTypes`, `TypeHints`, diagnostics).
   - `LuaEmitter.cs` (ensure `Map<K, V>` does not get `+1` array shift; ensure constrained generic
     parameters and interface receivers emit `obj:method(...)` colon dispatch; preserve `defer`
     LIFO semantics on early `return`/`break`/`continue`).
   - `EraRuntimeBootstrap.cs` / `EraRuntime.cs` (if a new `__era_*` intrinsic is needed, add it to
     **both** `EraRuntime` and `EraRuntimeBootstrap` so all 3 VM backends stay in parity!).
3. **Add tests across the test matrix (`tests/EraScript.Tests/`)**:
   - Parser/AST unit test (`LexerAndParserTests.cs`),
   - TypeChecker positive + diagnostic test (`TypeCheckerTests.cs` / `GenericsAndInferenceTests.cs`),
   - Cross-VM execution test (`LuaCSharpBackend`, `NLuaBackend(Lua54)`, `MoonSharpBackend(Lua51/52)`)
     in `MultiBackendAndLuaTargetTests.cs` or `GenericsAndInferenceTests.cs`.
4. **Update docs & sync `skills/`**: keep `README.md`, `README.en.md`, `docs/*.md`,
   top-level `skills/`, and `.agents/skills/` in sync (and regenerate grammars via
   `dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars` whenever
   keywords, directives, or built-in types change).
5. **Verify**:
   ```powershell
   dotnet test C:\RiderProject\EraScript\tests\EraScript.Tests\EraScript.Tests.csproj --verbosity minimal
   dotnet build C:\RiderProject\EraScript\EraScript.sln --verbosity minimal
   ```

## Common Pitfalls

- **Single-source `__era_*` intrinsics**: `EraRuntimeBootstrap.PureLuaIntrinsicNames` (19),
  `HostBridgeIntrinsicNames` (9), and `AllIntrinsicNames` (28) are the single source of truth shared
  by `EraRuntime` (via `LuaCSharpBackend.InstallMinimalSafePrimitives` + `PureLuaIntrinsicsChunk`)
  and every `IEraLuaBackend` (`LuaCSharpBackend`, `NuLuaBackend`, `NLuaBackend`, `MoonSharpBackend`).
  Never duplicate `__era_*` implementations back into `EraRuntime.cs`!
- **`EraScript.Generators` target framework**: it targets `netstandard2.0`. Do not use .NET 6+
  BCL APIs (like `FrozenDictionary`, `string.Split` overloads unavailable in `netstandard2.0`,
  or `Range`/`Index` unless polyfilled) inside `src/EraScript.Generators/`.
- **Roslyn incremental cache busting**: never pass mutable `class`, `List<T>`, `ISymbol`,
  `SyntaxNode`, or `Compilation` across `IIncrementalGenerator` transform outputs. Use value-equatable
  `sealed record` models + `EquatableArray<T>` + `LocationInfo`/`DiagnosticInfo` + `.WithTrackingName(...)`.
  For disk-emitting generators, skip when `build_property.DesignTimeBuild == "true"`.
- **Coroutine re-park race & debugger host deadlock**: in async schedulers, remove the parked slot
  (`TryRemove`) *before* settling `TaskCompletionSource` (sync continuations may immediately re-park);
  in debugger cores, track `hadAttachedClient` so detaching an IDE wakes the VM and turns future
  `debugger` stops into no-ops instead of deadlocking the host thread.
- **Cache invalidation**: `EraCompiler` caches results keyed by `(filePath, Target, EmitLua54ConstAttributes, SHA256(source))`. If you add new emit options, include them in `ComputeCacheKey`.
- **Generic call vs comparison**: `a < b && c > d` must never be misparsed as generic call `a<b ...>`.
  Always guard generic argument parsing with `Try(...)` and explicit call/type delimiters.

## Reference Blueprints & Sibling Skills

Load [references/chibiruby-architecture-patterns.md](./references/chibiruby-architecture-patterns.md)
when working on:
- **Roslyn incremental generators & AOT rooting** (`EraScript.Generators`, `EquatableArray<T>`, `[ModuleInitializer]`)
- **Zero-boxing values & compile-time UTF-8 symbol tables** (`EraValue`, FNV-1a + `SequenceEqual` guard)
- **Zero-allocation async / coroutine scheduling** (`Await<TState>`, one-shot continuation, pooled `IValueTaskSource`)
- **Protocol-agnostic debugger core & TCP DAP server** (`EraDebugger`, `BlockingCollection`, `hadAttachedClient`, path matching)
- **Zero-reflection AOT serializer & pre-compilation CLI** (`Cache<T>`, atomic CLI output, embedded `ReadOnlySpan<byte>`)

Also consult sibling skills when designing language/DSL changes:
- `xmake-dsl-design` — Xmake-style declarative DSL principles for `build.ers` and `.erc`.
- `era-game-architecture` — anti-ork-tech guardrails, lean 6-kind English-only `.erc`, and 3-mode `talent`.
