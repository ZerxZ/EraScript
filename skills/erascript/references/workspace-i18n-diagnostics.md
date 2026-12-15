# EraWorkspace, Multi-Format Localization & Diagnostics Reference

## 1. `EraWorkspace` (C# & `build.ers` Metaprogramming)

### C# API (`EraScript.Workspace`)
- `EraWorkspace.Create(name, options)` — isolated workspace with `BaseDirectory`, `OutputDirectory`,
  `TargetLua`, `EmitLuaFiles`, `EmitLuaAnnotations`, `EmitMetaLuaFile`, `EmitLuaRcJson`,
  `ExportLocalizationFormats`, `SourceLocale`, `TargetLocale`, `TreatWarningsAsErrors`,
  `StrictFileSeparation`, `Catalog`, `ComptimeDefines`.
- **Native Lua / EmmyLua / LuaLS / `.luarc.json` interop (no `.d.ers` files)**:
  - `ws.UseLuaRc(".luarc.json")` — reads `runtime.version` → `TargetLua`, `runtime.builtin` → static signatures, `workspace.library` → auto-infers both EmmyLua/LuaLS `---@meta` and plain `.lua` files, `diagnostics.globals`.
  - `ws.AddLuaLibrary(pathOrDir)` / `ws.UseLuaStdLib(target)` — directly infers `.lua` files and Lua built-in libraries into `Compiler.Catalog`.
  - `Options.EmitLuaAnnotations = true` — emits inline `---@class`/`---@enum`/`---@generic`/`---@param`/`---@return` into compiled `.lua`.
  - `Options.EmitMetaLuaFile = true` & `Options.EmitLuaRcJson = true` — emits `meta/<name>.meta.lua` (`---@meta`) and `.luarc.json`.
- `ws.Define(key, value)` — injects compile-time constants for `#assert` / `#run`.
- `ws.AddBuildFile(path)` / `ws.AddBuildDirectory(dir, searchPattern: null, recursive: true)` (discovers `.erc`, `.erk`, `.ers` automatically) / `ws.AddDataDirectory(dir)` (alias `AddConfigDirectory`, `*.erc`) / `ws.AddScriptDirectory(dir)` (`*.ers`) / `ws.AddKojoDirectory(dir)` (`*.erk`) / `ws.AddBuildString(vpath, source)`.
- **Layered compilation order**: `EraWorkspace` always compiles **`.erc` → `.ers` → `.erk`** regardless of registration order, automatically registering `.erc`-declared `talent`, `chara`, and `flag` keys into `Compiler.Catalog` before checking `.ers` and `.erk`.

### Catalog setup

Use `new EraWorkspaceOptions { Catalog = rt.Compiler.Catalog }` to share the host's catalog or apply the generated registrations to `ws.Compiler.Catalog` before building. Use `CheckAsync()` for a report without workspace writes. It consumes queued sources and preserves in-memory emission events. Listeners see the original output options. A separately launched CLI has its own catalog. For Lua interop, `ws.UseLuaRc(".luarc.json", loadStdLib: false)` skips built-in signatures while loading project metadata. Runtime files still need a resolver or mounted file system.

### Recommended Declarative Xmake-Style `build.ers` (Executed via `rt.RunBuildScriptAsync(...)` or `ers build`)
```ers
set_project("starlight_cafe")
set_version("0.2.0")
set_target_lua(LuaTarget.Lua54)
set_outdir("dist", true)
add_rules(EraRule.StrictRoles, EraRule.EmitAnnotations, EraRule.EmitMeta)
add_defines({ MASTER_LP: 8000 })

target("core")
    add_files("data/**/*.erc", "scripts/**/*.ers", "kojo/**/*.erk")
    add_generators(EraGenerator.AutoSummary, EraGenerator.ErcCatalog)
    add_i18n(I18n.Json, I18n.Po, I18n.GodotCsv)
target_end()
```
- `ws.OnMessage(msg => ...)` / `ws.OnMessageAsync(...)` — subscribes to
  `PhaseChanged`, `FileAdded`, `FileParsed`, `SourceGenerated`, `TypeChecked`, `CodeEmitted`, `ParaTranzExtracted`,
  `Diagnostic`, `Complete` (`FileKind` is nullable). Listeners can call `ws.AddBuildString(...)` mid-build.
