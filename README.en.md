# EraScript (`.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#quick-start)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#repository-layout)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

**EraScript (`.ers`)** is a modern, statically checked scripting language written in pure **C# 14 / .NET 10**, designed for **Era / Visual Novel / Card RPG games and modding ecosystems**.  
It blends ergonomics from **C# 12–14**, **Jai**, **TypeScript/JS**, and **YueScript**, transpiling to **zero-Lua-stdlib Lua** across **6 Lua targets**, **pluggable Lua VM backends**, a **zero-reflection Roslyn Incremental Source Generator**, and **AST-driven multi-format localization (ParaTranz JSON, GNU Gettext `.po`, RFC 4180 `.csv`, `.tsv`, and Godot 4 `.csv`)**.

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
  - Zero per-member attributes required: just put `[EraModule]`, `[EraGlobal]`, or `[EraHostType]` on a `partial class`. All `public` script-compatible methods and properties are automatically exported in `.ers` `snake_case` (stripping `Async` suffixes and deriving module/type names automatically), with optional `[EraName("...")]` override and `[EraIgnore]` opt-out.
- **Multi-Format Localization**:
  - Round-trip codecs for ParaTranz JSON, GNU Gettext `.po`, RFC 4180 `.csv`, `.tsv`, and Godot 4 `.csv`, with `{placeholder}` and `[tag]` translation validation.

---

## Repository Layout

- `src/EraScript` — Compiler, AST, type checker, comptime evaluator, `LuaTarget` emitter, `EraWorkspace`, localization codecs, and `IEraLuaBackend` / `EraEngine`.
- `src/EraScript.Generators` — Roslyn `IIncrementalGenerator` (`netstandard2.0`).
- `src/EraScript.Runtime` — Default bare `LuaCSharp` runtime, source-generated `CoreStd`, and `Workspace` metaprogramming module.
- `src/EraScript.Runtime.NLua` — Native C Lua 5.4 sandboxed backend (`NLuaBackend`).
- `src/EraScript.Runtime.MoonSharp` — Pure C# MoonSharp bare sandbox backend (`MoonSharpBackend`).
- `tests/EraScript.Tests` — 40 xUnit end-to-end, generics/inference, C# interop, and cross-VM conformance tests.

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
