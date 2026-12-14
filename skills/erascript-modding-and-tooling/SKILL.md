---
name: erascript-modding-and-tooling
description: >
  Author and load EraScript community Mods, resolve dependencies, configure VFS mounts,
  execute or reload content, use the ers CLI, integrate LSP and DAP, or package EraBundle
  releases. Includes Lua interop and host registration boundaries.
---

# EraScript Mods and tooling

First identify the project root, selected host and Lua target. A directory scan, a `build.ers` script and a game loading its Mod stack can select different files and catalogs. Use the same entry point as the failing workflow.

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
    add_dependencies("starlight_tea_pack")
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
    "maxStepsPerExecution": 200000,
    "timeoutMs": 1500,
    "maxFileSizeBytes": 1048576
  }
}
```

### Resolve and mount packages

- Use one manifest per directory. `mod.json` takes precedence if both exist. `EraModManifest.FromErc` registers the `[EraConfig("mod")]` descriptor and reads the first `mod(...)` declaration. Pass bare IDs to `add_dependencies`. JSON dependency entries can include `{ "modId": "starlight_tea_pack", "minVersion": "1.1.0", "optional": false }`.
- Inspect `resolution.Diagnostics` for missing or outdated dependencies (`ERA230`), cycles (`ERA231`), conflicts (`ERA232`), game version mismatch (`ERA233`), duplicate IDs (`ERA234`) and invalid IDs (`ERA235`). Dependency edges take precedence over `loadOrder`. Lower numbers load earlier among available packages.
- `@base/...` resolves original content. `@alias/...` selects a package by its ID with dots replaced by underscores. Overriding an existing root file requires both `AllowModOverrides` on the host and `AllowOverrideBaseFiles` on the manifest. Use `extends("aria")` to derive a new character without replacing an entire file.

```ers
import { ShiftPhase } from "@base/scripts/models.ers"
import { brew_special_tea } from "@starlight_tea_pack/scripts/tea_recipes.ers"
```

### Build a workspace in C#

Use `EraScript.CodeGen`, `EraScript.FileSystem`, `EraScript.Modding`, `EraScript.Runtime`, `EraScript.Runtime.Abstractions` and `EraScript.Workspace`. Adapt the base directory filter and install the game's bindings before compiling.

```csharp
using var rt = new EraRuntime().UseCoreStd()
    .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000,
        ExecutionTimeout: TimeSpan.FromSeconds(3)));
var packages = EraModManager.DiscoverModsFromDirectory("./mods");
var (ws, resolution, files) = EraModManager.CreateWorkspaceWithMods(
    "game", new EraPhysicalFileSystem("./content", readOnly: true), packages,
    new EraModLoadOptions
    {
        CurrentGameVersion = "0.2.0",
        AllowModOverrides = false,
        BaseFileFilter = path => path.StartsWith("data/") ||
            path.StartsWith("scripts/") || path.StartsWith("kojo/"),
        WorkspaceOptions = new EraWorkspaceOptions
        {
            Catalog = rt.Compiler.Catalog,
            TargetLua = LuaTarget.Lua52,
            StrictFileSeparation = true
        }
    });
if (!resolution.Success)
    throw new InvalidDataException(string.Join("\n", resolution.Diagnostics));
rt.UseFileSystem(files);
var build = await ws.BuildAsync();
if (!build.Success)
    throw new InvalidDataException(string.Join("\n", build.Diagnostics));
```

For the upstream cafe example, use the actual paths under `example/`, allow the festival override, add `ws.AddGenerator(new AutoSummaryGenerator())` before building and use the bindings in `example/Program.cs`. Run `dotnet run --project example/EraScript.Example.csproj` from the repository root. Expect the tea pack before the festival and a base price of 120 versus an effective price of 100.

### Execution and hot reload

1. Keep the layered file system for runtime imports. Investigate `ERA226` by checking normalized paths and approved mounts. Register only intended APIs. Keep Lua standard libraries disabled.
2. Register custom `[EraConfig]`, `[EraKojoHook]` and `[EraKojoLibrary]` descriptors on every consuming compiler. Install executable commands on the VM. For compiled units call `await rt.ExecuteCompiledAsync(unit.CompileResult, unit.VirtualPath)`. Register script exports under the import paths the game uses. Install mutable character instances before firing hooks.
3. Manifest file-size settings are applied when physical packages are discovered. Review execution limits in the host, using `manifest.Sandbox.ToSandboxLimits()` where appropriate. `ExecuteAsync` enables compiler checkpoints when limits are configured. Precompiled units and bundles do not gain instrumentation at load time. Step counts measure checkpoints, and timeouts are checked there.
4. Trigger `Talk` handlers by descending priority. With `stopOnHandled: true`, a handler returning `true` ends the pass. File override order and hook priority are independent.
5. For hot reload use `EraHotReloadManager.SetFile`, `BuildInitialAsync` and `ApplyChangeAsync`. In `OnUnitReloadedAsync` clean up tagged continuations and old hooks with `rt.Coroutines.CancelAll(path)` and `rt.Hooks.UnregisterBySourceFile(path)`, then update exports and bindings. The host chooses how to preserve state.

## 2. CLI and release packaging

With a local checkout, substitute `dotnet run --project src/EraScript.Cli --` for `ers`. Use the actual project paths. Put the input before flags.

```powershell
ers check content/data --strict --json
ers build content --out dist
ers build content/data --no-build-script --target lua52 --out dist/data --i18n json,po
ers run standalone.ers --backend luacsharp
ers fmt content --check
ers i18n extract content/data --out strings.po
ers i18n convert strings.po strings.tsv
ers i18n validate translated.po strings.po
ers pack content/data --target lua52 --out dist/Data.erabundle
ers pack content/data --target lua52 --out dist/Data.g.cs --namespace Game.Content --class Data
ers dap --port 4711
```

- `check`, `pack` and `i18n extract` scan directories directly. Keep build helpers, manifests and generated outputs outside a scanned runtime source directory. Use `build` to execute `build.ers` or `--no-build-script` for a directory build.
- For an existing successful build, use `EraBundle.FromBuildResult(build, ws.Options.TargetLua)` and `bundle.ToBytes()`. Load an `EraBundle` with `await rt.LoadBundleAsync(EraBundle.FromBytes(bytes))` or `await rt.LoadBundleAsync(Game.Content.Data.Load())`. Use the same target as the VM. Packaged entries contain virtual paths, file kinds, Lua source and source maps. Ship translations and media separately.

## 3. LSP and DAP

- `EraLspWorkspace.ConfigureCatalog` accepts a registration callback for custom game descriptors. The language server registers `mod.erc` automatically. Static grammars use built-in metadata. A game process does not configure a separate LSP process.
- `ers dap` uses stdio by default, or a single loopback TCP session with `--port`. To debug a game, share an `EraDebugger` with `EraDapSession` and feed it `RegisterSourceMap`, `PushFrame`, `OnLineAsync` and `PopFrame` from execution. Supply `ConditionEvaluator` for conditional expressions. `DetachClient()` resumes a paused execution.

## 4. Native Lua interop

`ws.UseLuaRc(".luarc.json", loadStdLib: false)` reads project annotations and libraries while skipping built-in signatures. Use `ws.AddLuaLibrary("lua")` for a standalone folder. Match import paths in the runtime resolver. For example, `import { calc_discount } from "../lua/legacy_pricing.lua"` works with a script in `scripts/` and a sibling `lua/` folder. `add_rules(EraRule.EmitAnnotations, EraRule.EmitMeta)` in a build target with an output directory enables annotated Lua, `meta/<workspace>.meta.lua` and `.luarc.json`.