- `await ws.BuildAsync(ct)` → returns `EraWorkspaceBuildResult` (units with `FileKind`, diagnostics, ParaTranz entries, messages, exported paths; Lua outputs are `.erc.lua`, `.erk.lua`, `.lua` to avoid filename collisions).

### `build.ers` API (Enable via `rt.UseWorkspace(baseDir)`)
- `Workspace.create(name)` → `wsId: int`
- `Workspace.define(wsId, key, value)`
- `Workspace.set_target(wsId, "lua51" | "luajit" | "lua52" | "lua53" | "lua54" | "luau")`
- `Workspace.set_output(wsId, outputDir, emitLua = true)`
- `Workspace.set_strict(wsId, treatWarningsAsErrors)` / `Workspace.set_strict_roles(wsId, strictFileSeparation)`
- `Workspace.use_luarc(wsId, path = ".luarc.json")` / `Workspace.add_lua_lib(wsId, path)` / `Workspace.use_lua_stdlib(wsId, target = "lua54")`
- `Workspace.emit_annotations(wsId, enabled = true)` / `Workspace.emit_meta(wsId, emitMetaLua = true, emitLuaRc = true)`
- `Workspace.export_localization(wsId, "json" | "po" | "csv" | "tsv" | "godot_csv")`
- `Workspace.add_build_file(wsId, filePath)` / `Workspace.add_build_dir(wsId, dirPath, pattern = "*")` / `Workspace.add_data_dir(wsId, dirPath)` (alias `add_config_dir`) / `Workspace.add_script_dir(wsId, dirPath)` / `Workspace.add_kojo_dir(wsId, dirPath)` / `Workspace.add_build_string(wsId, virtualPath, source)`
- `Workspace.on_message(wsId, msg => { ... })` — `msg` has `kind`, `workspace`, `file`, `file_kind`, `phase`, `lua_code`, `code`, `severity`, `message`, `paratranz_count`.
- `const report = Workspace.build(wsId)` — returns `{ workspace, success, file_count, config_count, kojo_count, script_count, error_count, warning_count, paratranz_count, lua_by_file, localization_paths }`.

## 2. Multi-Format Localization (`LocalizationCodec`)

Use the current source and the actual language pack for coverage. A resolved table already contains fallback text. `EraTranslationCatalog.Compare` classifies each key as `ready`, `added`, `untranslated`, `changed`, `invalid` or `removed`. Only `ready` preserves a translation and its stage in `Synchronize()`. Source order and current context win. `Items.Where(row => row.NeedsReview)` keeps prior originals and translations for changed, invalid and removed keys. Keep the review file outside the runtime locale directory.

The CLI commands `status`, `diff`, `sync` and `check` take the source file first. `validate` takes the translated file first. Use `--json` to parse reports. A successful `status` gives counts. Use `check` for pass or fail. `--allow-missing` permits added or blank translations and still rejects stale, invalid and removed entries. A renamed key is removed plus added.

Register configuration descriptors before compiling. `[EraConfigField(Localized = true)]` includes direct string literals and immediate list or map values. The exported keys use canonical field names, one-based list positions and original map keys. A mapping callback receives the relative path such as `lines.2` and its original literal. Returning `null` keeps the original. Set `includeConventions: false` in `EraConfigLocalization.Map` when only explicit opt-ins should be displayed.

Each `@TEXT` block is one translation unit, including its line breaks. For `kojo/aria/opening.erk`, `@TEXT greeting` becomes `kojo.aria.opening.text.greeting`. A file outside the character tree uses `<file-stem>.text.<key>`. Check for collisions when merging equally named files. Read `unit.CompileResult.KojoTexts` for the original key, body and source span.

A speaker header such as `mei.smile:` adds no translation. Every indented spoken line has its own entry. Append ` [ID: station.greet]` for a stable key such as `kojo.mei.port.line.station.greet` in `kojo/mei/port.erk`. Preserve it across rewrites, expression changes and section renames. Untagged speech retains the hash-based key. Preserve pacing tags in the translated string, relocating them as needed. Keep options out of translated text.

