# EraScript for VS Code

Official VS Code extension for **EraScript (`.ers`)**, **EraConfig (`.erc`)**, and **EraKojo (`.erk`)**.

## Features

- **Event tags in `.erk`**. Start a file with `@FILE_TAGS("romance")` to cover the whole chapter. Place `@TAGS("daily")` above `@KOJO` for extra conditions on one section. Add `[TAGS: "daily"]` to individual `@CHOICE` and random `@CASE` entries. Press **Ctrl+Space** for metadata keys. Preview the route with `ers preview story.erk --disable-tag romance`.
- **Content preferences in scripts and configs**. In `.ers`, use `@FILE_TAGS("daily")` before imports, `@TAGS("festival")` above a function, and `tags_enabled("festival")` in expressions. In `.erc`, complete `set_file_tags` at the top or `set_event_tags` inside a block, including `mod(...)`. Existing `set_tags` categories remain independent.

- **TextMate Syntax Highlighting** for `.ers`, `.erc`, and `.erk`:
  - `.ers`: template strings with `${...}` expression highlighting, `#assert`/`#run`/`#complete`/`#through` directives, `@Decorator` attributes, `partial class`/`record`/`interface`/`enum`, `StringBuilder`/`Map`/`Result`/`Chara`/`World`, Xmake-style `build.ers` DSL, and Lua-superset syntax.
  - `.erc`: pure Xmake-style declarative scopes (`game(...)`/`chara(...)`/`talent(...)`/`flag(...)`/`item(...)`/`location(...)`/`mod(...)`, `defaults(...)`, `no_auto_defaults()`, `includes(...)`, `extends(...)`, `*_end()`), `set_*`/`add_*`/`remove_*` verbs, hex colors, and object literals.
  - `.erk`: `@TEXT`/`@ALIAS`/`@KOJO`/`@FRAGMENT`/`@PRESET`/`@LET`/`@SET`/`@LABEL`/`@TALK`/`@EVENT`/`@IF`/`@MATCH`/`@RANDOM`/`@WHILE`/`@CHOICE`/`@DO`/`@RETURN` directives, embedded EraScript highlighting inside `@DO`/`@IF`/`[WHEN/LOCK]`, distinct `speaker.expression:` + `{placeholder}` + `[-]`/`[>]` highlighting.
  - 在 `@IMPORT { greet } FROM "./common.erk"` 后输入 `@CALL` 可补全片段并跳到定义。`[@SHOW mei smile left & @VOICE bell]` 表示同组演出，参数和冲突由编译器检查。
  - 输入 `@SCENE`、`@ANIMATE`、`@MOVE`、`@CAMERA`、`@FACE` 或 `@LOOK` 补全背景、过渡、动作、走位、镜头、表情和外观参数模板。用 `ers preview scenes/intro.erk --root . --timeline intro.html --branches branches.html` 同时导出时间线和分支报告，查看已知时长、候选、锁定与隐藏原因。
  - 预览时可加 `--resources file.json` 核对角色、站位、镜头焦点和配音等键。见[示例清单](../../example/stage-resources.json)。
  - `@LET` 的补全和定义跳转按块作用域处理，`@SET` 左侧列出可写的局部变量和 `@STATE`。跨章重命名只覆盖声明了同一状态的剧本，存档键需另行迁移。`@PRESET` 支持行内演出指令和 `@CALL` 其他预设。资源检查可重复指定 `--locale`，并通过 `--fallback-locale en` 指定后备语言。
  - 用 [两章示例](../../example/README.md#跨章节试走)验证 `--state-in` 和 `--state-out`。`ERA244` 指出无条件段落或标签调用环，`ERA245` 标记无法执行的台词。
  - File-local speaker aliases inherit character expression completions. Explicit section parameters appear inside dialogue braces. Use `ers preview scene.erk --seed 42` to check random pools and scalar calls.
  - Type `@JUMP #` to complete local labels. Definition, references and rename stay inside the current section. Type `[@` in dialogue to list inline commands enabled by the catalog.
- **Language service**. `EraScript.Lsp` provides diagnostics, completion, hover, signatures, symbols, inlay hints, semantic tokens, navigation, references, rename and formatting. The extension also includes snippets for all three languages.

## Cross-file editing

Completion and Go to Definition see unsaved Era files inside the workspace. Editing an export refreshes diagnostics in open importers. Closing a file restores the saved version. For native Lua modules, save the file to trigger a refresh.

Set `erascript.externalModules` to an object mapping aliases to read-only directories. With `{"shared": "../shared"}`, `@shared/api` resolves inside that directory, and `./helper` in the imported module stays in the same mount.

## Editing custom configuration

Open the folder containing `erascript.schema.json`. Version 0.4.7 reads the nearest schema up to the workspace root. Press **Ctrl+Space** for the current block's fields, hover for types and documentation, or type `(` for signature help. The server reloads the catalog when the file changes.

Host authors can save `EraConfigSchema.Export(ContentRegistry.AllDescriptors)` to that file and ship it with the content. Re-export it after changing a binding. The file contains configuration metadata only. The editor uses it without running the game or loading host assemblies. Explicit `EraLspWorkspace.ConfigureCatalog` registrations take priority.

Without a usable schema the server can still recognize a keyed block followed by an indented field call.

```eraconfig
activity("outing")
    set_title("Visit the gallery")
    set_dp_change(-80)
```

The first field can use `set_*`, `add_*` or `remove_*`. An isolated unknown call may still report `ERA217`. This fallback infers the block name only. If a field shows `value: any`, check the exported schema and workspace root. Reserve `erascript.actorConfigKinds` for speaker configurations.

## Editing stories

- Press F12 on `@CALL`, `@JUMP` or an imported name to open the exact declaration. References and rename follow explicit imports by resolved file. F12 on a speaker alias opens its declaration, then the indexed actor.
- Press `Ctrl+.` at a missing call to import the fragment or preset. Other quick fixes suggest nearby names for calls, labels and assignments, or a local declaration for an unbound assignment.
- Enter `@MOVE aria ` to see positions. Inline stage actions and voice keys use the same metadata as `ers preview`. The closest `stage-resources.json` up to the workspace root supplies keys for all locales. Save the manifest to refresh suggestions.
- Add `"erascript.actorConfigKinds": ["rival", "resident"]` in workspace settings to include custom speaker configurations. Built-in `chara` wins ties, then the first listed kind. The setting affects editing only. Use generated descriptors for complete schema support.

See [the two-chapter example](../../example/README.md#跨章节试走) and [the editor guide](../../docs/LSP_AND_DEBUGGER.md#剧本导航与快速修复).

## Check the active catalog

- In `.erc`, try `chara("aria")` and type `set_`. Field verbs come from `[EraConfig]` descriptors. The server registers `EraModManifest` specifically for `mod.erc`.
- Fields marked `[EraAllowedValues]` suggest valid options. `[EraReference]` provides completion and navigation to the declared entity kind, including map keys and values. Register custom types in the embedded server. Run `ers schema chara` to inspect built-in signatures.
- Type `@TEXT` at the top level and indent the body to author static UI lines. Use `@TEXT reply: Meet at the pier` for one line or the `texts` snippet for a group. Each key appears as a constant in the outline. Type `{#` to complete local keys. Hover, go to definition, find references and rename work on the entire dotted key within the file. Use `@KOJO` for lines that play during an event.
- Use the `speaker` snippet or type `mei.smile:` and press Enter. Each indented line is a separate utterance. Inside the block, `.happy: Hello!` changes one line and `>` marks narration. Dedent to change speakers. The `mei:` completion uses the default expression.
- Use `mei,lin.` for expressions shared by both speakers. Type `@CALL ` or `@JUMP ` to find sections defined later in the file.
- After a spoken line type a space and `[` to complete `ID`, `VOICE`, `SPEED`, `AUTO`, `AS` or `LOG`. With dialogue playback enabled, `[-]` or `[PAUSE]` waits for a click and `[WAIT 0.3]` waits for a timer. Place `[>]` at the end of the text before any options to skip only the default prompt.
- End a section after the last line or use `@RETURN` to exit early. With the corresponding host components installed, write `@SHOW aria smile left` for cast cues and `@CAPTION Three days later` for literal text. Use `@CAPTION(message)` to pass a script variable.
- In `.erk`, try `@TALK(` for hook parameters and `@BGM "theme", ` for command signatures. `[EraKojoHook]` and `[EraKojoLibrary]` also supply choice metadata and inline pacing completions. A command still needs a host implementation when executed.
- Test a registered configuration kind with two open files. Use **Go to Definition** on a base key in `extends("latte")`. Renaming that custom key updates its declaration and explicit inheritance references of the same kind. Review other game-specific string references separately.
- For game-specific declarations, configure `EraLspWorkspace.ConfigureCatalog` in a custom server. Set `erascript.lsp.serverPath` to that server's DLL or executable and run **EraScript: Restart Language Server**. Registering a descriptor in a game process does not change the bundled server or the static TextMate files.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Duplicate diagnostics after upgrading | Run **Developer: Reload Window** once to unload the previous client. Check the **EraScript Language Server** output channel for the server path |
| Highlighting works but diagnostics are missing | Enable `erascript.lsp.enable`. For a DLL, check the .NET 10 runtime and `erascript.lsp.dotnetPath`. Use `erascript.lsp.verbose` for server logs |
| An external import reports `ERA226` | Check the workspace root and the alias-to-directory mapping in `erascript.externalModules` |
| A breakpoint is never hit | `ers dap` is a separate adapter. The game host must report source positions and frames to the same `EraDebugger` used by the session |

See the [LSP and debugger guide](../../docs/LSP_AND_DEBUGGER.md) and [generator examples](../../docs/GENERATORS_AND_LOCALIZATION.md).

## Build, Auto-Generate Grammars & Install Locally

The three `syntaxes/*.tmLanguage.json` files are **auto-generated from the EraScript compiler single source of truth** (`EraGrammarSpec`, `EraLexer`, `EraBuiltInKojo`, `HostTypeCatalog`, `EraBuildDslGlobals`).

```powershell
Set-Location tooling/vscode-erascript
npm install
npm run gen:grammars   # Regenerate TextMate + CodeMirror + highlight.js from compiler metadata
npm run package        # Regenerate grammars + compile TS + publish EraScript.Lsp + pack .vsix
npm run install:local  # Build, package, and install into local VS Code automatically
```
