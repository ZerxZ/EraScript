# EraScript (`.erc` / `.erk` / `.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#quick-start)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#repository-layout)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

EraScript is a C# 14 and .NET 10 compiler and runtime for character-driven games. It compiles three file types to Lua and keeps game-specific APIs in the host. The default VM starts without the Lua standard libraries.

[Quick start](#quick-start) · [Starlight Cafe example](example/README.md) · [Generator examples](docs/GENERATORS_AND_LOCALIZATION.md) · [VS Code](tooling/vscode-erascript/README.md) · [AI skills](skills/README.md)

| File | Role | Example |
| --- | --- | --- |
| `.erc` | Xmake-style configuration scopes with directory defaults, entity inheritance and typed talents | [Character](example/content/data/chara/aria.erc) |
| `.ers` | Logic, modules and build scripts. Use `EraRuntime.CreateStandalone()` for independent scripts | [Cafe logic](example/content/scripts/cafe_logic.ers) |
| `.erk` | Named `@TEXT` blocks, dialogue, choices, hooks and stage commands | [Opening scene](example/content/kojo/aria/opening.erk) |

`EraWorkspace` processes configuration, scripts and dialogue in that order. The six built-in kinds are `game`, `chara`, `talent`, `flag`, `item` and `location`. The Mod loader handles `mod.erc` separately. `StrictFileSeparation` also rejects configuration scopes and dialogue hooks in `.ers` (`ERA219`).

Keep greetings, inscriptions and letter text in `.erk`. Write `@TEXT reply: Meet at the pier` and refer to it in dialogue or choices as `{#reply}`. Group short `key: value` lines under one `@TEXT` or use `@TEXT greeting` followed by an indented multiline body. After a successful compile, read `result.KojoTexts` without running Lua. Keys are local to the file. A multiline block becomes one localization entry. Use `@KOJO` for performed dialogue. The [opening scene](example/content/kojo/aria/opening.erk) shows both forms.

Write `aria.smile:` on its own line and indent one spoken line per turn. Use `aria:` for the default expression. Within the block, `.happy: Welcome!` changes just that line, `>` introduces narration and dedenting ends the speaker's turn. See the [closing scene](example/content/kojo/aria/evening.erk).

A trailing ` [ID: cafe.welcome]` keeps the translation key stable across text edits. The [optional player](src/EraScript/Kojo/Playback/EraDialoguePlayer.cs) uses the ID as a voice key unless `VOICE` overrides it. Use `[-]` or `[PAUSE]` for an explicit click and `[WAIT 0.3]` for a timed delay. A final `[>]` skips the default end prompt while preserving explicit waits. In older scripts and translations, replace the old `[-]` with `[WAIT 0.25]` before replacing the old `[>]` with `[-]`. See the [host example](example/CafeDialogue.cs).

Write `aria,leo.normal: Enjoy! [AS: Team]` for one shared line. `@CALL serve(table_number: 3)` can refer to a later section. `@CHOICE` filters hidden options and rejects locked answers. The [café host](example/CafeDialogue.cs) records displayed text and selected labels in a session backlog. Use `LOG: false` to omit one line from it.

Declare `@ALIAS Host = aria.smile` to give `Host:` a default expression. Jump to `@LABEL menu` with `@JUMP #menu` inside the same section. Place `[-][@VOICE bell]` inside a line to cue audio after confirmation. Use `{table_number}` inside `@FRAGMENT serve(table_number: int)`. Indent individual lines under `@RANDOM` for equal odds and pass `--seed 2026` to reproduce a preview. [EraVoiceResolver](src/EraScript/Kojo/Playback/EraVoiceResolver.cs) checks locale parents and a fallback language using the host’s resource lookup.

Use `ers preview` with `--set` and `--choose` to explore a route without running Lua. [EraDialogueCursor](src/EraScript/Kojo/Playback/EraDialogueCursor.cs) saves the next step and read status. Automatic reading replaces only the implicit end prompt. Explicit pauses still require input.

Import a [fragment library](example/content/kojo/aria/counter.erk) with `@IMPORT { counter, focus } FROM "./counter.erk"`. The [opening scene](example/content/kojo/aria/opening.erk) calls `@CALL counter(actor: "aria")` and groups independent actions with `[@SHOW leo smirk right & @ANIMATE aria nod 0.3 & @STOP_VOICE]`. [EraStageTimeline](src/EraScript/Kojo/Playback/EraStageTimeline.cs) restores a completed line’s presentation. Call `Seal()` before committing a choice or reward. Bundles containing fragment libraries require an ERAB v3 reader.

Use `@SCENE starlight_counter fade 1.2` to change backgrounds and `@ANIMATE aria nod 0.3` for a one-shot gesture. Pass `--timeline opening.html` to [ers preview](docs/LSP_AND_DEBUGGER.md) to inspect the selected route offline. [Stage bookmarks](docs/CSHARP_INTEROP.md) restore the last completed line and its background without replaying gestures.

Declare `@LET cups = 2` inside a section, use `{cups}` in dialogue and test `@IF cups > 0`. Update the nearest visible local with `@SET cups = cups - 1`. Each branch, speaker block and loop iteration has its own scope. The compiler checks boolean conditions and reports assignments to unknown locals.

Declare `@STATE visits = 0` at the top of each chapter that uses the counter. Update it with `@SET visits = visits + 1`. Chapters on the same VM share progress. The [two-chapter example](example/README.md#跨章节试走) uses `--state-out` and `--state-in` to carry a snapshot across previews. Its [stage library](example/story/stage.erk) composes presets with `@CALL`. Diagnostics flag recursive presets, unconditional section cycles and unreachable dialogue.

The [café preset](example/content/kojo/aria/counter.erk) pairs `@MOVE` with `@CAMERA` in a declarative `@PRESET`. Use `@CALL focus("leo", "right")` to stage the next speaker. Add `--resources example/stage-resources.json` to preview to check [resource keys](example/stage-resources.json) in literal cues across branches and in bound cues on the selected route.

Repeat `--locale` to check several languages in one pass. Each key is checked in the requested language, its parents, the optional `--fallback-locale` and its parents, then the neutral catalog. See the [manifest format](docs/LSP_AND_DEBUGGER.md#静态资源检查).

Run `ers i18n status source.json ja.json` for coverage or `diff` for individual changes. Use `ers i18n sync source.json ja.json --out build/ja.json --review build/review.json` to preserve prior work for review. `ers i18n check source.json ja.json` requires complete translations. Add `--allow-missing` for a partial pack. [Translation workflow](docs/GENERATORS_AND_LOCALIZATION.md#增量维护译文)

Use `ers i18n resolve` to combine translation packs by key. The [Japanese and English example](example/README.md#合并语言包) keeps source text when all translations are missing.

Use `mei.smile:` on dialogue and `@FACE leo normal` for a listener. `@LOOK aria apron` changes the actor’s appearance independently. Add `--branches branches.html` to [preview](docs/LSP_AND_DEBUGGER.md) for a filterable report of conditions, hidden and locked choices, random draws and unvisited branches.


A `@KOJO` section ends at its last line. Use `@RETURN` for an early exit. Both return `true`, so hosts using `stopOnHandled: true` stop there. Use `@RETURN false` to pass control to the next handler. The [stage components](src/EraScript/Kojo/Stage/) register cast, captions, timing and audio separately. See the [café host](example/CafeDirections.cs) for a working integration.

---

## Highlights

The [language server](docs/LSP_AND_DEBUGGER.md) resolves imports against unsaved Era documents for completion and navigation. Editing an export refreshes diagnostics in open files that depend on it. Completion, hover and signature help use the same registered descriptors. Custom configuration keys support navigation and rename across declarations and explicit inheritance references.

When you open just the content folder, the bundled VS Code server loads typed fields, snippets and constraints from the nearest [`erascript.schema.json`](tooling/vscode-erascript/README.md#editing-custom-configuration). Without a schema it can still recognize custom block names from indented field calls.

In the [first chapter](example/story/first.erk), use Go to Definition on `welcome`, rename the preset across importing chapters, or request a quick fix for a missing import. Stage commands use the nearest `stage-resources.json` inside the workspace. Add custom speaker kinds with `erascript.actorConfigKinds`. See the [editing guide](docs/LSP_AND_DEBUGGER.md#剧本导航与快速修复).

- **Modern C# + JS/TS + YueScript + Jai Syntax**:
  - `function`, `@Attribute` decorator hooks, primary-constructor `class`, immutable `record` + `with { ... }`, compile-time `interface`, `enum`, null-safety & control-flow narrowing (`?.`, `??`, `??=`), slices & from-end indexing (`[^1]`, `[1..4]`).
  - **Jai-inspired features**: `defer` (LIFO scope cleanup preserving return values), `using` (un-indented scoped member import with `ERA209` ambiguity checking), enhanced `for` (`0..5`, `0..=5`, implicit `it` / 0-based `it_index`, `<` reverse iteration), `#assert` / `#run` compile-time evaluation & constant folding, `#complete` exhaustive enum matching (`ERA212`), no-implicit-fallthrough `switch` with explicit `#through` (`ERA213`), and **`EraWorkspace` + `build.ers` metaprogramming** with live message interception and dynamic `add_build_string` injection.
  - **Gradual Type Inference & Built-In Containers (Readability-First, Zero Type Gymnastics `ERA223`)**:
    - **Zero mandatory type annotations**: variables, untyped function returns, call-site polymorphic functions, `record`/`class` default fields & computed getters, and object-literal shapes (including shorthand `{ x, y }` and dynamic property extension) are automatically inferred, producing `InferredTypeHint` metadata and non-blocking typo warnings (`ERA214`).
    - **Built-in containers & zero-exception errors**: `T[]`, `T?`, `Map<K, V>`, and `Result<T, E>` (`Ok(...)` / `Err(...)` with postfix `?` propagation), while prohibiting user-defined `<T>` generic gymnastics (`ERA223`).
- **YueScript & JS highlights**: `|>` pipes, chained comparisons (`50 <= f() < 200`), inline comparisons for `in`/`not in` with constant arrays, list comprehensions, destructuring & spread, `import`/`export`.
- **6 Lua Standard Targets (`LuaTarget`)**:
  - `Lua51` (strict Lua 5.1, `repeat..until true` `continue`), `LuaJIT`, `Lua52`, `Lua53`, `Lua54` (native `local x <const>`), and `Luau` (native `continue`, `+=`/`-=`/`*=`/`/=`, inline `if..then..else`).
- **Zero-Lua-StdLib Sandbox & Pluggable Lua VMs (`IEraLuaBackend` + `EraEngine`)**:
  - All backends strip `os`/`io`/`debug`/`package`/`string`/`table`/`math` by default; `Math`, Unicode Rune-safe `Str`, and seedable deterministic `Rng` are injected via pure C# Opt-In.
  - **Built-in backends**: **`LuaCSharpBackend`** (pure C# Lua 5.2, zero native DLLs, native zero-`await` async suspension), **`NuLuaBackend`** (`nuskey8/NuLua` 0.2.0 unified native C Lua 5.4 & Luau with native async suspension), **`NLuaBackend`** (native C Lua 5.4), and **`MoonSharpBackend`** (pure C# `CoreModules.None`, Lua 5.2 / 5.1).
- **Roslyn generators**. Reference `EraScript.Generators` as an analyzer. Apply generated `RegisterToCatalog` methods to each compiler catalog before parsing.
  - `[EraModule]`, `[EraGlobal]` and `[EraHostType]` generate callable bindings or table proxies. `[EraSerializable]` generates a registered `IEraFormatter<T>`.
  - `[EraConfig]` supplies Xmake desugaring rules, typed list and map readers, literal range checks and editor metadata. `FromConfigDecl` preserves list order and duplicates. Use `LoadConfigAsync` for same-file inheritance and `EraWorkspace` for cross-file references. `[EraKojoHook]` normalizes names and provides `FromAttribute`.
  - `[EraAllowedValues]` defines string choices. `[EraReference]` identifies entity keys in scalars, lists or either side of a map. Run `ers schema [kind]` for the [built-in reference](docs/CONFIG_REFERENCE.md) or add `--json`. Use `EraConfigDocumentation` with the host catalog to include custom types.
  - `[EraKojoLibrary]` describes commands, choice metadata and pacing tags. Install command implementations with `InstallToLua(rt.State)` or `InstallToBackend(engine.Backend)`. `EraCommonStageCommands` supplies schemas such as `@BGM` that require a host function. Implement and install the separate stage components to use `@SHOW` or `@CAPTION`. Custom extensions such as `@CUTIN` need the same registrations in the embedded language server.

- **Native Lua Ecosystem Interop (EmmyLua, LuaLS & `.luarc.json` — zero `.d.ers`)**:
  - Automatically infers types from `.luarc.json` (`runtime.version`, `runtime.builtin`, `workspace.library`, `diagnostics.globals`), Lua standard libraries (`LuaStdLibCatalog`), EmmyLua/LuaLS `---@meta` files, and plain unannotated `.lua` modules (`LuaAnnotationLoader`).
  - Emits inline EmmyLua/LuaLS annotations into compiled `.lua` files (`EmitLuaAnnotations = true`) and exports standard `---@meta` `.lua` + `.luarc.json` (`LuaAnnotationEmitter`).
- **Multi-Format Localization**:
  - Round-trip codecs for ParaTranz JSON, GNU Gettext `.po`, RFC 4180 `.csv`, `.tsv`, and Godot 4 `.csv`, with `{placeholder}` and `[tag]` translation validation.
  - Mark strings, list elements and map values with `[EraConfigField(Localized = true)]`. Set `Localized = false` to exclude an internal name. [EraConfigLocalization.Map](src/EraScript/Localization/EraConfigLocalization.cs) preserves the source tree when applying translations.
- **Generated registries** group bindings by assembly or by an explicit `[EraRegistryGroup]`. Register the catalog and install the selected host instances separately. See [CafeRegistry](example/HostBindings.cs) and the [generator guide](docs/GENERATORS_AND_LOCALIZATION.md) for field constraints, immutable DTOs and diagnostics.

---

## Repository Layout

Single-file compilation, workspace builds and hot reload share [file analysis](src/EraScript/Compilation/FileAnalyzer.cs) and [Lua emission](src/EraScript/Compilation/FileAnalysis.cs). `CheckAsync` sends in-memory events with workspace file output disabled. Hot reload validates configuration and returns types and localization entries even when it reuses cached Lua.

Use `RemoveFile`, `RenameFile` and `SetFile` to stage related edits, then call `ApplyChangesAsync()`. Changes to configuration registries propagate to scripts that read them and to their importers. The [hot reload guide](docs/MODDING_AND_SECURITY.md) covers removal callbacks and host cleanup.

- `src/EraScript` — Compiler core (`Lexing`, `Parsing`, `Compilation`, `Semantics`, `CodeGen`, `Workspace`, `Modding`, `Debugging`, `Packaging`, `Formatting`, `LuaInterop`, `Localization`, `Visual`, `Runtime`).
- `src/EraScript.Generators` — Roslyn `IIncrementalGenerator` (`netstandard2.0`) for `[EraModule]`/`[EraGlobal]`/`[EraHostType]` bindings, `[EraConfig]` schemas, `[EraKojoHook]` and `[EraKojoLibrary]` metadata, and zero-reflection `[EraSerializable]` `IEraFormatter<T>` serialization.
- `src/EraScript.Cli` — Standalone `ers` CLI (`check`, `build`, `run`, `fmt`, `i18n`, `pack`, `dap`).
- `src/EraScript.Lsp` — Pure C# Language Server & single-source grammar generator (TextMate / CodeMirror 6 / highlight.js via `EraGrammarSpec`).
- `src/EraScript.Runtime` — Default bare `LuaCSharp` runtime, source-generated `CoreStd`, and `Workspace` / `build.ers` metaprogramming module.
- `src/EraScript.Runtime.NLua` — Native C Lua 5.4 sandboxed backend (`NLuaBackend`).
- `src/EraScript.Runtime.NuLua` — `nuskey8/NuLua` 0.2.0 unified native sandboxed backend (`NuLuaBackend.CreateLua54()` / `CreateLuau()` / `Create<TState>()`).
- `src/EraScript.Runtime.MoonSharp` — Pure C# MoonSharp bare sandbox backend (`MoonSharpBackend`).
- `tooling/` — Official VS Code extension (`tooling/vscode-erascript`) and generated CodeMirror 6 / highlight.js grammars (`tooling/grammars`).
- `example/` — Full Starlight Cafe project (`example/content/`) plus two cooperating community Mods (`example/mods/starlight_tea_pack` with `mod.json` and `example/mods/festival_event` with Xmake `mod.erc`).
- `skills/` — Distributable AI Agent Skills for Claude Code, Codex, Cursor, Windsurf, and Antigravity (`erascript`, `xmake-dsl-design`, `era-game-architecture`, `erascript-modding-and-tooling` and the maintainer skill `erascript-dev`). All five directories are mirrored in `.agents/skills/`.
- `tests/EraScript.Tests` — xUnit tests covering end-to-end compilation, Xmake `.erc` DSL, `EraCoroutineScheduler`, zero-reflection `IEraFormatter<T>`, VFS & multi-Mod sandboxing, `EraHotReloadManager`, `ers` CLI, `EraFormatter`, LSP, `EraDebugger` + DAP, `EraBundle`, and 4-backend cross-VM execution.

---

## Quick Start

Run these commands from the repository root with the .NET 10 SDK.

```powershell
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
dotnet run --project src/EraScript.Cli -- check example/content/data
dotnet run --project example/EraScript.Example.csproj
```

The example runs five stages, including Lua interop and two cooperating Mods. Use `-- --interactive` after the example project path to choose dialogue options. The CLI's `check` and `pack` scan directories directly. For builds that depend on `build.ers`, run the example host or use `ers build` from the content directory.

Run `dotnet run -c Release --project tests/EraScript.Performance` to measure hot reload, initial workspace indexing, cross-file references, configuration edits, open-document analysis, story parsing and compiler cache hits. See [incremental editing](docs/REFACTORING.md#增量编辑性能) for measurement boundaries and registry cache tests.

Each `EraCompiler` keeps recently used successful results under two limits. `CacheCapacity` defaults to 256 entries and `CacheByteCapacity` to an estimated 64 MiB. Set either to zero to clear and disable the [single-file cache](docs/ERASCRIPT_SPEC.md#单文件编译缓存).

## Documentation
- [docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md) — Language, Xmake `.erc`, `.erk`, Jai features & compiler specification
- [docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md) — Bidirectional C# & `.ers` / `.erc` interop
- [docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md) — 6 Lua targets & 4 sandboxed Lua VM backends
- [docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md) — Roslyn generators, `EraWorkspace` & multi-format localization
- [docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md) — Bidirectional Lua / `.luarc.json` / EmmyLua cookbook
- [docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md) — Migrating legacy EraBasic to `.erc` / `.erk` / `.ers`
- [docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md) — Community Mod system, 4-layer VFS/VM sandbox & hot reload
- [docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md) — LSP, `EraFormatter`, source-level DAP debugger & `EraBundle`
- [Refactoring plan and compatibility tests](docs/REFACTORING.md) (Chinese)
- [docs/ROADMAP.md](docs/ROADMAP.md) — Evolution roadmap (v0.1 → v1.0)

Distributable AI Agent Skills are ready to copy from [`skills/`](skills/README.md) (and mirrored in `.agents/skills/`).

---

## Inspirations & Acknowledgments

- **Languages**: **C# 12–14**, **Jai (Jonathan Blow)**, **TypeScript / Modern JavaScript**, **YueScript**, **Lua 5.1–5.4 / LuaJIT / Luau**.
- **Open-Source Projects & Dependencies**: **YueScriptSharp** (pluggable `IYueLuaBackend` design, event bus & Roslyn generator inspiration), **ChibiRuby** (minimalist host-driven core philosophy), **Naninovel** (linear zero-`await` narrative dialogue ergonomics), **Lua-CSharp** & **NuLua** (`nuskey8`), **NLua / KeraLua**, **MoonSharp**, **Pidgin**, **ParaTranz**, **GNU Gettext**, and **Godot Engine Localization**.

## License

Licensed under the [MIT License](LICENSE).
