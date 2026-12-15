---
name: erascript-dev
description: >
  Maintain the upstream EraScript compiler, Roslyn generators, workspaces, LSP and Lua
  backends. Use for language changes, diagnostics, emitter, runtime or tooling bugs in the
  EraScript source repository.
---

# EraScript Compiler & Runtime Development

Run commands from the root of the standalone EraScript checkout.

## Architectural Invariants (Non-Negotiable)

1. **Zero engine or game coupling**: never reference `Godot.*`, `UnityEngine.*`, or game-specific
   namespaces (`EgoPro.*`). Keep `EraScript` / `EraScript.Runtime.*` pure .NET 10 and
   `EraScript.Generators` pure `netstandard2.0`.
2. **Zero Lua stdlib exposure**: every VM backend (`EraRuntime`, `LuaCSharpBackend`, `NuLuaBackend`,
   `NLuaBackend`, `MoonSharpBackend`) must strip `os`, `io`, `debug`, `package`, `require`,
   `dofile`, `loadfile`, `string`, `table`, `math`. Only minimal safe primitives
   (`setmetatable`, `getmetatable`, `next`, `type`) may remain for `__era_*` intrinsics.
3. **Zero-reflection single source of truth**: add new runtime modules, host types, serializers, `.erc` config schemas, or `.erk` kojo hooks/directives/stage commands via `[EraModule]` / `[EraGlobal]` / `[EraHostType]` / `[EraSerializable]` / `[EraConfig]` / `[EraKojoHook]` / `[EraKojoLibrary]` in `EraScript.Generators` instead of duplicating manual `LuaFunction` wrappers, `.erc`/`.erk` desugar & keyword tables, AST hydration `switch` blocks, grammar regex lists, and `HostTypeCatalog` / LSP entries.
4. **0 warnings, 0 errors**: `Directory.Build.props` sets `<Nullable>enable</Nullable>` and
   `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

## Design priorities

Favor single responsibility, readability and modular design. Start from the behavior being changed and identify the module that owns it. Keep the public entry point easy to follow. Use descriptive names, explicit options and comments that explain ordering or state ownership. Keep related behavior together. Extract an interface when a real implementation boundary calls for one.

Read the module map in `docs/REFACTORING.md`. Review a change by tracing one ordinary scenario and one failure through public entry points. File counts and line counts are secondary to whether a rule can change independently.

## Compiler Pipeline & Source Map (SRP Modularized)

| Stage | Primary Files | Key Responsibilities |
| :--- | :--- | :--- |
| 1. Lexer | `src/EraScript/Lexing/EraToken.cs`, `EraLexer.cs` | `ReadOnlySpan<char>` tokenization, `SourceSpan`, `BuiltInConfigKinds` (domain metadata only — zero `.erc` lexer keywords!), `ERA001`–`ERA005` |
| 2. AST | `src/EraScript/Ast/AstNodes.cs`, `EraFileKind.cs` | Immutable `sealed record` AST nodes (`DefaultsDecl` with `TargetKind`/`ResetInherited`, `ConfigEntry`, etc.) + three-file role model |
| 3. Parser | `src/EraScript/Parsing/EraParser.cs`, `ErcXmakeDesugarer.cs`, `EraParser.Recovery.cs`, `ErkKojoParser.cs` (+ `Directives`, `Scanning`), `src/EraScript/Config/` (`EraBuiltInConfigs.cs`, `EraConfigDescriptors.cs`), `src/EraScript/Kojo/` (`EraBuiltInKojo.cs`, `EraKojoDescriptors.cs`) | Pidgin combinators for `.ers`/`.erc`, table-driven `[EraConfig]` Xmake `.erc` desugaring (legacy brace `.erc` abolished!), multi-error recovery, and table-driven `[EraKojoHook]`/`[EraKojoLibrary]` `.erk` kojo frontend |
| 4. Semantics | `src/EraScript/Semantics/EraType.cs`, `HostTypeCatalog.cs` (+ `ConfigSchema`), `EraTypeChecker.cs` (+ `Declarations`, `Statements`, `Expressions`, `Calls`, `Configs`), `ComptimeEvaluator.cs` | Gradual type inference, `[EraConfig]`/`[EraKojoLibrary]`-driven schema export & validation (`ERA222`/`ERA228`/`ERA229`), flow narrowing, `Result<T, E>`, `#assert`/`#run`/`#complete`/`#through`, boundary enforcement (`ERA217`–`ERA219`) |
| 5. Localization | `src/EraScript/Localization/ParaTranzExtractor.cs`, `LocalizationFormats.cs` | AST dialogue/config (`labels` + `${expr}` templates) extraction, round-trip ParaTranz JSON / PO / CSV / TSV / Godot CSV (`ERA302`–`ERA303`) |
| 6. CodeGen & LuaInterop | `src/EraScript/CodeGen/LuaEmitter.cs` (+ `Declarations`, `Statements`, `Expressions`), `SourceMap.cs`, `src/EraScript/LuaInterop/LuaAnnotationLoader.cs` (+ `Inference`, `SyntaxUtils`) | 6-target Lua emission, O(1) `switch`/`match` dispatch tables, 200-local spill, Unicode SourceMap demangling, EmmyLua/LuaLS & `.luarc.json` interop |
| 7. Workspace | `src/EraScript/Workspace/EraWorkspaceModels.cs`, `EraWorkspace.cs`, `SourceBatch.cs`, `Build/`, `Configuration/`, `Dependencies/`, `HotReload/`, `src/EraScript.Runtime/Workspace/EraBuildDslGlobals.cs` (+ `Execution`) | Isolated workspaces, `CheckAsync()`, DAG topological sort, directory `_defaults.erc` auto-include & `extends` resolution, `build.ers` DSL |
| 8. LSP & Grammars | `src/EraScript.Lsp/Grammars/EraGrammarSpec.cs`, `Services/EraLspFeatures.cs`, `Services/Configuration/`, `Services/Kojo/`, `Services/Scripting/`, `Services/Modules/`, `Services/Compatibility/` | Keep per-document queries, project indexing, C# source inference and static grammar generation separate |
| 9. Generators & Runtimes | `src/EraScript.Generators/` (`Binding/`, `Serialization/`, `Config/`, `Kojo/`, `Registry/`, `Diagnostics/`, `Common/`), `src/EraScript/Runtime/` (`IEraLuaBackend`, `EraEngine`, `EraRuntimeBootstrap`, `EraRuntimeHelpers`, `EraFlowPrimitives`), `EraScript.Runtime.*` (`LuaCSharp`, `NuLua`, `NLua`, `MoonSharp`) | Zero-reflection Roslyn bindings, serializers, `.erc` config & `.erk` kojo desugar/hydration generators, shared runtime helpers, `Flow` stage loop, 4 sandboxed Lua VM backends |

