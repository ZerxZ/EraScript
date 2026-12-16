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
    set_event_tags("庆典")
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
  "eventTags": ["茶艺"],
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

Apply player choices before mounting. For example, call `rt.EventFilter.SetEnabled("茶艺", false)` and pass the same filter to the load options below. Use `set_event_tags` on `mod(...)` or JSON `eventTags` for package requirements. Keep `tags` for search categories. Every required tag must be enabled. `resolution.FilteredMods` includes excluded packages and their transitive required dependents. Optional dependents stay eligible. Rebuild the workspace, mounts and runtime when changing the package set.

For partial restrictions, tag the relevant `.ers` or `.erk` file with `@FILE_TAGS` or a single function or section with `@TAGS`. Data files use `set_file_tags` at the top or `set_event_tags` inside the entity. Test with `dotnet run --project example -- --filters`.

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
        EventFilter = rt.EventFilter,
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
4. Trigger `Talk` handlers by descending priority. By default all matching handlers run. With `stopOnHandled: true`, natural `@KOJO` completion and a bare `@RETURN` end the pass. Use `@RETURN false` to pass control to the next handler. File override order and hook priority are independent.
5. Keep spoken-line IDs unique per file. Use `{#key}` to reuse a local `@TEXT` value in dialogue or choices. Preserve references in translations. Recompile the owning file when the value changes. A speaker block yields one line per indented utterance. Verify the host uses `EraDialoguePlayer` before including inline timing tags or relying on voice lookup. When upgrading an older mod, change timed `[-]` to `[WAIT 0.25]` first, then replace confirmation `[>]` with `[-]` in both scripts and translations. A final `[>]` now skips the implicit end prompt.
6. For hot reload register all source modules, defaults and bases with `EraHotReloadManager.SetFile` and call `BuildInitialAsync`. Missing relative imports report `ERA221`. Use `ApplyChangeAsync` for a single edit.

### Batch reload and cleanup

- Stage `RemoveFile`, `RenameFile` and `SetFile` calls, including any updated import strings, then await `ApplyChangesAsync()`. These operations only affect tracked source paths. The host owns disk changes. Call the same method after changing host registrations or diagnostic options.
- Use `OnUnitRemovedAsync` to unload previously published paths and `OnUnitReloadedAsync` to replace successful units. Cancel tagged continuations with `rt.Coroutines.CancelAll(path)`. Remove old hooks through `rt.Hooks.UnregisterBySourceFile(path)` or `engine.UnregisterHooksBySourceFile(path)`. Call `InvalidateModule(path)` on the same VM, then reload callers that captured previous exports. Register the first returned export table with `RegisterModule(path, values[0])` to avoid running initialization twice.
- Review `RemovedFiles` and `UpdatedUnits`. Unloads precede installation. Failed units and incomplete removals stay pending. Completed callbacks have no batch rollback. See `docs/MODDING_AND_SECURITY.md` for a complete example.
- Project schemas are rebuilt from host registrations and currently valid configs. Registry and bag reads can invalidate scripts without imports. A cache hit reuses Lua and mappings after semantic analysis. Keep independent projects on separate compilers and separate cache directories.

## 2. CLI and release packaging

With a local checkout, substitute `dotnet run --project src/EraScript.Cli --` for `ers`. Use the actual project paths. Put the input before flags.

For authored routes run `ers preview kojo/aria/opening.erk --data data --section morning_opening --seed 2026 --set aria.talents.barista_ace=true --set aria.favor=12 --set world.flags.vip_guest=false`. Repeat `--choose id` for nested menus. A pending menu or the end of a route exits successfully. Missing variables, rejected choices, script actions and recursion limits stop the preview with a line number and exit code 1. This path does not start Lua.

Use `--section serve --set table_number=3` to enter a section with parameters. Scalar calls and jumps use local bindings. Match the runtime seed and draw order to reproduce a random branch. Resolve `plan.VoiceKey` within the script’s own package. Treat an absent localized recording as silent playback.

`@JUMP #menu` follows a local label. A cyclic route reports `Limit`. `--section` can enter a fragment directly. In the editor, `@JUMP #` completes local targets and `[@` lists enabled inline commands. Static preview collects actions without invoking the host.

