---
name: erascript
description: >
  Write EraScript .ers, .erc and .erk content, bind C# hosts, add custom config and kojo
  descriptors, build with EraWorkspace and diagnose compilation or localization issues.
  Use for games and integrations that consume EraScript.
---

# EraScript authoring and host integration

Start with the project's build script, neighboring content and host registrations. Check which catalog and VM the project uses before introducing new names.

## Choose a file

| File | Use | Important boundary |
| --- | --- | --- |
| `.erc` | Xmake-style configuration calls such as `chara("aria")` and `set_name("艾莉娅")` | Six built-in kinds, plus manifest or host descriptors. Top-level runtime logic triggers `ERA217` |
| `.ers` | Reusable logic, modules and `build.ers` | `StrictFileSeparation` rejects configuration scopes and kojo hooks here (`ERA219`) |
| `.erk` | Static `@TEXT` blocks, dialogue, choices, hooks and actions | Keep configuration in `.erc` (`ERA218`). Place character scenes under `kojo/<key>/` |

- Read [syntax and examples](references/syntax-and-generics.md) for inference, arrays, maps, results, defaults and dialogue. Use zero-based array indices and preserve map keys. Prefer `obj.method()`. Native Lua migration syntax may produce `ERA401`. Avoid custom generic declarations and metatable operations (`ERA223`).
- Read [C# bindings and backends](references/csharp-interop-and-backends.md) for the analyzer reference, generated method names, runtime installation and Lua targets. `EraRuntime.CreateStandalone()` is for isolated logic. Use `new EraRuntime()` for game content or `EraEngine` for a pluggable VM. Keep Lua libraries disabled. Opt into the C# `Math`, `Str` and `Rng` modules with `UseCoreStd()`.
- Read [workspace, localization and diagnostics](references/workspace-i18n-diagnostics.md) for build options, `build.ers`, output formats and diagnostic codes. Load all relevant config files before checking dependent scripts.

## Extend the host

For typed completion in content-only workspaces, export `EraConfigSchema.Export(ContentRegistry.AllDescriptors)` to `erascript.schema.json` at the content root. Regenerate it when bindings change. The bundled editor loads the nearest schema within the workspace. Without one it can infer file-local block names from a key followed by indented `set_*`, `add_*` or `remove_*` calls. The compiler and `ers check` still use their own catalogs.

1. Reference `EraScript.Generators` as an analyzer. Use `partial` C# declarations. Prefer `[EraModule]`, `[EraGlobal]` or `[EraHostType]` for regular APIs and `[EraSerializable]` for save data.
2. For a new `.erc` scope, use `[EraConfig("recipe", RegistryName = "Recipes")]`, `[EraConfigKey]` and field descriptors. For a new `.erk` event use `[EraKojoHook]`. For an action use `[EraKojoLibrary]` plus `[EraKojoCommand]`. Use `Localized = true` for a player-facing command's text.
3. To combine several types, use `[EraRegistry]` on a top-level static partial class. For one domain use `[EraRegistry("Content")]` with `[EraRegistryGroup("Content")]` on participating types. Apply each generated `RegisterToCatalog` to the compiler, workspace and embedded LSP catalogs that parse this content. Install executable modules and command libraries into the actual VM with `InstallToLua` or `InstallToBackend`. A schema-only command needs a separate implementation. A custom context type also needs a registered type and a runtime value.
4. Verify the feature through the project's real host. Check `compiled.Diagnostics` and `compiled.ParaTranzEntries`. Run `ers check <data-directory>` for self-contained configs. That command cannot reproduce project-specific registrations or execute `build.ers`.

Use `[EraAllowedValues("slow", "fast")]` for closed sets of strings. Mark entity IDs with `[EraReference("item")]` on a string, string list or map value. Use `MapKey = true` for a string map key. Register the target and consumer schemas in the same workspace and embedded language server. Run `CheckAsync()` with the complete data set for cross-file checks. `ers schema` lists built-in fields and verbs.

## Core Patterns

### 1. Roslyn Zero-Reflection C# Binding (`[EraModule]` & `[EraHostType]`)

```csharp
using EraScript.Attributes;
using EraScript.Runtime;

[EraModule] // Module name auto-derived as "DuelApi"; methods -> snake_case (Async stripped)
public sealed partial class DuelApiModule
{
    public int CalcDamage(int atk, int def, double mult = 1.0) => // DuelApi.calc_damage
        (int)Math.Max(0, (atk - def) * mult);

    public async ValueTask<string> AskChoiceAsync(string prompt, CancellationToken ct) // DuelApi.ask_choice
    {
        await Task.Delay(10, ct);
        return "accept";
    }

    [EraIgnore]
    public void InternalReset() { }
}

[EraHostType]
public sealed partial class PlayerProfile
{
    public string Name { get; set; } = "Duelist"; // profile.name
    public int Level { get; set; } = 1;           // profile.level
    public int LevelUp(int gain = 1) => Level += gain; // profile.level_up
}

```

In the host async entry point, import `EraScript.Runtime` and register the two types.

```csharp
using var rt = new EraRuntime().UseCoreStd(rngSeed: 42);
var api = new DuelApiModule();
api.InstallToLua(rt.State);
DuelApiModule.RegisterToCatalog(rt.Compiler.Catalog);

PlayerProfile.RegisterToCatalog(rt.Compiler.Catalog);
var profile = new PlayerProfile();
rt.SetGlobal("profile", profile.ToLuaTable());
rt.Compiler.Catalog.RegisterGlobal("profile", rt.Compiler.Catalog.NamedTypes["PlayerProfile"]);
```

### 2. Hooks and dialogue

Both `EraRuntime` and `EraEngine` preserve registration order within each priority. Cancelling before the handler runs preserves `ONCE`. Executing a precompiled script uses `ExecuteCompiledAsync(compiled, path)`. Publish its export table via `RegisterModule`. For hot reload, unregister hooks by file, call `InvalidateModule(path)` and reinstall affected importers. Bundle imports resolve from the calling file before consulting short aliases.

Use the same player preferences in all three languages. An `.ers` file can start with `@FILE_TAGS("daily")` before imports. Place `@TAGS("festival")` above a top-level function or `@Event("visit")` handler. A skipped direct call returns `false`. For a typed fallback use `tags_enabled("festival")` inside the function. Scripts can query preferences, while the host owns the settings.

Start an `.erc` file with `set_file_tags("daily")` or put `set_event_tags("festival")` inside an individual entity or `mod(...)`. Keep `set_tags` for ordinary categories. Use `result.GetVisibleConfigs(vm.EventFilter)` when reading compiled declarations. Pass `vm.EventFilter` to `EraModLoadOptions.EventFilter` before mounting packages. Rebuild the session after changing installed data, skipped modules or mounted packages. Use `result.EventTags` for the combined inventory and `result.FileTags` for a whole-file check.

When every scene in a file needs the same preference, start with `@FILE_TAGS("romance")` before imports, state and text declarations. A section can add stricter requirements. An imported fragment retains its own file tags. Use `result.GetVisibleKojoTexts(vm.EventFilter)` or `entry.GetVisibleKojoTexts(vm.EventFilter)` for player-facing static text. Keep the complete `KojoTexts` for translation.

Write `@TAGS("romance", "daily")` on its own line above `@KOJO`, before or after the optional `@EVENT("visit", PRIORITY: 100)`. It applies only to the next section, including local sections reached by `@CALL`. Supply a lower-priority untagged handler for the same ID when you need a fallback. Use `[TAGS: "romance"]` on `@CHOICE` or `@CASE` under `@RANDOM` to hide the entry before evaluating its expressions. Tag the entry itself even if its target section already has tags. Every tag must be enabled. Untagged entries remain eligible.

Collect `Ast.KojoEventTags` for the settings menu. Apply player preferences through `vm.EventFilter.SetEnabled("romance", false)` before playback. Dispatch with `await vm.InvokeEventAsync("visit")`. Disabled handlers preserve `ONCE`. Use `GetEligibleHooks` before host-side random selection. Preview a fixed section with `ers preview story.erk --section walk --disable-tag romance`.

Write greetings, letters and UI dialogue in `.erk`. Use a file-local `@TEXT` key for text the host reads without playing a scene. After a successful compile, index `result.KojoTexts` by `Key` and read `Text`. A mixed file can also contain event handlers.

Use `@TEXT reply: Meet at the pier` for one short value or group indented `key: value` rows below one `@TEXT`. Reuse a value in the same file with `{#reply}` in dialogue, narration, a choice label or its `REASON`. Keep `{name}` for host placeholders. Translations preserve `{#reply}` and the compiler inserts the literal once.

For several lines by the same character, write `aria.smile:` once, then indent one utterance per line. `aria:` defaults to `normal`. Inside the block, `.happy: Welcome!` changes one line, `>` introduces narration and dedenting ends the speaker's turn. A dot outside the block still refers to `self`.

A trailing ` [ID: cafe.welcome, SPEED: 1.2]` gives a spoken line a file-local translation ID and display speed. If the host uses `EraDialoguePlayer`, `VOICE` overrides the default voice key taken from `ID`. Use `[-]` or `[PAUSE]` for confirmation, `[WAIT 0.3]` for seconds and a final `[>]` to skip only the default prompt. Keep the marker before the option group. Each line produces one history record. See the [runtime setup](references/csharp-interop-and-backends.md).

Use `mei,lin.smile: 欢迎回来！ [AS: 两人]` for a shared line. `LOG: false` skips the optional player backlog. `@CALL welcome` can invoke a later section and resumes here. `@JUMP welcome` finishes the current section with the target result. Return a visible, unlocked ID from `ask`. A menu with no selectable entries falls through.

Use `@ALIAS 店长 = mei` at file scope for dialogue cues. Keep canonical IDs in script and stage commands. Define `@KOJO greet(guest: string, count: int = 1)` and call it with `@CALL greet(guest: "星")`. Write `{guest}` and `{count}` in the dialogue. Other placeholders remain available to the host. Indent single lines under `@RANDOM` for equal odds. Use separate `@CASE` blocks for conditions, weights or multi-line outcomes. Check that the host provides `Rng.next_int`.

Use `@LET cups = 2` to declare a local and `@SET cups = cups - 1` to update it. Use `{cups}` in dialogue and `cups` in expressions. Test `@IF cups > 0` explicitly. Keep section locals before labels and local jumps. Nested branches, speaker blocks and loop iterations may shadow outer names. Pass values into other sections as arguments. Keep game rules and save storage in the host.

Declare `@STATE visits = 0` before the first scene in each chapter that shares this counter. Use `@SET visits = visits + 1` and `{visits}`. Use the same scalar default in every file. One VM owns the values. Use `StoryState.Capture()`, `Restore(snapshot)` and `Reset()` between scenes. Use `ers preview first.erk --state-out first.json` followed by `ers preview next.erk --state-in first.json` to test both chapters.

Use `@PRESET focus(actor: string)` with an indented `@MOVE {actor} left` for repeatable staging. Write one inline-enabled command per line with literal keys, numbers or whole parameter placeholders. Compose presets with `@CALL focus(actor)` using bare parameters or literal values. Defaults must be scalar literals. Recursion is an error. Use `@FRAGMENT` for speech and branching. Review `ERA244` for unconditional section cycles and `ERA245` for unreachable lines.

Reuse `@FRAGMENT welcome(clip: string)` with `@CALL welcome("bell")`. Keep hooks on `@KOJO`. Declare `@LABEL menu` directly inside the section and use `@JUMP #menu` from a branch to resume there. Initialize shared locals before labels and jumps. Use `@ALIAS 店长 = mei.smile` for an inherited expression. An explicit `.normal:` affects its own line or nested block.

For cross-file reuse, put one or more `@FRAGMENT` or `@PRESET` sections in a dedicated `.erk` library. Only `@TEXT` and `@ALIAS` may accompany them. Write `@IMPORT { greet } FROM "./shop.erk"` in the scene, then `@CALL greet(guest: "星")`. The library owns its aliases and text keys. Register both files in the workspace or supply a source resolver. Keep fragments private by declaring them in a scene with `@KOJO`.

In the editor, navigate or rename sections through explicit imports and direct `@CALL` or `@JUMP` sites. Use Quick Fix for a missing import or a misspelled label. Follow a speaker alias to its declaration and indexed character. Add extra speaker config kinds through `erascript.actorConfigKinds`. Stage argument suggestions use the nearest `stage-resources.json` under the workspace root. Validate each release locale separately with `ers preview`.

Write `先听。[-][@VOICE {clip}]听到了吗？` for a single localized line with an audio change after confirmation. The host receives ordered `Stage` steps. Check the host’s supported effects. Escape a literal cue with `\[@VOICE bell]`.

Group independent effects with `[@SHOW mei smile left & @VOICE bell]`. Only presentation callbacks overlap. Never target the same actor or audio channel twice in a group. Use `EraStageTimeline` for bounded line snapshots. Call `Seal()` before accepting choices or rewards and redraw `Current` after `TryRollback()`.

Use `@SCENE harbor fade 0.4` to switch the background and `@ANIMATE mei nod 0.3` for a one-shot gesture. Use host-approved presets and actor IDs. Write `[-][@ANIMATE mei nod & @VOICE bell]` to wait for input and start both effects together. Inspect the selected route with `ers preview scenes/intro.erk --root . --timeline intro.html`. See the [host guide](references/csharp-interop-and-backends.md) for whole-line saves.

Show the cast before moving them. For two actors already on stage, write `[@MOVE mei right 0.4 & @MOVE jo left 0.4 & @CAMERA right 1.15 0.3]` to swap sides and frame the right side together. Reset with `@CAMERA center`. Put recurring directions in a parameterized `@PRESET` and use `@IMPORT` and `@CALL` across scenes. Check the project's allowed keys with `ers preview scenes/intro.erk --root . --resources stage-resources.json`.

Use `--resources stage-resources.json --locale zh-Hans-CN --locale ja --fallback-locale en` to check each requested locale. Put shared arrays at the root and language-specific arrays under `Locales`. Keep IDs stable across translations. Resolve host resources with `EraResourceResolver.Resolve` inside the owning pack.

Validate translated text with `ers i18n validate fr.csv source.json`. Use `ers i18n resolve source.json --locale fr-CA --pack fr=fr.csv --pack en=en.po --fallback-locale en --out merged.json` for a complete localized table.

For translation updates, put the latest source first. Run `ers i18n status source.json fr.csv` for coverage, `ers i18n diff source.json fr.csv --json` for changes and `ers i18n sync source.json fr.csv --out build/fr.csv --review build/fr.review.json` for a new table. Recheck changed originals against the previous translation before filling each blank. Use `ers i18n check source.json build/fr.csv` for a complete release or add `--allow-missing` for an intentionally partial pack.

Mark player-facing configuration properties with `[EraConfigField(Localized = true)]`. Set `Localized = false` to exclude a conventional field such as `name`. Use `EraConfigLocalization.Map` to populate a display copy after validation. Keep the original record for script decisions.

Use the template exported by the target host. `EraWorkspace` keeps source references such as `{#reply}`. Hosts that export rendered dialogue may already have expanded those references and split each line around stage cues. Preserve the keys and remaining placeholders in each segment.

Write `mei.smile:` when Mei speaks. Use `@FACE mei shy` for a reaction without a line, and `@LOOK mei uniform` to change her appearance independently. Both apply to visible actors. `@LOOK mei default` restores the default look. Inspect `--branches branches.html` to distinguish a false condition from a hidden or locked choice and an unresolved input.

Use `ers preview scene.erk --section start --seed 42 --set world.flags.vip=true --choose ship` for branch checks. Pass `--data data` for project declarations. Treat unknown conditions as unresolved. Keep explicit `[-]` and `[PAUSE]` for confirmations even in automatic reading mode.

Use uppercase directives. End a `@KOJO` section at its last line. An early `@RETURN` also returns `true`. With `stopOnHandled: true`, use `@RETURN false` to let another handler run. The default dispatch visits all eligible handlers.

Check which components the host installs before writing cues such as `@SHOW aria smile left` and `@CAPTION Three days later`. They take literal names and text. Write `@CAPTION(message)` to evaluate a script variable. See the [command forms](references/syntax-and-generics.md).

In a strict project, put the hook in `kojo/aria/opening.erk`. This example assumes the host installed `bgm`, `ask`, the dialogue handler and the character instance.

```erk
@TEXT greeting
    早安！靠窗的位置给你留着呢。

@TALK(PRIORITY: 250, ONCE: true)
@KOJO opening
    @BGM "morning_bossa"
    aria.smile:
        欢迎回来，{player}！ [ID: cafe.welcome]
        还是坐靠窗的位置吗？
    @CHOICE "latte" 点一杯拿铁
        @DO aria.favor += 8
    @CHOICE "later" 稍后再来
        @RETURN false
```

`@BGM "morning_bossa"` calls `bgm("morning_bossa")`. The host supplies `{player}`. Use `${aria.favor}` for an expression evaluated by the script. Keep translatable script text in quoted strings with placeholders. A backtick template in a localized call may trigger `ERA301`.

With strict separation disabled, a hook can also be expressed as an `.ers` function. The following example additionally needs a `camera_zoom` binding and a registered character.

```ers
enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }
record TurnSummary(actor: string, favor_gain: int)

@Talk(priority: 250, once: true)
function morning_duel(dmg: Chara, phase: DuelPhase) {
    using dmg
    defer camera_zoom(1.0)
    camera_zoom(1.25)

    const phase_label = phase switch #complete {
        DuelPhase.Draw | DuelPhase.Standby => "准备阶段",
        DuelPhase.Main1 | DuelPhase.Main2  => "主要阶段",
        DuelPhase.Battle                   => "战斗阶段",
        DuelPhase.End                      => "结束阶段"
    }

    smile("现在是 {phase}，交给我吧！", { phase: phase_label })

    // Zero-await async call to C# DuelApiModule.AskChoiceAsync
    const choice = DuelApi.ask_choice("发起决斗？")
    const summary = TurnSummary(dmg.name, 20)
    favor = favor + summary.favor_gain
    return choice
}
```

### 3. Switching Lua Targets & Pluggable VM Backends

```csharp
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;
using EraScript.Runtime.MoonSharp;

// Native C Lua 5.4 (emits `local x <const>`)
using var nlua = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
var (_, r1) = await nlua.ExecuteAsync("const x = 42; return x", "demo.ers");

// Pure C# MoonSharp (Lua 5.1 mode: continue lowers to repeat..until true)
using var moon = new EraEngine(new MoonSharpBackend(LuaTarget.Lua51)).UseCoreStd();
var (_, r2) = await moon.ExecuteAsync("const x = 42; return x", "demo.ers");
```

### 4. `EraWorkspace` Multi-File Build & Localization Export

```csharp
using EraScript.CodeGen;
using EraScript.Localization;
using EraScript.Workspace;

var ws = EraWorkspace.Create("core_mod", new EraWorkspaceOptions
{
    BaseDirectory = "./content",
    OutputDirectory = "./dist",
    TargetLua = LuaTarget.Lua54,
    EmitLuaFiles = true,
});
ws.Define("MASTER_LP", 8000L);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.ParaTranzJson);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GettextPo);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GodotCsv);
ws.AddDataDirectory("data");
ws.AddScriptDirectory("scripts");
ws.AddKojoDirectory("kojo");
var report = await ws.BuildAsync();
```

## Gotchas

- **Missing `partial` on `[EraModule]` / `[EraGlobal]` / `[EraHostType]`** → Roslyn generator
  cannot emit `InstallToLua` / `RegisterToCatalog` / `ToLuaTable`. Always declare `partial class`.
- **Forgot `RegisterToCatalog(catalog)`** → scripts run dynamically but static checks won't know
  host members or produce `InferredTypeHint` / typo errors.
- **Calling `string.sub` / `math.floor` / `os.time` in `.ers`** → fails at runtime because all
  Lua standard libraries are disabled. Call `.UseCoreStd()` and use `Str.sub`, `Math.floor`, `Rng.next_int`.
- **Using backtick template strings inside `dmg.smile(...)`** → triggers `ERA301` warning and
  breaks ParaTranz extraction. Use `"你好，{player}"` with named `{placeholder}` instead.
- **Dynamic object typo warning `ERA214`** → writing `let bag = { hp: 100 }; bag.mp = 50`
  automatically extends the object shape (`{ hp: int, mp: int }`); reading an undeclared key
  (`bag.hpp`) emits non-blocking warning `ERA214`.
- **Accessing nullable `Chara?` directly (`c.favor`)** → compile error `ERA203`. Guard with
  `if (c is null) return` (flow narrowing works both in functions and at top level) or use `c?.favor ?? 0`.
- **Forgetting a member in `switch #complete`** → compile error `ERA212` listing missing enum cases.
- **Using `Map<int, T>` vs `T[]`** → `T[]` is 0-based (emitter shifts `+1` for Lua arrays);
  `Map<K, V>` preserves exact integer keys without `+1` shift.