## Follow the changed contract

### Configs and kojo

For static dialogue, follow `EraKojoDirectiveKind.TextBlock` from `EraBuiltInKojo` to `ErkKojoParser.Text.cs` and `KojoTextDecl`. Keep `EraCompileResult.KojoTexts` readable without a VM. Keep single lines, groups and multiline declarations in the same key space. `KojoTextTemplate` scans interpolation and local references. Retain the original token in translation entries and the key span for `KojoTextSymbols`. Only referenced values become Lua literals. Never execute inserted text. Run `KojoTextTests`, `KojoManagedTextTests` and `LspDescriptorTests` for localization, visual round trips, document symbols, rename and bundle compatibility.

- For `.erc` fields use `EraConfigAttributes.cs` and the model in `EraBuiltInConfigs.cs`. Mark new built-ins with `BuiltIn = true`. The registry collects them into `AllDescriptors`. For `mod.erc` edit `EraModManifest` in `Modding/EraModSystem.cs`. Keep configuration names out of lexer keywords. Check `EraConfigGenerator`, `EraConfigAstReader`, `ErcXmakeDesugarer`, `HostTypeCatalog.ConfigSchema` and the visual round trip. Test defaults, collection edits, aliases, derived schemas and completion in `XmakeDslTests.cs`.
- For a new `.erc` scalar type, add one `ClassifyScalar` mapping in `EraConfigGenerator` and a matching method in `EraConfigAstReader`. The generator reuses the reader for scalars, lists, maps and `AcceptsLiteral`. Keep range checks in that reader. Cover bounds, duplicate items, removal, LSP hints and VM output in `ConfigCollectionTests.cs`.
- Keep same-file and workspace `extends` resolution in `EraConfigInheritance`. Apply the child's defaults once, then ancestor entries from oldest to newest, then local entries. Check forward references, missing parents across files and cycles. Preserve the source AST for tooling.
- For `.erk` events use `[EraKojoHook]` and `[EraKojoHookParam]`. For commands, choice keys or pacing tags use the library attributes in `EraKojoAttributes.cs`. Check the `AllHooks` and `AllLibraries` aggregates in `EraBuiltInKojo.cs`. Preserve `SchemaOnly` on `EraBuiltInKojoLibrary` and `EraCommonStageCommands`. Stage components in `Kojo/Stage` use abstract instance methods and generated installers. For a new control-flow construct, also implement its parser semantics. A descriptor alone only describes an existing directive kind.
- Declare `ArgumentStyle` on `[EraKojoCommand]`. `Script` parses expressions by default, `Text` consumes one literal line, and `Names` splits literal names on whitespace. Immediate parentheses opt into expressions. Use `Localized` for text extraction and `StageEffect` for preview. Keep generator equality, signatures, syntax grammars and round trips aligned. Run `GeneratorDriverTests`, `KojoStageTests` and `LspDescriptorTests`.
- Keep the implicit `true` at the `@KOJO` section boundary. A bare `@RETURN` exits early with the same result. Preserve explicit values, `@JUMP` and embedded script returns. Use `KojoSectionTests` to check branches and dispatch with `stopOnHandled` on and off.
- Use `ErkKojoParser.Dialogue` for speaker blocks and `ErkKojoParser.DialogueOptions` for literal metadata. Preserve each spoken line's original span. Register keys using `[EraKojoMetaKey]` with `Targets = EraKojoMetaTarget.Dialogue`, `ValueIsExpression = false` and an appropriate `DialogueValue`. Use `[EraKojoPacingTag]` with `Effect` to describe an inline cue. Keep the optional `EraDialoguePlayer` independent of VM-owned tables after planning. Preserve explicit `[-]` confirmations even with `AUTO: true` or a final `[>]`. Use `plan.VisibleText` for plain consumers, and keep the raw line available to the VM and translators. Verify one history item and translation per line in `KojoSpeakerTests` and `KojoDialoguePlaybackTests`.
- Keep group speech as a single call. Validate registered expressions across the group, preserve ordered IDs in translation context and highlight all speakers in previews. Keep `AS` and `LOG` in the generated metadata catalog.
- Keep forward section bindings and `@CHOICE` filtering in `LuaEmitter.Kojo`. Verify condition evaluation counts, attempted hidden and locked answers, empty menus, return behavior and independent backlog snapshots with `KojoScenarioTests` across all four backends.
- Verify generated catalog registration separately from installation. `ErkKojoTests.cs` exercises aliases, `FromAttribute`, localization, both install paths, choice metadata, stage snapshots, formatting and LSP. Use `EraLspWorkspace.ConfigureCatalog` when testing game-specific declarations. The global grammar generator reads the built-in set.