Use `ers preview scenes/intro.erk --root .` from the common parent when the story imports `../fragments/letter.erk`. Without `--root` the entry directory bounds library reads. Register every library with the workspace before packing. Imported lines show the source path and line number. Keep `[@CLEAR & @STOP_VOICE]` together when translating simultaneous actions.

Add `--timeline report.html` to export a standalone, printable timeline. The report follows the selected route through imported fragments and stops at unresolved conditions or choices. It counts literal waits and the longest known duration of each parallel group. Reading time, audio and dynamic calls are unmeasured. Use a dedicated output path because the CLI replaces the HTML file.

Pass `--resources stage-resources.json` to check literal references in every branch and imported library, plus bound stage keys on the selected route. For example, `{"Position":["left","center","right"],"Anchor":["left","center","right"]}` checks only slots and camera anchors. Other categories are `Actor`, `Background`, `Expression`, `Appearance`, `Motion`, `Transition`, `Voice` and `Music`. Keys are case-sensitive. An empty array declares the group with no keys at that level. Fallback still applies. Missing keys stop the command before the HTML is written. Validate dynamic references and actual files in the host.

For a multilingual project, use `{"Background":["yard"],"Locales":{"ja":{"Voice":["hello"]},"en":{"Voice":["hello"]}}}`. Add `--locale ja-JP --locale fr --fallback-locale en`. Japanese uses the parent language, French uses English, and both use the shared background. Without `--locale` only neutral entries are checked. Inspect each missing key and its source line before packaging.

For translated text, run `ers i18n validate translated.po original.json` and `ers i18n resolve original.json --locale ja-JP --pack ja=ja.json --fallback-locale en --pack en=en.po --out merged.json`. Use a separate output file. Keep every placeholder and stage tag.

Before publishing, check the untranslated source against each pack separately. `ers i18n check strings.po translated.po --allow-missing` accepts partial packs and still rejects changed originals, removed keys, invalid placeholders and stage tags. Omit `--allow-missing` for full coverage. Save synchronized tables and review reports outside the live pack, review the output and keep the original input.

The preview evaluates scalar `@LET` and `@SET` bindings, bounded `@WHILE` loops and `@CALL` into `@PRESET` sections. Supply host values via `--set`. A call to an unevaluated host function stops the walk. Use local definition and rename in the LSP to distinguish shadowed values.

Use `ers preview first.erk --state-out one.json` then `ers preview second.erk --state-in one.json --state-out two.json`. Only a completed route writes the output. Supply `--choose` for pending decisions. Explicit `--set` values override matching declared state. Keep output paths separate from input snapshots and resource manifests. LSP rename covers chapters declaring the same `@STATE` key. Migrate existing save keys separately. Check `ERA242` for invalid preset composition, `ERA243` for conflicting defaults, `ERA244` for unconditional cycles and `ERA245` for unreachable dialogue.

Include resolved dialogue expressions (including implicit `normal`) when enforcing `Expression`. Include explicit `@LOOK` keys in `Appearance`. Pass `--branches branches.html` to inspect nested and repeated decisions, hidden or locked options, unselected random entries and unknown inputs. Use separate HTML files for the timeline and branch report. An unvisited branch can still be valid for different inputs.

```powershell
ers schema mod
ers schema --json --out build/config.json
ers check content/data --strict --json
ers build content --out dist
ers build content/data --no-build-script --target lua52 --out dist/data --i18n json,po
ers run standalone.ers --backend luacsharp
ers fmt content --check
ers i18n extract content/data --out strings.po
ers i18n convert strings.po strings.tsv
ers i18n validate translated.po strings.po
ers i18n status strings.po translated.po
ers i18n diff strings.po translated.po --json
ers i18n sync strings.po translated.po --locale en --out build/en.po --review build/en.review.json
ers i18n check strings.po build/en.po
ers pack content/data --target lua52 --out dist/Data.erabundle
ers pack content/data --target lua52 --out dist/Data.g.cs --namespace Game.Content --class Data
ers dap --port 4711
```

