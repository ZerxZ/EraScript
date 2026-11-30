# EraScript for VS Code

Official VS Code extension for **EraScript (`.ers`)**, **EraConfig (`.erc`)**, and **EraKojo (`.erk`)**.

## Features

- **TextMate Syntax Highlighting** for `.ers`, `.erc`, and `.erk`:
  - `.ers`: template strings with `${...}` expression highlighting, `#assert`/`#run`/`#complete`/`#through` directives, `@Decorator` attributes, `partial class`/`record`/`interface`/`enum`, `StringBuilder`/`Map`/`Chara`/`World`, Xmake-style `build.ers` DSL, and Lua-superset syntax.
  - `.erc`: declarative block headers (`game`/`chara`/`talent`/`flag`/`item`/`location`), Xmake-style `set_*`/`add_*`/`remove_*` verbs, hex colors, and object literals.
  - `.erk`: `@KOJO`/`@TALK`/`@EVENT`/`@IF`/`@CHOICE`/`@DO`/`@RETURN` directives, embedded EraScript highlighting inside `@DO`/`@IF`/`[WHEN/LOCK]`, distinct speaker + `(expression)` + `{placeholder}` + `[-]`/`[>]` highlighting.
- **Built-in Pure C# Language Server (`EraScript.Lsp`)**:
  - Live syntax & semantic diagnostics (`ERA001`–`ERA401`)
  - Context-aware IntelliSense & auto-completion (`StringBuilder`, `Chara`, `TalentBag`, `FlagBag`, `Array`, `Math`/`Str`/`Rng`, `.luarc.json`/`*.meta.lua`, `build.ers` & `on_generate(ctx => ...)` `ctx`/`cls`, `.erc` verbs & talent keys, `.erk` `@` directives & expressions, cross-file `import` paths & symbols)
  - Hover type & documentation cards
  - Cross-file Go to Definition (including `.erc` entities & `import`/`includes` paths)
  - Signature Help, Document Outline, Inlay Type Hints, and Semantic Tokens

## Build, Auto-Generate Grammars & Install Locally

The three `syntaxes/*.tmLanguage.json` files are **auto-generated from the EraScript compiler single source of truth** (`EraLexer`, `ErkKojoParser`, `HostTypeCatalog`, `EraBuildDslGlobals`).

```powershell
cd tooling/vscode-erascript
npm install
npm run gen:grammars   # Regenerate TextMate + CodeMirror + highlight.js from compiler metadata
npm run package        # Regenerate grammars + compile TS + publish EraScript.Lsp + pack .vsix
npm run install:local  # Build, package, and install into local VS Code automatically
```
