# EraScript (`.erc` / `.erk` / `.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#quick-start)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#repository-layout)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

**EraScript (`.ers` / `.erc` / `.erk`)** is a **Modern EraBasic** language family written in pure **C# 14 / .NET 10**:
- **`.ers` (Standalone Typed Lua Superset)**: Like **TypeScript for JS**, `.ers` replaces legacy `.ERB` system/logic scripts and works completely standalone (`EraRuntime.CreateStandalone()`, zero game globals) with gradual type inference, first-class generics, Jai features, 6 Lua targets, 3 sandboxed VM backends, and Roslyn source generators. Native Lua syntax (`local`, `then...end`, `for ... do ... end`, `repeat...until`, `obj:method()`, etc.) is **valid/legal** for migration compatibility but **discouraged** (emits non-blocking `ERA401` Info hints recommending idiomatic EraScript).
- **`.erc` (Character & Static Config)**: Declarative config blocks (`chara`, `trait`, `item`, `flag`, `location`, `base_stat`, `command`, `game`, `defaults`, `include`, plus game-specific kinds/aliases registered externally via `HostTypeCatalog.RegisterConfigKind` / `RegisterConfigKindAliases`) replacing legacy EraBasic `*.csv` files with compile-time isolation (`ERA217`). Domain config blocks & field keys support Chinese and Japanese keywords (with halfwidth ASCII punctuation enforced — fullwidth punctuation reports lexer error `ERA002`), **always compiling to canonical English config kinds and field keys** (while programming keywords like `defaults`, `include`, `import`, `from`, `enum`, `const`, `true`, `false`, `null` stay English-only).
- **`.erk` (Modern EraBasic Text-First Kojo)**: Original sigil-free text-first dialogue syntax replacing legacy `PRINTFORMW`/`PRINTBUTTON`/`INPUT` boilerplate with ALL-CAPS English keywords (`[TALK]`/`[EVENT]` + `KOJO name`, `speaker(expr): text`, `(expr): text`, plain narration, `IF`/`ELSEIF`/`ELSE`, `CHOICE` / `?` with `[WHEN:/LOCK:/REASON:]`, `DO stmt` / `DO { ... }`, and `RETURN`), full static checking (`ERA206`/`ERA207`/`ERA218`), host-extensible hooks via `HostTypeCatalog.RegisterHookAttribute`, multi-format localization, and multi-VM execution.

---

## Highlights

- **Modern C# + JS/TS + YueScript + Jai Syntax**:
  - `function`, C# `[Attribute]` hooks, primary-constructor `class`, immutable `record` + `with { ... }`, compile-time `interface`, `enum`, null-safety & control-flow narrowing (`?.`, `??`, `??=`), slices & from-end indexing (`[^1]`, `[1..4]`).
  - **Jai-inspired features**: `defer` (LIFO scope cleanup preserving return values), `using` (un-indented scoped member import with `ERA209` ambiguity checking), enhanced `for` (`0..5`, `0..=5`, implicit `it` / 0-based `it_index`, `<` reverse iteration), `#assert` / `#run` compile-time evaluation & constant folding, `#complete` exhaustive enum matching (`ERA212`), no-implicit-fallthrough `switch` with explicit `#through` (`ERA213`), and **`EraWorkspace` + `build.ers` metaprogramming** with live message interception and dynamic `add_build_string` injection.
  - **Gradual Type Inference & First-Class Generics (Dynamic Ergonomics + Static Hints)**:
  - **Zero mandatory type annotations**: variables, untyped function returns, call-site polymorphic functions, `record`/`class` default fields & computed getters, and object-literal shapes (including dynamic property extension) are automatically inferred, producing `InferredTypeHint` metadata and non-blocking typo warnings (`ERA214`).
  - **Zero-overhead erased generics**: generic `function`, `record`, `class`, `interface`, methods, interface constraints (`<T: INamed>`, `ERA216`), function types `(x: T) => R`, and built-in `Map<K, V>` with both explicit `<T>` and automatic type-argument unification.
- **YueScript & JS highlights**: `|>` pipes, chained comparisons (`50 <= f() < 200`), zero-allocation constant `in`/`not in`, list comprehensions, destructuring & spread, `import`/`export`.
- **6 Lua Standard Targets (`LuaTarget`)**:
  - `Lua51` (strict Lua 5.1, `repeat..until true` `continue`), `LuaJIT`, `Lua52`, `Lua53`, `Lua54` (native `local x <const>`), and `Luau` (native `continue`, `+=`/`-=`/`*=`/`/=`, inline `if..then..else`).
