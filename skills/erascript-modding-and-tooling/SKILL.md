---
name: erascript-modding-and-tooling
description: >
  Author and integrate EraScript community Mods (Xmake-style mod.erc or mod.json manifests,
  @base/... and @<mod>/... virtual file system namespaces, extends(...) non-invasive character
  inheritance, @TALK priority preemption, 4-layer VFS/VM sandbox limits, EraModManager, and
  EraHotReloadManager), use the ers CLI (new / check / build / run / fmt / i18n / pack / studio /
  dap), debug scripts via EraScript.Lsp & EraDebugger DAP, pack precompiled .erabundle / C# .g.cs
  bundles, and interoperate bidirectionally with native Lua & .luarc.json. Use whenever building
  Mod support, creating community Mods, packaging EraBundle releases, or running EraScript CLI/LSP/DAP tools.
---

# EraScript Modding, 4-Layer Sandbox, CLI/LSP/DAP Tooling & Lua Interop

Practical guide for building safe community Mod ecosystems, shipping precompiled `EraBundle`
packages, running `ers` CLI / LSP / DAP tooling, and interoperating with native `.lua` libraries.

## 1. Community Mod Architecture (`EraModManager` & 4-Layer Sandbox)

### Two Manifest Formats (Both First-Class)
Every Mod folder under `mods/<mod_folder>/` declares either an Xmake-style **`mod.erc`** (recommended
for EraScript authors) or a **`mod.json`**:

#### Option A: `mod.erc` (Xmake-Style Declarative Manifest)
```erc
mod("festival_event")
    set_name("星夜祭特别企划")
    set_version("1.0.0")
    set_author("LunaWorks")
    set_desc("联动星光茶饮扩展包，举办一年一度的星夜祭庆典。")
    set_min_game_version("0.2.0")
    set_load_order(200)
    set_allow_override_base(true)
    add_dependencies("starlight_tea_pack@>=1.1.0")
    add_load_after("starlight_tea_pack")
    add_incompatible_with("legacy_festival_v0")
```

#### Option B: `mod.json` (Including Per-Mod Sandbox Quotas)
```json
{
  "id": "starlight_tea_pack",
  "name": "星光茶饮扩展包",
  "version": "1.2.0",
  "author": "Atelier Starlight",
  "minGameVersion": "0.2.0",
  "loadOrder": 100,
  "allowOverrideBaseFiles": false,
  "dependencies": [],
  "sandbox": {
    "maxSteps": 200000,
    "timeoutMs": 1500,
    "maxFileSizeBytes": 1048576
  }
}
```

### Layered Virtual File System (`EraVirtualFileSystem`) & Cross-Mod Imports
- **`@base/...`**: Read-only mount of the host game's original `content/` directory (remains intact
  even when a Mod overrides a base file with `allowOverrideBaseFiles: true`!).
- **`@<modAlias>/...`**: Read-only isolated mount of each active Mod (`mod.Id` normalized to `[A-Za-z0-9_-]`).
- **4-Layer Sandbox Guarantees**:
  1. **VFS Path Jail (`ERA226`)**: Blocks `..` path traversal, absolute OS paths, symlink escapes,
     writes to read-only mounts, and imports from unmounted `@alias` namespaces.
  2. **Compile-Time Guardrails (`ERA217`–`ERA235`)**: Rejects runtime code in `.erc` (`ERA217`),
     metatable/reflection tampering (`ERA223`), missing/old Mod dependencies (`ERA230`), cyclic Mod
     graphs (`ERA231`), incompatible Mods (`ERA232`), host version mismatches (`ERA233`), duplicate
     Mod IDs (`ERA234`), and malformed Mod IDs (`ERA235`).
  3. **Zero-Lua-Stdlib VM**: Strips `os`, `io`, `debug`, `package`, `require`, `dofile`, `loadfile`,
     `string`, `table`, `math` across all 4 VM backends.
  4. **Execution Quotas (`EraSandboxLimits`)**: Enforces `MaxSteps` instruction budget and
     `ExecutionTimeout` wall-clock timeout, aborting infinite loops cleanly with source-mapped `.ers`/`.erk` line numbers.

### Non-Invasive Modding Patterns
1. **Extend base characters in `.erc` without copying base files**:
   ```erc
   // mods/starlight_tea_pack/data/chara/mika.erc
   chara("mika")
       extends("aria")
       set_id(2001)
       set_name("美嘉")
       add_talents(tea_master)
       remove_talents(barista_ace)
   ```
