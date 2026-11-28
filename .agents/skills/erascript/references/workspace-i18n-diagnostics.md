# EraWorkspace, Multi-Format Localization & Diagnostics Reference

## 1. `EraWorkspace` (C# & `build.ers` Metaprogramming)

### C# API (`EraScript.Workspace`)
- `EraWorkspace.Create(name, options)` — isolated workspace with `BaseDirectory`, `OutputDirectory`,
  `TargetLua`, `EmitLuaFiles`, `ExportLocalizationFormats`, `SourceLocale`, `TargetLocale`,
  `TreatWarningsAsErrors`, `Catalog`, `ComptimeDefines`.
- `ws.Define(key, value)` — injects compile-time constants for `#assert` / `#run`.
- `ws.AddBuildFile(path)` / `ws.AddBuildDirectory(dir, "*.ers", recursive: true)` / `ws.AddBuildString(vpath, source)`.
- `ws.OnMessage(msg => ...)` / `ws.OnMessageAsync(...)` — subscribes to
  `PhaseChanged`, `FileAdded`, `FileParsed`, `TypeChecked`, `CodeEmitted`, `ParaTranzExtracted`,
  `Diagnostic`, `Complete`. Listeners can call `ws.AddBuildString(...)` mid-build to inject generated `.ers` files.
- `await ws.BuildAsync(ct)` → returns `EraWorkspaceBuildResult` (units, diagnostics, ParaTranz entries, messages, exported paths).

### `build.ers` API (Enable via `rt.UseWorkspace(baseDir)`)
- `Workspace.create(name)` → `wsId: int`
- `Workspace.define(wsId, key, value)`
- `Workspace.set_target(wsId, "lua51" | "luajit" | "lua52" | "lua53" | "lua54" | "luau")`
- `Workspace.set_output(wsId, outputDir, emitLua = true)`
- `Workspace.set_strict(wsId, treatWarningsAsErrors)`
- `Workspace.export_localization(wsId, "json" | "po" | "csv" | "tsv" | "godot_csv")`
- `Workspace.add_build_file(wsId, filePath)` / `Workspace.add_build_dir(wsId, dirPath, pattern = "*.ers")` / `Workspace.add_build_string(wsId, virtualPath, source)`
- `Workspace.on_message(wsId, msg => { ... })` — `msg` has `kind`, `workspace`, `file`, `phase`, `lua_code`, `code`, `severity`, `message`, `paratranz_count`.
- `const report = Workspace.build(wsId)` — returns `{ workspace, success, file_count, error_count, warning_count, paratranz_count, lua_by_file, localization_paths }`.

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
| `ERA301` | Warning | TypeChecker | Backtick template string used in character dialogue call; switch to `"..."` + `{placeholder}` for ParaTranz. |
| `ERA302` | Warning | Localization | Unbalanced or mismatched `{placeholder}` between source and translation. |
| `ERA303` | Warning | Localization | Unbalanced or mismatched `[tag]` between source and translation. |
