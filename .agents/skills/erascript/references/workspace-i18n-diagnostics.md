# EraWorkspace, Multi-Format Localization & Diagnostics Reference

## 1. `EraWorkspace` (C# & `build.ers` Metaprogramming)

### C# API (`EraScript.Workspace`)
- `EraWorkspace.Create(name, options)` — isolated workspace with `BaseDirectory`, `OutputDirectory`,
  `TargetLua`, `EmitLuaFiles`, `EmitLuaAnnotations`, `EmitMetaLuaFile`, `EmitLuaRcJson`,
  `ExportLocalizationFormats`, `SourceLocale`, `TargetLocale`, `TreatWarningsAsErrors`,
  `StrictFileSeparation`, `Catalog`, `ComptimeDefines`.
- **Native Lua / EmmyLua / LuaLS / `.luarc.json` interop (no `.d.ers` files)**:
  - `ws.UseLuaRc(".luarc.json")` — reads `runtime.version` → `TargetLua`, `runtime.builtin` → Lua stdlib, `workspace.library` → auto-infers both EmmyLua/LuaLS `---@meta` and plain `.lua` files, `diagnostics.globals`.
  - `ws.AddLuaLibrary(pathOrDir)` / `ws.UseLuaStdLib(target)` — directly infers `.lua` files and Lua built-in libraries into `Compiler.Catalog`.
  - `Options.EmitLuaAnnotations = true` — emits inline `---@class`/`---@enum`/`---@generic`/`---@param`/`---@return` into compiled `.lua`.
  - `Options.EmitMetaLuaFile = true` & `Options.EmitLuaRcJson = true` — emits `meta/<name>.meta.lua` (`---@meta`) and `.luarc.json`.
- `ws.Define(key, value)` — injects compile-time constants for `#assert` / `#run`.
- `ws.AddBuildFile(path)` / `ws.AddBuildDirectory(dir, pattern: null, recursive: true)` (discovers `.erc`, `.erk`, `.ers` automatically) / `ws.AddDataDirectory(dir)` (alias `AddConfigDirectory`, `*.erc`) / `ws.AddScriptDirectory(dir)` (`*.ers`) / `ws.AddKojoDirectory(dir)` (`*.erk`) / `ws.AddBuildString(vpath, source)`.
- **Layered compilation order**: `EraWorkspace` always compiles **`.erc` → `.ers` → `.erk`** regardless of registration order, automatically registering `.erc`-declared `trait` and `chara` keys into `Compiler.Catalog` before checking `.ers` and `.erk`.
- `ws.OnMessage(msg => ...)` / `ws.OnMessageAsync(...)` — subscribes to
  `PhaseChanged`, `FileAdded`, `FileParsed`, `TypeChecked`, `CodeEmitted`, `ParaTranzExtracted`,
  `Diagnostic`, `Complete` (each includes `FileKind`). Listeners can call `ws.AddBuildString(...)` mid-build.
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

| `LocalizationFormat` | `build.ers` Alias | Extension | Notes |
| :--- | :--- | :--- | :--- |
| `ParaTranzJson` | `"json"` / `"paratranz"` | `.paratranz.json` | Native paratranz.cn JSON (`key`, `original`, `translation`, `context`, `stage`) |
| `GettextPo` | `"po"` / `"gettext"` | `.po` | Uses `msgctxt` for unique key, `#.` for context; works with Poedit / Weblate / Godot 4 |
| `Csv` | `"csv"` | `.csv` | RFC 4180 compliant (multiline + quote escaping) |
| `Tsv` | `"tsv"` | `.tsv` | Tab-separated table |
| `GodotCsv` | `"godot_csv"` | `.godot.csv` | Godot 4 native `keys,zh_CN,en` format |

Use `LocalizationCodec.ValidateTranslations(entries)` to verify translated entries preserve all
`{placeholder}` names (`ERA302`) and `[tag]` tokens (`ERA303`).

## 3. Complete Diagnostic Codes (`ERA001`–`ERA303`)