- `check`, `pack` and `i18n extract` scan directories directly. Keep build helpers, manifests and generated outputs outside a scanned runtime source directory. Use `build` to execute `build.ers` or `--no-build-script` for a directory build.
- For an existing successful build, use `EraBundle.FromBuildResult(build, ws.Options.TargetLua)` and `bundle.ToBytes()`. Load an `EraBundle` with `await rt.LoadBundleAsync(EraBundle.FromBytes(bytes))` or `await rt.LoadBundleAsync(Game.Content.Data.Load())`. Use the same target as the VM. Packaged entries contain virtual paths, file kinds, Lua source and source maps. The reader accepts ERAB v1 through v4. Static text adds `entry.KojoTexts` in v2, standalone libraries add `entry.IsFragmentLibrary` in v3, and `@FILE_TAGS` adds `entry.KojoFileTags` in v4. Writers use the lowest required version. Use `entry.GetVisibleKojoTexts(rt.EventFilter)` when displaying text. Upgrade readers before shipping the new format. Ship translations and media separately.

## 3. LSP and DAP

- For `value: any` or `ERA217` in a content-only workspace, check the nearest `erascript.schema.json` and the header spelling. Export it with `EraConfigSchema.Export` from the host's generated descriptors. The documentation output of `ers schema --json` has a separate format. Without an exported schema, an indented `set_*`, `add_*` or `remove_*` call after a keyed header gives only file-local kind inference. Reserve `actorConfigKinds` for speakers. Reload the window after upgrading a VSIX.

- Open the project root containing `stage-resources.json`. Completion uses the nearest manifest and combines language keys. Save the file to refresh the list. Recheck each target locale with `ers preview --resources … --locale …`.
- Use `"erascript.actorConfigKinds": ["rival", "resident"]` for extra actor sources, or `workspace.SetActorConfigKinds(["rival", "resident"])` in an embedded server. Built-in `chara` takes priority. The setting does not install runtime objects.
- F12 on a speaker alias goes to `@ALIAS` and then to an indexed actor. Rename follows explicit section imports and direct calls by file. Review dynamic references separately.
- Use `Ctrl+.` to add or extend a library import, repair a nearby label, variable or section name, or declare an unbound local. Choose the intended file when more than one library exports the same name. The editor applies the selected edit.

- The editor uses unsaved Era documents for import analysis, symbol completion and navigation. Changing an export refreshes diagnostics in open importers. Closing a document restores the disk version. VS Code watches saved Lua modules. Embedded clients can also send Lua buffers through `OpenDocument`, `UpdateDocument` and `CloseDocument`, and report disk events through `OnFileChangedOnDisk`.
- Check `erascript.externalModules` for explicit mounts. Relative imports inside `@alias/api.ers` resolve within the mount. To verify the active root, test a local module and a mounted module with the same filename. Check `docs/LSP_AND_DEBUGGER.md` for the two-file example.

- For background indexing, await `workspace.SetWorkspaceRootsAsync(roots, token)`. A newer root request supersedes an earlier scan and the earlier call returns `false`. Caller cancellation raises `OperationCanceledException`. Keep descriptor registration safe for concurrent calls. Notify the workspace of both paths after a disk rename. Pass the request token to `GetReferences` and `RenameSymbol`. Reanalyze the document if edits invalidate a rename.
- `EraLspWorkspace.ConfigureCatalog` accepts a registration callback for custom game descriptors. The language server registers `mod.erc` automatically. Static grammars use built-in metadata. A game process does not configure a separate LSP process.
- For custom configuration keys, use navigation and rename on the declaration or on a direct `extends` / `inherit` reference. Other strings may carry game-specific references. Check them separately. In `.erk`, compare signature help for an action with and without parentheses. Named hook arguments should display the documentation of the selected hook.
- `ers dap` uses stdio by default, or a single loopback TCP session with `--port`. To debug a game, share an `EraDebugger` with `EraDapSession` and feed it `RegisterSourceMap`, `PushFrame`, `OnLineAsync` and `PopFrame` from execution. Supply `ConditionEvaluator` for conditional expressions. `DetachClient()` resumes a paused execution.

## 4. Native Lua interop

`ws.UseLuaRc(".luarc.json", loadStdLib: false)` reads project annotations and libraries while skipping built-in signatures. Use `ws.AddLuaLibrary("lua")` for a standalone folder. Match import paths in the runtime resolver. For example, `import { calc_discount } from "../lua/legacy_pricing.lua"` works with a script in `scripts/` and a sibling `lua/` folder. `add_rules(EraRule.EmitAnnotations, EraRule.EmitMeta)` in a build target with an output directory enables annotated Lua, `meta/<workspace>.meta.lua` and `.luarc.json`.
