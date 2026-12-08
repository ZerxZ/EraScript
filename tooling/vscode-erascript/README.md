# EraScript for VS Code

Official VS Code extension for **EraScript (`.ers`)**, **EraConfig (`.erc`)**, and **EraKojo (`.erk`)**.

## Features

- **TextMate Syntax Highlighting** for `.ers`, `.erc`, and `.erk`:
  - `.ers`: template strings with `${...}` expression highlighting, `#assert`/`#run`/`#complete`/`#through` directives, `@Decorator` attributes, `partial class`/`record`/`interface`/`enum`, `StringBuilder`/`Map`/`Result`/`Chara`/`World`, Xmake-style `build.ers` DSL, and Lua-superset syntax.
  - `.erc`: pure Xmake-style declarative scopes (`game(...)`/`chara(...)`/`talent(...)`/`flag(...)`/`item(...)`/`location(...)`/`mod(...)`, `defaults(...)`, `no_auto_defaults()`, `includes(...)`, `extends(...)`, `*_end()`), `set_*`/`add_*`/`remove_*` verbs, hex colors, and object literals.
  - `.erk`: `@KOJO`/`@TALK`/`@EVENT`/`@IF`/`@MATCH`/`@RANDOM`/`@WHILE`/`@CHOICE`/`@DO`/`@RETURN` directives, embedded EraScript highlighting inside `@DO`/`@IF`/`[WHEN/LOCK]`, distinct `speaker.expression:` + `{placeholder}` + `[-]`/`[>]` highlighting.
- **Built-in Pure C# Language Server (`EraScript.Lsp`) & DAP Debugger (`ers dap`)**:
  - Live syntax & semantic diagnostics (`ERA001`–`ERA401`, including `mod.erc` & VFS boundary validation)
  - Context-aware IntelliSense & auto-completion (`StringBuilder`, `Map`, `Result`, `Chara`, `TalentBag`, `FlagBag`, `Array`, `Math`/`Str`/`Rng`, `.luarc.json`/`*.meta.lua`, `build.ers` & `on_generate(ctx => ...)`, `.erc` Xmake verbs/`extends`/`set_relation`/`set_schedule_slot`/talent keys/`mod.erc`, `.erk` `@` directives & expressions, cross-file `import` paths & symbols)
  - Hover type & documentation cards
  - Cross-file Go to Definition, Find All References, and Rename Symbol (including `.erc` entities & `import`/`includes` paths)
  - Signature Help, Document Outline, Inlay Type Hints, Semantic Tokens, and `EraFormatter` Document Formatting
  - Source-level `.ers` / `.erk` breakpoints, stepping, stack frames, and variable inspection via `ers dap`

## Build, Auto-Generate Grammars & Install Locally

The three `syntaxes/*.tmLanguage.json` files are **auto-generated from the EraScript compiler single source of truth** (`EraLexer`, `ErkKojoParser`, `HostTypeCatalog`, `EraBuildDslGlobals`).

```powershell
cd tooling/vscode-erascript
npm install
npm run gen:grammars   # Regenerate TextMate + CodeMirror + highlight.js from compiler metadata
npm run package        # Regenerate grammars + compile TS + publish EraScript.Lsp + pack .vsix
npm run install:local  # Build, package, and install into local VS Code automatically
```
