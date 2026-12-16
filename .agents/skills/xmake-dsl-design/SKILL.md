---
name: xmake-dsl-design
description: >
  Author EraScript build.ers projects, Xmake-style .erc data and mod.erc manifests.
  Use for scoped defaults, file selection, build options, source generation and custom config verbs.
---

# Xmake-style DSLs in EraScript

Choose the input before choosing the verbs. A `build.ers` script runs on the build host and can use callbacks. A `.erc` file is parsed into static configuration declarations. A `mod.erc` manifest uses the descriptor for `EraModManifest`, which is registered by the Mod loader and by the language server for that filename.

## 6 Core Pillars

1. **Strict Description vs. Script Domain Separation**:
   - **Description domain** (top-level & inside `target()` / `option()` / `chara()` / `talent()`):
     purely declarative `set_*` / `add_*` / `remove_*` configuration — zero side-effect I/O, zero
     imperative loops or `print()`.
   - **Script domain** (`on_file_parsed`, `on_diagnostic`, `before_build`, `after_build`):
     imperative logic, dynamic code generation (`add_build_string`), and diagnostics hooks live
     strictly inside explicit lifecycle callbacks.
2. **Implicit Scope Stack (Zero Handle Noise)**:
   - In `build.ers`, root settings become target defaults. In `.erc`, field calls outside an entity form defaults. Use `defaults("chara")` for a kind-specific group.
   - Entering a block (`target("foo")`, `option("bar")`, `chara("aria")`, `talent("bravery")`)
     pushes that scope automatically. The scope closes implicitly at the next sibling block,
     explicitly via `*_end()`, or at EOF.
3. **Orthogonal `set_*` / `add_*` / `remove_*` Verb Algebra**:
   - **`set_<k>(v)`**: single-value overwrite (or fixed list assignment when passed multiple args,
     e.g., `set_values("light", "dark")`).
   - **`add_<k>(...)`**: append / merge onto inherited collections (`add_files`, `add_rules`,
     `add_defines`, `add_i18n`, `add_talents`).
   - **`remove_<k>(...)`**: subtract specific entries from inherited defaults (`remove_files`,
     `remove_talents`).
4. **Composable Named Rules (`add_rules(...)`)**:
   - Bundle recurring presets into named rules (`"era.strict_roles"`, `"era.emit_annotations"`,
     `"era.emit_meta"`, `"era.strict_warnings"`, `"mode.debug"`, `"mode.release"`) instead of
     copy-pasting raw option flags across every target.
5. **Declarative Configuration Options (`option(...)` + `has_config` / `get_config`)**:
   - Replace magic globals or hardcoded branches with typed `option("...")` declarations
     (`set_default`, `set_values`, `set_description`, `option_end()`).
6. **Hierarchical Composition (`includes(...)`)**:
   - `includes("generators/snapshot.ers")` executes a build helper in the DSL. `includes("template.erc")` contributes config defaults. Prefer `_defaults.erc` for shared directory defaults.

## Quick Mapping in EraScript

Keep data and scene IDs in `.erc`. Author dialogue in `.erk`, including top-level `@TEXT` blocks for static lines displayed in a menu. Include those files in the build. Bind the file-local key in the host instead of introducing a configuration setter for each line.

### `build.ers` (Zero-Footer Xmake-Style Build Manifest + Source Generators)
```ers
set_project("starlight_cafe")
set_version("0.2.0")
set_target_lua("lua54")
add_rules("era.strict_roles", "era.emit_annotations", "era.emit_meta")
add_defines({ PACK_VERSION: 1 })

option("include_debug_kojo")
    set_default(false)
    set_description("Bundle debug kojo files")
option_end()

generator("build_manifest")
    on_generate(ctx => {
        const charas = ctx.configs("chara")
        ctx.add_source("build_manifest.g.ers",
            `export const CHARA_COUNT = ${charas.length}\n`)
    })
generator_end()

target("starlight_cafe")
    set_outdir(OUTPUT_DIR ?? "dist", true)
    add_files("data/**/*.erc", "scripts/**/*.ers", "kojo/**/*.erk")
    remove_files("kojo/**/debug_*.erk")
    add_generators("build_manifest", "era.auto_summary", "era.erc_catalog")
    add_i18n("json", "po", "godot_csv")

    if (has_config("include_debug_kojo")) {
        add_files("kojo/**/debug_*.erk")
    }
target_end()
// Executed via EraRuntime.RunBuildScriptAsync(...) — auto-runs build_all() with zero footer boilerplate!
```