Inspect `build.ParaTranzEntries` after a successful build. `[EraKojoCommand("BANNER", Localized = true)]` registers a text function for extraction when its library is registered. Check literal text and aliases. Preserve `{placeholder}` and `[tag]` in translations. Call `LocalizationCodec.ValidateTranslations(entries)` or `ers i18n validate translated.po source.po`.

| `LocalizationFormat` | `build.ers` Alias | Extension | Notes |
| :--- | :--- | :--- | :--- |
| `ParaTranzJson` | `"json"` / `"paratranz"` | `.paratranz.json` | Native paratranz.cn JSON (`key`, `original`, `translation`, `context`, `stage`) |
| `GettextPo` | `"po"` / `"gettext"` | `.po` | Uses `msgctxt` for unique key, `#.` for context; works with Poedit / Weblate / Godot 4 |
| `Csv` | `"csv"` | `.csv` | RFC 4180 compliant (multiline + quote escaping) |
| `Tsv` | `"tsv"` | `.tsv` | Tab-separated table |
| `GodotCsv` | `"godot_csv"` | `.godot.csv` | Godot 4 native `keys,zh_CN,en` format |

Use `LocalizationCodec.ValidateTranslations(entries)` to verify translated entries preserve all
`{placeholder}` names (`ERA302`) and `[tag]` tokens (`ERA303`).

## 3. Diagnostic codes (`ERA001`–`ERA401`)

