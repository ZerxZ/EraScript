# EraScript (`.erc` / `.erk` / `.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#quick-start)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#repository-layout)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

**EraScript (`.ers` / `.erc` / `.erk`)** is a **Modern EraBasic** language family written in pure **C# 14 / .NET 10**:
- **`.ers` (Standalone Typed Lua Superset — Readability-First, Zero Type Gymnastics)**: Replaces legacy `.ERB` system/logic scripts and works completely standalone (`EraRuntime.CreateStandalone()`, zero game globals) with gradual type inference, intuitive `enum`/`record`/`class`/`interface`/`T[]`/`T?`/`Map<K, V>`/`Result<T, E>`, Jai features, 6 Lua targets, 4 sandboxed VM backends (including **`NuLua` for Lua 5.4 & Luau**), and Roslyn source generators. User-defined `<T>` generic gymnastics and low-level metatable/type-reflection ops (`setmetatable`, `getmetatable`, `rawget`, `rawset`, `typeof`, `keyof`) are explicitly forbidden (`ERA223`) to keep game scripts clean and readable. Native Lua syntax (`local`, `then...end`, `for ... do ... end`, `repeat...until`, `obj:method()`, etc.) is **valid/legal** for migration compatibility but **discouraged** (`ERA401` Info hint).
- **`.erc` (Era Character / Data — Pure Xmake-Style Declarative DSL)**: Lean object-first declarative config (`chara("aria")`, `set_*`/`add_*`/`remove_*`, `extends(...)`, `defaults(...)`, `no_auto_defaults()`, `includes(...)` — legacy keyword brace blocks completely abolished) with 6 built-in domain kinds (`game`, `chara`, `talent` with `bool`/`graded`/`enum` 3-mode checking `ERA222`, `item`, `location`, `flag` synced to `FlagBag` for typed `world.flags.<key>`), `mod.erc` community Mod manifests, **zero `.erc` lexer keywords** (no identifier/DSL collisions), directory-scoped auto-include defaults (`_defaults.erc` / `defaults.erc`), workspace duplicate/dangling-reference validation (`ERA228`/`ERA229`), and compile-time isolation (`ERA217`).
- **`.erk` (Modern EraBasic Text-First Kojo)**: Original text-first dialogue syntax with unified **`@`-prefixed ALL-CAPS English directives** (`@TALK(...)`/`@EVENT(...)`, `@KOJO name`, `@IMPORT`, `@IF`/`@ELSEIF`/`@ELSE`, `@MATCH`/`@CASE`, `@RANDOM` with `[WEIGHT: n]`, `@WHILE`/`@BREAK`/`@CONTINUE`, `@CALL`/`@JUMP`, `@CHOICE` with duplicate-ID & metadata checking, `@DO`, `@RETURN`), `speaker.expr: text` / `.expr: text`, `${expr}` interpolation, `>` narration escape, `/* ... */` block comments, automatic `self` & per-chara expression binding from `kojo/<chara_key>/*.erk`, multi-format localization, and multi-VM execution.

---

## Highlights

- **Modern C# + JS/TS + YueScript + Jai Syntax**:
  - `function`, `@Attribute` decorator hooks, primary-constructor `class`, immutable `record` + `with { ... }`, compile-time `interface`, `enum`, null-safety & control-flow narrowing (`?.`, `??`, `??=`), slices & from-end indexing (`[^1]`, `[1..4]`).
  - **Jai-inspired features**: `defer` (LIFO scope cleanup preserving return values), `using` (un-indented scoped member import with `ERA209` ambiguity checking), enhanced `for` (`0..5`, `0..=5`, implicit `it` / 0-based `it_index`, `<` reverse iteration), `#assert` / `#run` compile-time evaluation & constant folding, `#complete` exhaustive enum matching (`ERA212`), no-implicit-fallthrough `switch` with explicit `#through` (`ERA213`), and **`EraWorkspace` + `build.ers` metaprogramming** with live message interception and dynamic `add_build_string` injection.
  - **Gradual Type Inference & Built-In Containers (Readability-First, Zero Type Gymnastics `ERA223`)**:
    - **Zero mandatory type annotations**: variables, untyped function returns, call-site polymorphic functions, `record`/`class` default fields & computed getters, and object-literal shapes (including shorthand `{ x, y }` and dynamic property extension) are automatically inferred, producing `InferredTypeHint` metadata and non-blocking typo warnings (`ERA214`).
    - **Built-in containers & zero-exception errors**: `T[]`, `T?`, `Map<K, V>`, and `Result<T, E>` (`Ok(...)` / `Err(...)` with postfix `?` propagation), while prohibiting user-defined `<T>` generic gymnastics (`ERA223`).
