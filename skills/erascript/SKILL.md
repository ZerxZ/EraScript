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

1. Reference `EraScript.Generators` as an analyzer. Use `partial` C# declarations. Prefer `[EraModule]`, `[EraGlobal]` or `[EraHostType]` for regular APIs and `[EraSerializable]` for save data.
2. For a new `.erc` scope, use `[EraConfig("recipe", RegistryName = "Recipes")]`, `[EraConfigKey]` and field descriptors. For a new `.erk` event use `[EraKojoHook]`. For an action use `[EraKojoLibrary]` plus `[EraKojoCommand]`. Use `Localized = true` for a player-facing command's text.
3. To combine several types, use `[EraRegistry]` on a top-level static partial class. For one domain use `[EraRegistry("Content")]` with `[EraRegistryGroup("Content")]` on participating types. Apply each generated `RegisterToCatalog` to the compiler, workspace and embedded LSP catalogs that parse this content. Install executable modules and command libraries into the actual VM with `InstallToLua` or `InstallToBackend`. A schema-only command needs a separate implementation. A custom context type also needs a registered type and a runtime value.
4. Verify the feature through the project's real host. Check `compiled.Diagnostics` and `compiled.ParaTranzEntries`. Run `ers check <data-directory>` for self-contained configs. That command cannot reproduce project-specific registrations or execute `build.ers`.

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

Write greetings, letters and UI dialogue in `.erk`. Use a file-local `@TEXT` key for text the host reads without playing a scene. After a successful compile, index `result.KojoTexts` by `Key` and read `Text`. A mixed file can also contain event handlers.

Use `@TEXT reply: Meet at the pier` for one short value or group indented `key: value` rows below one `@TEXT`. Reuse a value in the same file with `{#reply}` in dialogue, narration, a choice label or its `REASON`. Keep `{name}` for host placeholders. Translations preserve `{#reply}` and the compiler inserts the literal once.

For several lines by the same character, write `aria.smile:` once, then indent one utterance per line. `aria:` defaults to `normal`. Inside the block, `.happy: Welcome!` changes one line, `>` introduces narration and dedenting ends the speaker's turn. A dot outside the block still refers to `self`.

A trailing ` [ID: cafe.welcome, SPEED: 1.2]` gives a spoken line a file-local translation ID and display speed. If the host uses `EraDialoguePlayer`, `VOICE` overrides the default voice key taken from `ID`. Use `[-]` or `[PAUSE]` for confirmation, `[WAIT 0.3]` for seconds and a final `[>]` to skip only the default prompt. Keep the marker before the option group. Each line produces one history record. See the [runtime setup](references/csharp-interop-and-backends.md).

Use `mei,lin.smile: 欢迎回来！ [AS: 两人]` for a shared line. `LOG: false` skips the optional player backlog. `@CALL welcome` can invoke a later section and resumes here. `@JUMP welcome` finishes the current section with the target result. Return a visible, unlocked ID from `ask`. A menu with no selectable entries falls through.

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
