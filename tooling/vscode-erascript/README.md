# EraScript for VS Code

Official VS Code extension for **EraScript (`.ers`)**, **EraConfig (`.erc`)**, and **EraKojo (`.erk`)**.

## Features

- **TextMate Syntax Highlighting** for `.ers`, `.erc`, and `.erk`:
  - `.ers`: template strings with `${...}` expression highlighting, `#assert`/`#run`/`#complete`/`#through` directives, `@Decorator` attributes, `partial class`/`record`/`interface`/`enum`, `StringBuilder`/`Map`/`Result`/`Chara`/`World`, Xmake-style `build.ers` DSL, and Lua-superset syntax.
  - `.erc`: pure Xmake-style declarative scopes (`game(...)`/`chara(...)`/`talent(...)`/`flag(...)`/`item(...)`/`location(...)`/`mod(...)`, `defaults(...)`, `no_auto_defaults()`, `includes(...)`, `extends(...)`, `*_end()`), `set_*`/`add_*`/`remove_*` verbs, hex colors, and object literals.
  - `.erk`: `@TEXT`/`@KOJO`/`@TALK`/`@EVENT`/`@IF`/`@MATCH`/`@RANDOM`/`@WHILE`/`@CHOICE`/`@DO`/`@RETURN` directives, embedded EraScript highlighting inside `@DO`/`@IF`/`[WHEN/LOCK]`, distinct `speaker.expression:` + `{placeholder}` + `[-]`/`[>]` highlighting.
- **Language service**. `EraScript.Lsp` provides diagnostics, completion, hover, signatures, symbols, inlay hints, semantic tokens, navigation, references, rename and formatting. The extension also includes snippets for all three languages.

## Cross-file editing

Completion and Go to Definition see unsaved Era files inside the workspace. Editing an export refreshes diagnostics in open importers. Closing a file restores the saved version. For native Lua modules, save the file to trigger a refresh.

Set `erascript.externalModules` to an object mapping aliases to read-only directories. With `{"shared": "../shared"}`, `@shared/api` resolves inside that directory, and `./helper` in the imported module stays in the same mount.

## Check the active catalog

- In `.erc`, try `chara("aria")` and type `set_`. Field verbs come from `[EraConfig]` descriptors. The server registers `EraModManifest` specifically for `mod.erc`.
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
