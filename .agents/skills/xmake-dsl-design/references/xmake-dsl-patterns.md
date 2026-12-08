# Xmake DSL Patterns & EraScript Reference Mapping

Detailed reference for applying Xmake's declarative DSL patterns in `build.ers` and `.erc`.

## 1. Description Domain vs. Script Domain

| Aspect | Description Domain | Script Domain |
| :--- | :--- | :--- |
| **Where** | Top-level `build.ers`, `option(...)`, `target(...)`, and `.erc` entity blocks | `on_file_parsed`, `on_diagnostic`, `on_message`, `before_build`, `after_build` |
| **Purpose** | Declare *what* to build or configure | Execute *how* to react to compiler events or generate code |
| **Allowed Ops** | `set_*`, `add_*`, `remove_*`, `includes`, `has_config`, `get_config` | Full `.ers` expressions, `add_build_string`, host APIs |
| **Evaluation** | Runs sequentially to populate the project/target model before compilation | Invoked by `EraWorkspace` during compilation phases |

## 2. Scope Stack & Inheritance Rules

1. **Root (Project) Scope**: Any `set_target_lua`, `set_outdir`, `add_rules`, `add_defines`,
   `add_i18n`, `use_luarc`, `add_lua_lib`, `suppress_diagnostic`, or hooks called outside a
   `target(...)` apply as **project defaults** inherited by every target.
2. **Option Scope (`option(name)` … `option_end()`)**:
   - `set_default(val)` — sets default value (bool / int / float / string).
   - `set_values(v1, v2, ...)` — restricts valid option values.
   - `set_description(text)` — documents the option.
   - `option_end()` — pops back to root scope.
   - `has_config(name)` — returns `true` if the option exists and is truthy/enabled.
   - `get_config(name)` — returns the active option value (override or default).
3. **Target Scope (`target(name)` … `target_end()`)**:
   - Inherits all project-level settings and hooks, and can override single values (`set_outdir`,
     `set_target_lua`) or append/remove collections (`add_files`, `remove_files`, `add_rules`,
     `add_defines`, `add_i18n`).
   - Calling another `target("other")` implicitly closes the previous target.
   - If `build_all()` is called with no explicit `target(...)` blocks, a default target named after
     `set_project(...)` is built from root-level declarations.

## 3. Built-In `add_rules(...)` Presets for `build.ers`

| Rule Name | Effect on `EraWorkspaceOptions` |
| :--- | :--- |
| `"era.strict_roles"` | `StrictFileSeparation = true` (enforces `.erc`/`.erk`/`.ers` boundaries `ERA217`–`ERA219`) |
| `"era.strict_warnings"` | `TreatWarningsAsErrors = true` |
| `"era.emit_annotations"` | `EmitLuaAnnotations = true` |
| `"era.emit_meta"` | `EmitMetaLua = true` |
| `"era.no_hints"` | `EmitInferredTypeHints = false` |
| `"era.emit_lua"` | `EmitLuaFiles = true` |
| `"era.no_emit_lua"` | `EmitLuaFiles = false` |
| `"mode.debug"` | Defines `DEBUG = true`, keeps inferred type hints enabled |
| `"mode.release"` | Defines `RELEASE = true`, disables inferred hints |

## 4. `add_files` & `remove_files` Glob Semantics

- Patterns are resolved relative to the workspace `BaseDirectory` (normalized `/` separators).
- Supported glob operators:
  - `*` — matches any characters except `/`
  - `**` — matches zero or more path segments (including nested directories)
  - `?` — matches any single character except `/`
- Supported extensions automatically route to EraScript's topological build order:
  1. `.erc` (Config layer)
  2. `.ers` (System/logic script layer)
  3. `.erk` (Kojo/narrative layer)
- `remove_files("kojo/**/debug_*.erk")` subtracts matching paths from the target's file set.
  Files re-added *after* `remove_files` (e.g., inside `if (has_config("include_debug_kojo"))`)
  are included cleanly.

## 5. Xmake-Style `.erc` Parse-Time Desugaring Table

`.erc` exclusively uses Xmake-style function-call syntax (legacy brace-block `.erc` syntax has been
abolished) and desugars directly in `ErcXmakeDesugarer` into `IncludeDecl`, `DefaultsDecl`, and
`ConfigDecl` AST nodes with zero lexer keywords and zero runtime overhead, sharing 100% of
diagnostics (`ERA207`, `ERA217`, `ERA222`, `ERA228`, `ERA229`), `LuaEmitter`, `ParaTranzExtractor`,
`EraFormatter`, and `ErcVisualCodec`:

| Xmake-Style `.erc` Directive | Desugared AST |
| :--- | :--- |
| `includes("a.erc", "b.erc")` | `IncludeDecl("a.erc")`, `IncludeDecl("b.erc")` |
| `no_auto_defaults()` | `DefaultsDecl([], ResetInherited: true)` |
| `defaults()` / `defaults("chara")` … (`defaults_end()`) | `DefaultsDecl(entries, TargetKind: "chara")` |
| Top-level `set_<k>(...)` / `add_<k>(...)` / `remove_<k>(...)` | Grouped into root `DefaultsDecl` |
| `<kind>("key")` … (until next block / `<kind>_end()` / EOF) | `ConfigDecl(kind, key, entries)` (6 core kinds + `mod` in `mod.erc` + host custom kinds) |
| `extends("base_key")` / `inherit("base_key")` | `ConfigEntry("extends", "base_key")` |
| `set_<k>(v)` (1 arg) | `ConfigEntry(k, v)` (auto-wrapped into 1-element array for array fields like `talents`/`values`/`tags`) |
| `set_<k>(v1, v2, ...)` (2+ args) | `ConfigEntry(k, ArrayLiteralExpr([v1, v2, ...]))` |
| `set_range(min, max)` | `ConfigEntry("min", min)`, `ConfigEntry("max", max)` |
| `set_talent(key, value?)` | Merged into `ConfigEntry("add_talents", ObjectLiteralExpr { [key]: value ?? true })` |
| `set_relation(chara, affinity)` | `ConfigEntry("add_relations", ObjectLiteralExpr { [chara]: affinity })` |
| `set_skill(skill, level)` | `ConfigEntry("add_skills", ObjectLiteralExpr { [skill]: level })` |
| `set_schedule_slot(slot, loc)` | `ConfigEntry("add_schedule", ObjectLiteralExpr { [slot]: loc })` |
| `add_<k>(a, b, ...)` | `ConfigEntry("add_" + k, ArrayLiteralExpr([a, b, ...]))` (or single map/array arg as-is) |
| `remove_<k>(a, b, ...)` | `ConfigEntry("remove_" + k, ArrayLiteralExpr([a, b, ...]))` |
| `<kind>_end()` / `defaults_end()` / `mod_end()` | Optional explicit scope terminator |

### Single-Source `.erc` Schema Generation (`[EraConfig]`)
All 6 built-in `.erc` blocks (`EraBuiltInConfigs`), `EraModManifest` (`mod.erc`), and downstream host custom `.erc` blocks are declared with `[EraConfig]` (`EraConfigGenerator`). Never hardcode duplicate desugaring field sets or LSP verb tables — decorate a `partial class` with `[EraConfig("recipe", RegistryName = "Recipes")]` (`[EraConfigField(Symbolic = true)]`, `[EraConfigCompositeVerb]`, `[EraConfigMapVerb]`) and call `RecipeConfig.RegisterToCatalog(catalog)` so `ErcXmakeDesugarer`, `HostTypeCatalog`, `ErcVisualCodec`, `FromConfigDecl`, and `EraLspFeatures` share one generated `EraConfigKindDescriptor`.
