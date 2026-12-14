# EraScript for VS Code

Official VS Code extension for **EraScript (`.ers`)**, **EraConfig (`.erc`)**, and **EraKojo (`.erk`)**.

## Features

- **TextMate Syntax Highlighting** for `.ers`, `.erc`, and `.erk`:
  - `.ers`: template strings with `${...}` expression highlighting, `#assert`/`#run`/`#complete`/`#through` directives, `@Decorator` attributes, `partial class`/`record`/`interface`/`enum`, `StringBuilder`/`Map`/`Result`/`Chara`/`World`, Xmake-style `build.ers` DSL, and Lua-superset syntax.
  - `.erc`: pure Xmake-style declarative scopes (`game(...)`/`chara(...)`/`talent(...)`/`flag(...)`/`item(...)`/`location(...)`/`mod(...)`, `defaults(...)`, `no_auto_defaults()`, `includes(...)`, `extends(...)`, `*_end()`), `set_*`/`add_*`/`remove_*` verbs, hex colors, and object literals.
  - `.erk`: `@KOJO`/`@TALK`/`@EVENT`/`@IF`/`@MATCH`/`@RANDOM`/`@WHILE`/`@CHOICE`/`@DO`/`@RETURN` directives, embedded EraScript highlighting inside `@DO`/`@IF`/`[WHEN/LOCK]`, distinct `speaker.expression:` + `{placeholder}` + `[-]`/`[>]` highlighting.
- **Language service**. `EraScript.Lsp` provides diagnostics, completion, hover, signatures, symbols, inlay hints, semantic tokens, navigation, references, rename and formatting. The extension also includes snippets for all three languages.

## Check the active catalog

- In `.erc`, try `chara("aria")` and type `set_`. Field verbs come from `[EraConfig]` descriptors. The server registers `EraModManifest` specifically for `mod.erc`.
- In `.erk`, try `@TALK(` for hook parameters and `@BGM "theme", ` for command signatures. `[EraKojoHook]` and `[EraKojoLibrary]` also supply choice metadata and inline pacing completions. A command still needs a host implementation when executed.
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