- **YueScript & JS highlights**: `|>` pipes, chained comparisons (`50 <= f() < 200`), zero-allocation constant `in`/`not in`, list comprehensions, destructuring & spread, `import`/`export`.
- **6 Lua Standard Targets (`LuaTarget`)**:
  - `Lua51` (strict Lua 5.1, `repeat..until true` `continue`), `LuaJIT`, `Lua52`, `Lua53`, `Lua54` (native `local x <const>`), and `Luau` (native `continue`, `+=`/`-=`/`*=`/`/=`, inline `if..then..else`).
- **Zero-Lua-StdLib Sandbox & Pluggable Lua VMs (`IEraLuaBackend` + `EraEngine`)**:
  - All backends strip `os`/`io`/`debug`/`package`/`string`/`table`/`math` by default; `Math`, Unicode Rune-safe `Str`, and seedable deterministic `Rng` are injected via pure C# Opt-In.
  - **Built-in backends**: **`LuaCSharpBackend`** (pure C# Lua 5.2, zero native DLLs, native zero-`await` async suspension), **`NuLuaBackend`** (`nuskey8/NuLua` 0.2.0 unified native C Lua 5.4 & Luau with native async suspension), **`NLuaBackend`** (native C Lua 5.4), and **`MoonSharpBackend`** (pure C# `CoreModules.None`, Lua 5.2 / 5.1).
- **Roslyn Zero-Reflection Source Generator (`EraScript.Generators`)**:
  - Zero per-member attributes required: put `[EraModule]`, `[EraGlobal]`, or `[EraHostType]` on a `partial class` or `partial record` to export `public` methods/properties in `.ers` `snake_case` (stripping `Async` suffixes) with cross-backend `InstallToBackend` / `ToBackendTable`, `LuaCSharp` `InstallToLua` / `ToLuaTable` write-back proxies, and `RegisterToCatalog`.
  - **`[EraConfig]`, `[EraKojoHook]`, `[EraKojoLibrary]` & `[EraSerializable]`**: `[EraConfig]` serves as the single source of truth for `.erc` Xmake DSL table-driven desugaring, typed `HostTypeCatalog` schema export, `ErcVisualCodec`, zero-reflection `FromConfigDecl`, and LSP metadata; `[EraKojoHook]` & `[EraKojoLibrary]` (`[EraKojoCommand]` / `[EraKojoMetaKey]` / `[EraKojoPacingTag]`) drive `.erk` hook normalization, zero-reflection `FromAttribute`, `@BGM`/`@CUTIN` action directive desugaring, cross-backend `InstallToLua`/`InstallToBackend`, `ErkVisualCodec`, `EraFormatter`, 3-editor grammars, and LSP; `[EraSerializable]` generates NativeAOT-friendly `IEraFormatter<T>` save/state serializers.
- **Native Lua Ecosystem Interop (EmmyLua, LuaLS & `.luarc.json` — zero `.d.ers`)**:
  - Automatically infers types from `.luarc.json` (`runtime.version`, `runtime.builtin`, `workspace.library`, `diagnostics.globals`), Lua standard libraries (`LuaStdLibCatalog`), EmmyLua/LuaLS `---@meta` files, and plain unannotated `.lua` modules (`LuaAnnotationLoader`).
  - Emits inline EmmyLua/LuaLS annotations into compiled `.lua` files (`EmitLuaAnnotations = true`) and exports standard `---@meta` `.lua` + `.luarc.json` (`LuaAnnotationEmitter`).
- **Multi-Format Localization**:
  - Round-trip codecs for ParaTranz JSON, GNU Gettext `.po`, RFC 4180 `.csv`, `.tsv`, and Godot 4 `.csv`, with `{placeholder}` and `[tag]` translation validation.
- **EraScript Studio Visual Editor (`EraScript.Studio`)**:
  - Engine-agnostic local Web studio built with **ASP.NET Core 10 + React 19 + HeroUI v3 + Tailwind CSS v4**, powered by pure C# bidirectional Visual IR (`src/EraScript/Visual/`) keeping `.erk` / `.erc` plain text as the single source of truth: WebGAL-style block editor, interactive SVG branch flowchart, Xmake-DSL `.erc` character/talent form editor, live VM Playtest & branch coverage, multi-format i18n workspace, and real-time diagnostics + Lua 5.4 inspector.

---

## Repository Layout

- `src/EraScript` — Compiler core (`Lexing`, `Parsing`, `Semantics`, `CodeGen`, `Workspace`, `Modding`, `Debugging`, `Bundling`, `Formatting`, `LuaInterop`, `Localization`, `Visual`, `Runtime`).
- `src/EraScript.Generators` — Roslyn `IIncrementalGenerator` (`netstandard2.0`) for `[EraModule]`/`[EraGlobal]`/`[EraHostType]` bindings and zero-reflection `[EraSerializable]` `IEraFormatter<T>` serialization.
- `src/EraScript.Cli` — Standalone `ers` CLI (`new`, `check`, `build`, `run`, `fmt`, `i18n`, `pack`, `studio`, `dap`).
- `src/EraScript.Lsp` — Pure C# Language Server & single-source grammar generator (TextMate / CodeMirror 6 / highlight.js via `EraGrammarSpec`).
- `src/EraScript.Runtime` — Default bare `LuaCSharp` runtime, source-generated `CoreStd`, and `Workspace` / `build.ers` metaprogramming module.
- `src/EraScript.Runtime.NLua` — Native C Lua 5.4 sandboxed backend (`NLuaBackend`).
- `src/EraScript.Runtime.NuLua` — `nuskey8/NuLua` 0.2.0 unified native sandboxed backend (`NuLuaBackend.CreateLua54()` / `CreateLuau()` / `Create<TState>()`).
- `src/EraScript.Runtime.MoonSharp` — Pure C# MoonSharp bare sandbox backend (`MoonSharpBackend`).
- `src/EraScript.Studio` — Local Web visual editor for `.erk` / `.erc` (ASP.NET Core 10 + React 19 + HeroUI v3 + Tailwind CSS v4).
- `tooling/` — Official VS Code extension (`tooling/vscode-erascript`) and generated CodeMirror 6 / highlight.js grammars (`tooling/grammars`).
- `example/` — Full Starlight Cafe project (`example/content/`) plus two cooperating community Mods (`example/mods/starlight_tea_pack` with `mod.json` and `example/mods/festival_event` with Xmake `mod.erc`).
- `skills/` — Distributable AI Agent Skills for Claude Code, Codex, Cursor, Windsurf, and Antigravity (`erascript`, `xmake-dsl-design`, `era-game-architecture`, `erascript-modding-and-tooling`), mirrored in `.agents/skills/` alongside repo-internal `erascript-dev`.
- `tests/EraScript.Tests` — 152+ xUnit tests covering end-to-end compilation, Xmake `.erc` DSL, `EraCoroutineScheduler`, zero-reflection `IEraFormatter<T>`, VFS & multi-Mod sandboxing, `EraHotReloadManager`, `ers` CLI, `EraFormatter`, LSP, `EraDebugger` + DAP, `EraBundle`, Studio S3, and 4-backend cross-VM execution.

---

## Quick Start

```powershell
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
dotnet run --project example/EraScript.Example.csproj

# Launch EraScript Studio (http://127.0.0.1:5270)
dotnet run --project src/EraScript.Studio/EraScript.Studio.csproj -- example/content
```

Documentation under `docs/`:
- [docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md) — Language, Xmake `.erc`, `.erk`, Jai features & compiler specification
- [docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md) — Bidirectional C# & `.ers` / `.erc` interop
- [docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md) — 6 Lua targets & 4 sandboxed Lua VM backends
- [docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md) — Roslyn generators, `EraWorkspace` & multi-format localization
- [docs/STUDIO_AND_VISUAL_EDITOR.md](docs/STUDIO_AND_VISUAL_EDITOR.md) — `EraScript.Studio` visual editor & Playtest architecture
- [docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md) — Bidirectional Lua / `.luarc.json` / EmmyLua cookbook
- [docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md) — Migrating legacy EraBasic to `.erc` / `.erk` / `.ers`
- [docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md) — Community Mod system, 4-layer VFS/VM sandbox & hot reload
- [docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md) — LSP, `EraFormatter`, source-level DAP debugger & `EraBundle`
- [docs/ROADMAP.md](docs/ROADMAP.md) — Evolution roadmap (v0.1 → v1.0)

Distributable AI Agent Skills are ready to copy from [`skills/`](skills/README.md) (and mirrored in `.agents/skills/`).

---

## Inspirations & Acknowledgments

- **Languages**: **C# 12–14**, **Jai (Jonathan Blow)**, **TypeScript / Modern JavaScript**, **YueScript**, **Lua 5.1–5.4 / LuaJIT / Luau**.
- **Open-Source Projects & Dependencies**: **YueScriptSharp** (pluggable `IYueLuaBackend` design, event bus & Roslyn generator inspiration), **ChibiRuby** (minimalist host-driven core philosophy), **Naninovel** (linear zero-`await` narrative dialogue ergonomics), **Lua-CSharp** & **NuLua** (`nuskey8`), **NLua / KeraLua**, **MoonSharp**, **Pidgin**, **ParaTranz**, **GNU Gettext**, and **Godot Engine Localization**.

## License

Licensed under the [MIT License](LICENSE).