- **Zero-Lua-StdLib Sandbox & Pluggable Lua VMs (`IEraLuaBackend` + `EraEngine`)**:
  - All backends strip `os`/`io`/`debug`/`package`/`string`/`table`/`math` by default; `Math`, Unicode Rune-safe `Str`, and seedable deterministic `Rng` are injected via pure C# Opt-In.
  - Built-in backends: **`LuaCSharpBackend`** (pure C# Lua 5.2, zero native DLLs, native zero-`await` async suspension), **`NLuaBackend`** (native C Lua 5.4), and **`MoonSharpBackend`** (pure C# `CoreModules.None`, Lua 5.2 / 5.1).
- **Roslyn Zero-Reflection Source Generator (`EraScript.Generators`)**:
  - Zero per-member attributes required: just put `[EraModule]`, `[EraGlobal]`, or `[EraHostType]` on a `partial class` or `partial record`. All `public` script-compatible methods and properties are automatically exported in `.ers` `snake_case` (stripping `Async` suffixes and deriving module/type names automatically), generating cross-backend `InstallToBackend(IEraLuaBackend)` / `ToBackendTable(IEraLuaBackend)` and `LuaCSharp` `InstallToLua` / `ToLuaTable` with live bidirectional property write-back proxies, plus optional `[EraName("...")]` override and `[EraIgnore]` opt-out.
- **Native Lua Ecosystem Interop (EmmyLua, LuaLS & `.luarc.json` — zero `.d.ers`)**:
  - Automatically infers types from `.luarc.json` (`runtime.version`, `runtime.builtin`, `workspace.library`, `diagnostics.globals`), Lua standard libraries (`LuaStdLibCatalog`), EmmyLua/LuaLS `---@meta` files, and plain unannotated `.lua` modules (`LuaAnnotationLoader`).
  - Emits inline EmmyLua/LuaLS annotations into compiled `.lua` files (`EmitLuaAnnotations = true`) and exports standard `---@meta` `.lua` + `.luarc.json` (`LuaAnnotationEmitter`).
- **Multi-Format Localization**:
  - Round-trip codecs for ParaTranz JSON, GNU Gettext `.po`, RFC 4180 `.csv`, `.tsv`, and Godot 4 `.csv`, with `{placeholder}` and `[tag]` translation validation.

---

## Repository Layout

- `src/EraScript` — Compiler, AST, type checker, comptime evaluator, `LuaTarget` emitter, `EraWorkspace`, localization codecs, and `IEraLuaBackend` / `EraEngine`.
- `src/EraScript.Generators` — Roslyn `IIncrementalGenerator` (`netstandard2.0`).
- `src/EraScript.Runtime` — Default bare `LuaCSharp` runtime, source-generated `CoreStd`, and `Workspace` metaprogramming module.
- `src/EraScript.Runtime.NLua` — Native C Lua 5.4 sandboxed backend (`NLuaBackend`).
- `src/EraScript.Runtime.MoonSharp` — Pure C# MoonSharp bare sandbox backend (`MoonSharpBackend`).
- `tests/EraScript.Tests` — 69 xUnit end-to-end, cross-file module graph, sandbox limits, standalone `.ers` superset & Lua-compat, host extensibility, Lua/EmmyLua/LuaLS/`.luarc.json` interop, modern `.erk` kojo (EN/ZH/JA), `.erc` config (EN/ZH/JA), generics/inference, and cross-VM tests.

---

## Quick Start

```powershell
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
```

See [docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md), [docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md), [docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md), [docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md), and [docs/ROADMAP.md](docs/ROADMAP.md) for detailed guides and the v0.1 → v1.0 roadmap.

AI Agent Skills are bundled under `.agents/skills/`:
- [`erascript`](.agents/skills/erascript/SKILL.md) — writing `.ers` scripts, C# Roslyn bindings, `EraWorkspace`, localization, and troubleshooting diagnostics.
- [`erascript-dev`](.agents/skills/erascript-dev/SKILL.md) — extending the compiler, type checker, Lua emitter, Roslyn generators, and VM backends.

---

## Inspirations & Acknowledgments

- **Languages**: **C# 12–14**, **Jai (Jonathan Blow)**, **TypeScript / Modern JavaScript**, **YueScript**, **Lua 5.1–5.4 / LuaJIT / Luau**.
- **Open-Source Projects & Dependencies**: **YueScriptSharp** (pluggable `IYueLuaBackend` design, event bus & Roslyn generator inspiration), **ChibiRuby** (minimalist host-driven core philosophy), **Naninovel** (linear zero-`await` narrative dialogue ergonomics), **Lua-CSharp** (`nuskey8/Lua-CSharp`), **NLua / KeraLua**, **MoonSharp**, **Pidgin**, **ParaTranz**, **GNU Gettext**, and **Godot Engine Localization**.

## License

Licensed under the [MIT License](LICENSE).