### Roslyn generation

- Use `Common/GeneratorSymbols.cs` for names and symbol helpers. `Common/MethodAnalyzer.cs` and `Common/BindingEmitter.cs` supply signatures, argument reads, optional values and VM calls for bindings and kojo commands. Check `params` element types in every position and keep injected cancellation tokens out of script signatures.
- Mark the entry point `[EraRegistry] static partial class` for one assembly. For separate domains use `[EraRegistry("Content")]` plus `[EraRegistryGroup("Content")]` on each participant. Register only the chosen group. Install methods accept caller-owned instances sorted by fully qualified C# name. Keep `SchemaOnly` libraries out of runtime installation.
- For configuration aliases, normalize keys before building the AST. Validate `[EraRequired]`, `[EraRange]`, `[EraLength]` and `[EraElementRange]` on the merged values, including defaults and ancestors. Keep `EraConfigValues` shared with Lua emission.
- Verify `ERAGEN001`–`ERAGEN008` at source locations in `GeneratorDriverTests.cs`. Update analyzer release tracking files when changing diagnostics. Check incremental caching with unrelated edits and single-target edits. `GeneratedContractsTests.cs` covers live VMs, scoped registries and nested immutable DTOs.

### Compiler and workspace boundaries

Read `docs/REFACTORING.md` for the migration order and downstream compatibility checks. Keep the public entry points intact.