| Code | Severity | Phase | Cause & Fix |
| :--- | :--- | :--- | :--- |
| `ERA001` | Error | Lexer | Unterminated block comment `/* ... */`. |
| `ERA002` | Error | Lexer | Unterminated string literal `"..."` or illegal fullwidth punctuation separator. |
| `ERA003` | Error | Lexer | Unterminated template string `` `...` `` or interpolation `${...}`. |
| `ERA004` | Error | Lexer | Unexpected/illegal character in source. |
| `ERA005` | Error | Lexer | Malformed or out-of-range numeric literal. |
| `ERA100` | Error | Parser | Syntax error (or abolished legacy brace `.erc` syntax — convert to Xmake DSL `chara("key")` + `set_*`). |
| `ERA201` | Error | TypeChecker | Reassigning a `const` variable; change to `let`. |
| `ERA202` | Error | TypeChecker | Undeclared identifier or assigning to a `readonly` class field. |
| `ERA203` | Error | TypeChecker | Accessing member on nullable `T?`; narrow with `if (x is null) return` or use `?.` / `??`. |
| `ERA204` | Error | TypeChecker | Type mismatch in assignment, default parameter, return value, call argument, `record with`, or `Map<K, V>` key. |
| `ERA205` | Error | TypeChecker | Interface not found or class failed to implement required public interface method. |
| `ERA206` | Error | TypeChecker | Unknown type, enum member, record field, class/host/interface member, private member access, or unknown character expression. |
| `ERA207` | Error | TypeChecker | Unknown talent key on `chara.talents.<key>` or `.erc` `add_talents` / `set_talent` (not registered in `TalentKey` whitelist). |
| `ERA208` | Warning | TypeChecker | `switch` expression missing `_` wildcard arm (may evaluate to `null`). |
| `ERA209` | Error | TypeChecker | Ambiguous `using` member across multiple targets; qualify receiver explicitly. |
| `ERA210` | Error | Comptime | `#assert(...)` evaluated to `false` at compile time. |
| `ERA211` | Error | Comptime | `#assert` condition or `#run` expression is not compile-time evaluable. |
| `ERA212` | Error | TypeChecker | `#complete` applied to non-enum or missing enum members in `switch #complete`. |
| `ERA213` | Error | TypeChecker | `#through` used outside a `switch` statement `case` arm. |
| `ERA214` | Warning | TypeChecker | Reading an undeclared property on an object literal shape (likely typo; non-blocking). |
| `ERA215` | Error | TypeChecker | Wrong number of type arguments on built-in `Map<K, V>` / `Result<T, E>`. |
| `ERA216` | Error | TypeChecker | Unsatisfied type constraint. |
| `ERA217` | Error | TypeChecker | Disallowed top-level runtime function/class/statement inside a `.erc` config file; move to `.erk` or `.ers`. |
| `ERA218` | Error | TypeChecker | Disallowed static config scope (`chara`/`talent`/`defaults`/`includes`/`no_auto_defaults`) inside a `.erk` kojo file; move to `.erc`. |
| `ERA219` | Error | TypeChecker | Under `StrictFileSeparation`, Xmake config scopes or kojo hooks (`@Talk`/`@Event`) are disallowed inside `.ers`; move to `.erc`/`.erk`. |
| `ERA220` | Error | Workspace | Circular `import` / `includes` dependency detected across files. |
| `ERA221` | Error | TypeChecker | Imported symbol does not exist in target `.ers` or `.lua` module. |
| `ERA222` | Error | TypeChecker | Invalid 3-mode talent assignment (`bool` / `graded` out-of-range / `enum` invalid value) or invalid `.erc` field, including out-of-range numeric literals and incorrect list elements or map values in registered schemas. Also check required fields, length and range constraints on merged data. |
| `ERA223` | Error | TypeChecker | Forbidden custom `<T>` generic declaration/type-arg or low-level metatable/type-reflection op (`setmetatable`/`getmetatable`/`rawget`/`rawset`/`typeof`/`keyof`); use concrete types, `interface`, `Map<K, V>`, `Result<T, E>`, or gradual inference. |
| `ERA224` | Error | PartialMerger | Duplicate type declaration missing `partial`, duplicate member across `partial` declarations, or multiple primary constructors on `partial class`. |
| `ERA225` | Error | Generator | `@AutoSummary` (or source generator) applied to a non-`partial` class; add `partial class`. |
| `ERA226` | Error | Security / VFS | Sandbox boundary violation: a path outside the allowed root, absolute path import, symlink escape, write to read-only VFS, or unauthorized external `@alias/...` namespace. |
| `ERA227` | Error | TypeChecker | Variadic parameter `...args` is not in the final position, declares a default value, or has a non-array type annotation. |
| `ERA228` | Error | Workspace / TypeChecker | Duplicate `.erc` entity key / numeric `id` across workspace, or duplicate `@CHOICE` ID within a `.erk` choice group. |
| `ERA229` | Error | Compiler / Workspace | Cyclic `extends` in a file or across files. The workspace checks missing parents and merged `[EraReference]` values, including `relations` keys, `schedule` values and `connections` elements. |
| `ERA230` | Error | Modding | Missing required Mod dependency or installed dependency version below `MinVersion`. |
| `ERA231` | Error | Modding | Circular Mod dependency detected across `mod.json` / `mod.erc` manifests. |
| `ERA232` | Error | Modding | Active Mod conflicts with an entry in `incompatible_with`. |
| `ERA233` | Error | Modding | Host game version is lower than Mod's required `min_game_version`. |
| `ERA234` | Error | Modding | Duplicate Mod ID detected in `mods/`. |
| `ERA235` | Error | Modding | Invalid Mod ID format (use letters, digits, `.`, `_` or `-`, with no leading or trailing dot). |
| `ERA301` | Warning | TypeChecker | Backtick template string used in character dialogue call; switch to `"..."` + `{placeholder}` for ParaTranz. |
| `ERA302` | Warning | Localization | Unbalanced or mismatched `{placeholder}` between source and translation. |
| `ERA303` | Warning | Localization | Unbalanced or mismatched `[tag]` between source and translation. |
| `ERA401` | Info | Style / Compat | Valid native Lua compatibility syntax detected in `.ers` (`local`, `then...end`, `for ... do ... end`, `repeat...until`, `obj:m()`, `#`, `..`); legal and runnable, but idiomatic EraScript syntax is recommended. |

## Host build diagnostics

`ERAGEN001`–`ERAGEN009` are emitted during C# compilation. Inspect the annotated C# declaration or registry first. For overload conflicts assign distinct `[EraName]` values. For unsupported helpers use `[EraIgnore]`. For missing constructors verify public parameters against property names and types. Run the upstream `GeneratorDriverTests` suite for source diagnostics and cache behavior.

For `ERAGEN009` inspect the property type, bound order, length, duplicate choices and reference position. A map key and a map value may each have one target. For `ERA229` inspect the original source location after applying defaults, inheritance and collection edits.