| Code | Severity | Phase | Cause & Fix |
| :--- | :--- | :--- | :--- |
| `ERA001` | Error | Lexer | Unterminated block comment `/* ... */`. |
| `ERA002` | Error | Lexer | Unterminated string literal `"..."`. |
| `ERA003` | Error | Lexer | Unterminated template string `` `...` `` or interpolation `${...}`. |
| `ERA004` | Error | Lexer | Unexpected/illegal character in source. |
| `ERA005` | Error | Lexer | Malformed numeric literal. |
| `ERA100` | Error | Parser | Syntax error (check missing braces, commas, or expression structure). |
| `ERA201` | Error | TypeChecker | Reassigning a `const` variable; change to `let`. |
| `ERA202` | Error | TypeChecker | Assigning to a `readonly` class field. |
| `ERA203` | Error | TypeChecker | Accessing member on nullable `T?`; narrow with `if (x is null) return` or use `?.` / `??`. |
| `ERA204` | Error | TypeChecker | Type mismatch in assignment, default parameter, return value, call argument, `record with`, or `Map<K, V>` key. |
| `ERA205` | Error | TypeChecker | Interface not found or class failed to implement required public interface method. |
| `ERA206` | Error | TypeChecker | Unknown type, enum member, record field, class/host/interface member, private member access, or unknown character expression. |
| `ERA207` | Error | TypeChecker | Unknown trait key on `chara.traits.<key>` (not registered in `TraitKey` whitelist). |
| `ERA208` | Warning | TypeChecker | `switch` expression missing `_` wildcard arm (may evaluate to `null`). |
| `ERA209` | Error | TypeChecker | Ambiguous `using` member across multiple targets; qualify receiver explicitly. |
| `ERA210` | Error | Comptime | `#assert(...)` evaluated to `false` at compile time. |
| `ERA211` | Error | Comptime | `#assert` condition or `#run` expression is not compile-time evaluable. |
| `ERA212` | Error | TypeChecker | `#complete` applied to non-enum or missing enum members in `switch #complete`. |
| `ERA213` | Error | TypeChecker | `#through` used outside a `switch` statement `case` arm. |
| `ERA214` | Warning | TypeChecker | Reading an undeclared property on an object literal shape (likely typo; non-blocking). |
| `ERA215` | Error | TypeChecker | Wrong number of generic type arguments (or passing `<...>` to a non-generic target). |
| `ERA216` | Error | TypeChecker | Generic type argument does not satisfy `<T: IConstraint>` interface constraint. |
| `ERA217` | Error | TypeChecker | Disallowed top-level runtime function/class/statement inside a `.erc` config/character file; move to `.erk` or `.ers`. |
| `ERA218` | Error | TypeChecker | Disallowed static config block (`chara`/`trait`/`defaults`/`include`) inside a `.erk` kojo file; move to `.erc`. |
| `ERA219` | Error | TypeChecker | Under `StrictFileSeparation`, config blocks or kojo hooks (`@Talk`/`@Duel`) are disallowed inside `.ers`; move to `.erc`/`.erk`. |
| `ERA220` | Error | Workspace | Circular `import` / `include` dependency detected across files. |
| `ERA221` | Error | TypeChecker | Imported symbol does not exist in target `.ers` or `.lua` module. |
| `ERA222` | Error | TypeChecker | Invalid 3-mode talent assignment (`bool` / `graded` out-of-range / `enum` invalid value) or invalid `flag`/`item`/`chara` field in `.erc`. |
| `ERA223` | Error | TypeChecker | Forbidden custom `<T>` generic declaration/type-arg or low-level metatable/type-reflection op (`setmetatable`/`getmetatable`/`rawget`/`rawset`/`typeof`/`keyof`); use concrete types, `interface`, `Map<K, V>`, or gradual inference for readable game scripts. |
| `ERA227` | Error | TypeChecker | Variadic parameter `...args` is not in the final position, declares a default value, or has a non-array type annotation. |
| `ERA228` | Error | Workspace / TypeChecker | Duplicate `.erc` entity key / numeric `id` across workspace, or duplicate `@CHOICE` ID within a `.erk` choice group. |
| `ERA229` | Error | Workspace | Dangling `.erc` cross-reference (`extends`, `relations`, `schedule`, `connections`) pointing to an undeclared entity key, or cyclic `extends` chain. |
| `ERA301` | Warning | TypeChecker | Backtick template string used in character dialogue call; switch to `"..."` + `{placeholder}` for ParaTranz. |
| `ERA302` | Warning | Localization | Unbalanced or mismatched `{placeholder}` between source and translation. |
| `ERA303` | Warning | Localization | Unbalanced or mismatched `[tag]` between source and translation. |
| `ERA401` | Info | Style / Compat | Valid native Lua compatibility syntax detected in `.ers` (`local`, `then...end`, `for ... do ... end`, `repeat...until`, `obj:m()`, `#`, `..`); legal and runnable, but idiomatic EraScript syntax is recommended. Can be disabled via `EraDiagnosticOptions` (`WithoutLuaCompatHints()` / `Quiet()` / `SuppressedCodes`), `rt.SuppressHints()`, `Workspace.set_hints(ws, false)`, or `.luarc.json` `"diagnostics.disable"`. |