- `Compilation/FileAnalyzer.cs` owns semantic analysis and extraction. Use `AnalyzeSingle` on an unmerged single file and `Analyze` after batch merging. Preserve recovered syntax for editor diagnostics. `FileAnalysis.cs` holds results and controls emission.
- `Workspace/Build/` separates input ownership (`BuildQueue`), one run (`BuildSession`), external VFS reads (`WorkspaceModules`) and file writes (`WorkspaceOutput`). Keep check mode in memory and leave caller options untouched.
- `Workspace/Dependencies/` separates path matching, resolved module references, stable compilation order and invalidation. `SourceBatch` merges partial declarations and prepares the batch. Keep partial and inheritance links out of cycle detection. Use `InvalidationGraph` when changes should propagate.
- `FileSystem/ImportCandidates.cs` defines import order. Keep explicit relative paths within their original mount. The batch matches known sources. The editor uses `LspProjectFiles` to authorize each candidate before consulting open buffers or disk.
- Use `LspWorkspaceScanner` for disk enumeration in the index and reference search. In `src/EraScript.Lsp/Services/Modules/`, `LspModuleAnalyzer` checks the same syntax tree that supplied the imports. `LspDocumentCache` tracks earlier missing candidates as well as the resolved dependency. Invalidate transitively before dropping old edges. Publish updates to affected open documents through `EraDiagnosticPublisher`.
- Run `LspModuleTests.cs` when changing resolution or caching. Exercise unsaved files, closing a buffer, reading a mounted sibling, changing the winning candidate, rejecting escapes and clearing stale diagnostics through the protocol.
- Keep `EraLspFeatures` as the request entry point. Resolve a configuration scope with `ConfigScope` and use `ConfigSymbols` for signatures, hover and snippets. Preserve the declaration key span in `ErcXmakeDesugarer`. `ConfigEntityIndex` limits custom key renames to matching declarations and explicit inheritance references.
- Use `KojoSymbols` to select the active hook before looking up a parameter. Preserve alias spelling and pass documentation through `CallSignature` and `LspModelAdapters`. Delegate embedded expressions to `ScriptCompletions`. Use `Semantics/BuiltInMembers.cs` for array and `Result` types. Derive quoted and bare build values from `EraBuildDslGlobals.BuiltInConstantGroups`. Check speaker expressions and typed flags with a live configuration buffer.
- Run `LspDescriptorTests.cs` and `LspServerTests.cs` for descriptor or protocol changes. Cover quoted and bare aliases, scoped defaults, unfinished arguments, same-key entities, unsaved edits and parameter documentation in the actual client. Keep inferred C# bindings in `Compatibility/CSharpHostIndex.cs` and test that explicit registration wins.
- `Workspace/Configuration/` resolves defaults in declaration order, registers schemas in `ConfigIndex` and checks duplicates and cross-file references in `ConfigIntegrityValidator`. The validator reads the catalog without mutating it.
- `Workspace/HotReload/ReloadSources.cs` owns staged changes and published paths. `ReloadPlanner` propagates changes across both graphs before dropping removed paths. Keep failed units pending. `EraHotReloadManager` calls `OnUnitRemovedAsync` before publishing replacements. Confirm each callback only after it succeeds.
- `HostTypeCatalog.Symbols.cs` separates permanent host registrations from the current project. Replace project schemas even when no valid configs remain. `CatalogReads` records global lookups, including misses, and bag access during type checking. `ConfigDependencies` connects these reads to their providers for invalidation and disk cache keys. These links do not constrain compilation order.
- Use `ReloadConsistencyTests.cs` to compare incremental changes with a clean manager. Include deletion, rename across defaults, host updates, restored keys, cancellation, callback failures and cold cache reuse. Use a separate disk cache for each host catalog.
- Run `WorkspaceModuleTests.cs` for ordering, cycle locations, deduplication, reference changes and config diagnostics. `CompilationPipelineTests.cs` covers cache hits, repeated failures, localized entries, six targets, inherited values and partial declarations.

### Compiler and VM

1. Preserve `SourceSpan` from lexer through AST and recovered syntax. Check both a positive case and a diagnostic. Keep `Map` keys unchanged and arrays zero-based at the script boundary. Preserve `defer` cleanup on early exits.
2. Check each affected `LuaTarget`. Lua 5.1 lacks `goto`, Lua 5.4 supports `<const>`, and Luau has native `continue`. A target dialect and an executable VM are separate choices.
3. Add shared Lua primitives to `EraRuntimeBootstrap.PureLuaIntrinsicsChunk` and the corresponding intrinsic name list. For a host bridge check the installation paths in `EraRuntime` and `EraEngine`. Exercise LuaCSharp, NLua, MoonSharp and both NuLua modes where relevant.
4. Check `EraCompiler.ComputeCacheKey` and its cache eligibility conditions when adding options. The key includes path, catalog version, emission settings, strict roles, diagnostics and source hash. Review the separate hot-reload cache when output changes.
5. For incremental transforms, project Roslyn symbols into stable data and include all emission-relevant fields in equality. Keep generator code compatible with `netstandard2.0`.

## Validate

Regenerate grammars only when changing built-in syntax assets. The solution and full test commands apply to repository changes.

```powershell
dotnet run --project src/EraScript.Lsp -- --generate-grammars . --format all
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
dotnet run --project src/EraScript.Cli -- check example/content/data
dotnet run --project example/EraScript.Example.csproj
```

Keep virtual LSP documents inside a small project or an isolated virtual subdirectory. `OmniSharp_LanguageServer_EndToEnd_RoundTrip_Works` uses the example project and a five-second timeout. For delayed diagnostics, trace root detection, indexing and `PublishDiagnostics` as described in `docs/LSP_AND_DEBUGGER.md`.

Update the matching guide under `docs/` and both READMEs when behavior changes. Mirror each edited Skill directory, including `references/`, between `skills/` and `.agents/skills/`. The distribution index `skills/README.md` is separate.

Read [engineering patterns](references/chibiruby-architecture-patterns.md) for generator model equality, serializer registration, async lifecycle, DAP integration and bundle verification.
