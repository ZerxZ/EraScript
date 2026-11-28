---
name: erascript
description: >
  Write EraScript (.ers) scripts, integrate EraScript with C# (.NET 10) hosts using Roslyn
  source generators ([EraModule], [EraGlobal], [EraHostType]), configure EraRuntime / EraEngine
  across Lua targets (Lua51/LuaJIT/Lua52/Lua53/Lua54/Luau) and sandboxed Lua VMs
  (LuaCSharp / NLua / MoonSharp), orchestrate EraWorkspace / build.ers metaprogramming,
  export/validate multi-format localization (ParaTranz JSON, PO, CSV, TSV, Godot CSV),
  and fix ERA001-ERA303 diagnostics. Use whenever creating or editing .ers files, binding
  C# APIs to EraScript, or running EraWorkspace builds. Not for modifying the EraScript
  compiler internals themselves (`erascript-dev`).
---

# EraScript (`.ers`) — Scripting & C# Host Integration

`EraScript` is an engine-agnostic C# 14 / .NET 10 scripting language that compiles `.ers`
sources to **zero-Lua-stdlib** Lua across 6 Lua dialects and 3 pluggable sandboxed VM backends.
Type annotations are **always optional** (gradual inference + first-class erased generics),
so scripts get dynamic ergonomics with static type hints and diagnostics.

## Workflow

1. **Choose the right runtime entry point in C#:**
   - Need **zero-`await` async suspension** in `.ers` (e.g. waiting on UI choices, animations,
     duels) or Roslyn `[EraModule]` / `Workspace` metaprogramming → use `EraRuntime`
     (`EraScript.Runtime`, backed by pure C# `LuaCSharp`, Lua 5.2).
   - Need **native C Lua 5.4** speed or **cross-VM portability** (`NLuaBackend`,
     `MoonSharpBackend`, `LuaCSharpBackend`, or custom `IEraLuaBackend`) → use `EraEngine`
     (`EraScript.Runtime.Abstractions`).
2. **Expose C# APIs with zero reflection (never hand-write boilerplate glue):**
   - Add `<ProjectReference Include="...\EraScript.Generators.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />`.
   - Put `[EraModule]`, `[EraGlobal]`, or `[EraHostType]` on a `partial class`.
   - Every script-compatible `public` method/property is automatically exported in `.ers`
     `snake_case` (stripping `Async` suffixes and `Era`/`Module` affixes). Use `[EraName("...")]`
     only for overrides and `[EraIgnore]` to opt out.
   - Always call **both** `InstallToLua(rt.State)` (or `ToLuaTable()`) **and**
     `RegisterToCatalog(rt.Compiler.Catalog)` so runtime and static type checking share one source of truth.
3. **Write `.ers` scripts cleanly:**
   - Prefer concise inferred code (`let x = 10`, `function wrap(x) { return { item: x } }`,
     `map_box(Box(dmg), c => c.favor)`); add explicit types or `<T: Constraint>` where public
     APIs or contracts benefit from them.
   - Use **double-quoted strings `"..."` + `{placeholder}`** for player-facing dialogue/UI so
     `ParaTranzExtractor` captures them cleanly; reserve backtick templates `` `...${x}` `` for
     debug logs / non-localized keys (avoiding `ERA301`).
   - Use **0-based indexing** (`arr[0]`, `arr[^1]`, `arr[1..4]`); never shift indices manually for Lua.
   - Use **dot calls `.`** everywhere (`obj.method(x)`, `dmg.smile("...")`); never write Lua `:` calls.
   - Never call Lua built-ins (`os`, `io`, `debug`, `package`, `string`, `table`, `math`); they are
     stripped by the sandbox. Use C# Opt-In `Math.*`, UTF-8 Rune-safe `Str.*`, and seedable `Rng.*`
     via `.UseCoreStd()`.
4. **Verify before finishing:**
   - Run `dotnet test` on the host/test project (or `EraScript.Tests` if inside `EraScript`).
   - Check `EraCompileResult.Diagnostics` (errors block emit; warnings like `ERA214` / `ERA301` /
     `ERA302` / `ERA303` surface typos and broken i18n tags early).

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

// Registration
using var rt = new EraRuntime().UseCoreStd(rngSeed: 42);
var api = new DuelApiModule();
api.InstallToLua(rt.State);
DuelApiModule.RegisterToCatalog(rt.Compiler.Catalog);

PlayerProfile.RegisterToCatalog(rt.Compiler.Catalog);
var profile = new PlayerProfile();
rt.SetGlobal("profile", profile.ToLuaTable());
rt.Compiler.Catalog.RegisterGlobal("profile", rt.Compiler.Catalog.NamedTypes["PlayerProfile"]);
```

### 2. Idiomatic `.ers` Script (Inference + Generics + Jai + Narrative)

```ers
enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }
record Box<T>(value: T)

function map_box<T, R>(box: Box<T>, fn: (x: T) => R): Box<R> {
    return Box(fn(box.value))
}

[Talk(priority: 250, once: true)]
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
    const favor_box = map_box(Box(dmg), c => c.favor + 20) // inferred Box<int>
    favor = favor_box.value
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
ws.AddBuildDirectory("scripts");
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

## References

Load these only when you need detailed tables or examples:
- `references/syntax-and-generics.md` — full `.ers` syntax, gradual inference, generics/constraints,
  Jai features (`defer`, `using`, `for`, `#assert`, `#run`, `#complete`, `#through`), and config blocks.
- `references/csharp-interop-and-backends.md` — Roslyn generator naming/type mapping, `EraRuntime`
  vs `EraEngine`, `LuaTarget` matrix, `UseSayHandler`, hooks/configs, and custom `IEraLuaBackend`.
- `references/workspace-i18n-diagnostics.md` — `EraWorkspace` & `build.ers` API, 5 localization
  formats (`LocalizationCodec`), and complete `ERA001`–`ERA303` diagnostic reference.