### `.erc` (Unified Pure Xmake-Style Declarative Data — Zero Lexer Keywords + Auto-Include `_defaults.erc`)
> **Note**: Xmake-style DSL is the **only** `.erc` syntax in EraScript — legacy keyword brace blocks (`chara "aria" { ... }`, `defaults { ... }`, `include "..."`) have been completely abolished.

Put shared defaults in `_defaults.erc` or `defaults.erc` inside a directory (or use `defaults("chara")` / `defaults("item")` in root `data/_defaults.erc`) — all descendant `.erc` files inherit them automatically with zero repeated `includes(...)` boilerplate! Use `no_auto_defaults()` to opt out of ancestor defaults, `extends("base_key")` for entity inheritance, or `includes("...")` only for custom-named templates:

```erc
// data/chara/_defaults.erc (auto-inherited by data/chara/**/*.erc)
set_stamina(1000)
set_energy(1000)
add_talents("cheerful")
```

```erc
// data/chara/aria.erc (zero includes boilerplate!)
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_color("#60a5fa")
    add_talents("barista_ace", "gentle")
    set_talent("bravery", 1)
    set_talent("element", "light")
    remove_talents("shy")
```

The character fragment expects definitions for all referenced talents. Add the defaults file to the workspace along with the character. Single-file parsing cannot discover ancestor templates.

### Player preferences

Put `set_file_tags("daily")` before every other declaration to gate a complete `.erc` file. Put `set_event_tags("tea", "festival")` once inside an entity or a `mod(...)` block to add local requirements. Use literal strings. Keep ordinary `set_tags` and `add_tags` for data categories. The structural verbs do not create data fields. Effective restrictions include inherited entities and applicable tagged default templates. For static readers, use `result.GetVisibleConfigs(vm.EventFilter)` after the workspace build.

### Extend a schema

Use `[EraConfig]` on the host model, `[EraConfigField]` for symbolic or collection behavior, `[EraConfigCompositeVerb]` for a multi-field update and `[EraConfigMapVerb]` for an individual map entry. Apply `RegisterToCatalog` before parsing. Check both AST hydration and completion against the same descriptor. For `mod.erc`, pass plain IDs to `add_dependencies`. Structured dependency requirements belong in `mod.json`.

Use `[EraAllowedValues]` for closed choices and `[EraReference]` to link an ID to a configuration kind. Check references after defaults, inheritance and removals. For `set_ingredient(tea, 2)` on a dictionary, the property takes `[EraReference("item", MapKey = true)]`. The amount is the map value. Use `ers schema item` for built-in verbs.

## Anti-Patterns to Avoid

- **Imperative handle threading**: avoid repeating `Workspace.set_*(ws, ...)` in new `build.ers`
  manifests when declarative `set_*`/`add_*`/`target(...)` expresses the same intent cleanly.
- **Mixing side effects into description scope**: keep `add_build_string` and file inspection
  inside `on_file_parsed` / `before_build` / `after_build`, not scattered between `add_files`.
- **Ambiguous verb naming**: never use `set_files` when appending or `add_version` when replacing.
- **Unclosed conditional scopes**: always close `option(...)` with `option_end()` before resuming
  root-level declarations or starting a `target(...)` block.

## References

- Load [references/xmake-dsl-patterns.md](./references/xmake-dsl-patterns.md) for scope rules, built-in `era.*` rules, `.erc` parse-time desugaring table, and multi-target patterns.