2. **Import base or dependency Mod types safely in `.ers` / `.erk`**:
   ```ers
   import { DrinkCategory, OrderTracker } from "@base/scripts/models.ers"
   import { brew_tea_combo } from "@starlight_tea_pack/scripts/tea_recipes.ers"
   ```
3. **Preempt or layer kojo hooks by priority in `.erk`**:
   - Base opening kojo: `@TALK(PRIORITY: 250)`
   - Festival Mod event kojo: `@TALK(PRIORITY: 500, ONCE: true)` — runs first when active, falling through to base kojo if it returns `false`!

### Loading & Executing Mods in C# (`EraModManager`)
```csharp
using EraScript.Modding;
using EraScript.Runtime;
using EraScript.Workspace;

var discovered = EraModManager.DiscoverModsFromDirectory("./mods");
var (modWs, modPlan) = EraModManager.CreateWorkspaceWithMods(
    baseContentDirectory: "./content",
    discoveredMods: discovered,
    currentGameVersion: "0.2.0",
    options: new EraWorkspaceOptions { StrictFileSeparation = true });

if (!modPlan.IsValid)
{
    // Inspect modPlan.Diagnostics (ERA230–ERA235)
    return;
}

var build = await modWs.BuildAsync();
using var rt = new EraRuntime(sandboxLimits: modPlan.EffectiveSandboxLimits).UseCoreStd();
foreach (var cfgUnit in build.Units.Where(u => u.FileKind == EraFileKind.Config))
    await rt.ExecuteCompiledAsync(cfgUnit.CompileResult);
```

### Incremental DAG Hot Reload (`EraHotReloadManager`)
- Recompiles only the minimal dirty dependency subgraph on file edits, caches SHA-256 `.lua` +
  `.map.json` artifacts, unregisters stale hooks (`Hooks.UnregisterBySourceFile`), and cancels
  in-flight coroutines (`Coroutines.CancelAll`) cleanly.

---

## 2. `ers` CLI (`EraScript.Cli`), Formatter, LSP/DAP & `EraBundle`

### `ers` CLI Commands
```powershell
ers new <dir>                 # Scaffold standard build.ers + data/ + scripts/ + kojo/ project
ers check [dir]               # Fast non-emitting static type & cross-entity schema check
ers build [dir]               # Run build.ers / EraWorkspace build + i18n export
ers run <file.ers>            # Compile and execute a standalone .ers script
ers fmt [dir] [--check]       # Idempotent formatting across .ers / .erc / .erk (EraFormatter)
ers i18n extract|validate|convert ...  # Multi-format ParaTranz JSON / PO / CSV / TSV / Godot CSV
ers pack [dir] -o app.erabundle [--csharp Bundle.g.cs]  # Offline precompiled binary / C# Span bundle
ers studio [dir] [--port 5270]         # Launch local EraScript.Studio Web visual editor
ers dap [--port 4711]                  # Launch TCP Debug Adapter Protocol server
```

### Precompiled Zero-IO Release Bundles (`EraBundle`)
- `EraBundle.Pack(buildResult)` produces compact binary `.erabundle` or zero-allocation C#
  `ReadOnlySpan<byte>` `.g.cs` files (containing compiled Lua chunks, `EraSourceMap`, `.erc` configs,
  and localization tables).
- At release startup, call `await rt.LoadBundleAsync(bundleBytes)` (or `await engine.LoadBundleAsync(...)`)
  for **zero parser overhead and zero disk I/O**.

### Source-Level Debugging (`EraDebugger` + `EraDapSession`)
- Attach `rt.AttachDebugger(debugger)` in dev mode; supports `.ers` and `.erk` line breakpoints,
  conditional breakpoints, Step In / Over / Out, stack frames, and Unicode variable demangling.
- Built-in `DetachClient()` guard prevents host deadlocks if VS Code / Rider disconnects mid-pause.

---

## 3. Native Lua & `.luarc.json` Bidirectional Interop (Zero `.d.ers`)

- **Call existing `.lua` from `.ers`**:
  - Point `ws.UseLuaRc(".luarc.json")` (or `use_luarc(".luarc.json")` in `build.ers`) at your LuaLS config.
  - `LuaAnnotationLoader` automatically infers types from **both** EmmyLua/LuaLS `---@param`/`---@return`/`---@class`
    annotations **and** unannotated plain `.lua` modules!
  - Import directly: `import { calc_price } from "../lua/legacy_pricing.lua"`.
- **Call compiled `.ers` from `.lua`**:
  - Enable `EraRule.EmitAnnotations` and `EraRule.EmitMeta` in `build.ers` to emit inline EmmyLua
    annotations, `meta/<project>.meta.lua`, and `.luarc.json` automatically.
