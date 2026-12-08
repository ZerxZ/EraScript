# C# Interop, Roslyn Source Generators & Multi-Backend Reference

## 1. Roslyn Source Generator Attributes (`EraScript.Attributes`)

Add the generator project as an Analyzer in the consuming `.csproj`:
```xml
<ProjectReference Include="..\EraScript.Generators\EraScript.Generators.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false" />
```

| Attribute | Target | Default Naming Rule | Generated Members |
| :--- | :--- | :--- | :--- |
| `[EraModule]` or `[EraModule("Custom")]` | `partial class` (static or instance) | Strips leading `Era` and trailing `Module` (e.g. `EraMathModule` → `Math`, `DuelApiModule` → `DuelApi`). All `public` methods → `snake_case`, stripping trailing `Async`. | `InstallToLua(LuaState)` + `InstallToBackend(IEraLuaBackend)` + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraGlobal]` | `partial class` (static or instance) | Exports all `public` methods as top-level global `snake_case` functions (stripping `Async`). | `InstallToLua(LuaState)` + `InstallToBackend(IEraLuaBackend)` + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraHostType]` or `[EraHostType("Name", IsCharacter = true)]` | `partial class` / `partial record` | Class name (or explicit `typeName`). All script-compatible `public` properties & methods → `snake_case`. | `ToLuaTable()` + `ToBackendTable(IEraLuaBackend)` (bidirectional write-back proxy) + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraConfig]` or `[EraConfig("recipe", RegistryName = "Recipes")]` | `partial class` / `partial record` | Single source of truth for `.erc` Xmake DSL blocks (`EraConfigGenerator`); properties → `set_<k>` / `add_<k>` / `remove_<k>`, plus `[EraConfigKey]`, `[EraConfigField(Symbolic = true)]`, `[EraConfigCompositeVerb]`, `[EraConfigMapVerb]`. | `static ConfigDescriptor` + `static RegisterToCatalog(HostTypeCatalog)` + `static FromConfigDecl(ConfigDecl, IEnumerable<ConfigEntry>?)` + `ApplyConfigEntries(...)` |
| `[EraKojoHook]` or `[EraKojoHook("DUEL_TURN")]` | `partial class` / `partial record` | Single source of truth for `.erk` hook attributes (`EraKojoGenerator`); properties → `[EraKojoHookParam]` positional / `UPPER_SNAKE_CASE` named args, default `ctx` type & aliases. | `static HookDescriptor` + `static RegisterToCatalog(HostTypeCatalog)` + `static FromAttribute(EraAttribute)` |
| `[EraKojoLibrary]` + `[EraKojoCommand]` / `[EraKojoMetaKey]` / `[EraKojoPacingTag]` | `partial class` | Single source of truth for `.erk` stage/action commands (e.g. `@BGM`, `@CUTIN`), `@CHOICE` metadata keys, and pacing tags (`EraKojoGenerator`). | `static KojoDescriptor` + `static RegisterToCatalog(HostTypeCatalog)` + `InstallToLua(LuaState)` + `InstallToBackend(IEraLuaBackend)` |
| `[EraSerializable]` | `partial class` / `partial record` | Zero-reflection, NativeAOT-friendly bidirectional save/state serializer (`EraSerializerGenerator`). | `IEraFormatter<T>` auto-registered via `[ModuleInitializer]` across all 4 VM backends |
| `[EraName("alias")]` | `public` method / property | Overrides automatic `snake_case` name. | — |
| `[EraIgnore]` | `public` method / property | Excludes a `public` member from script export. | — |

### Async Host Methods (Zero-`await` in `.ers`)
Methods returning `ValueTask` / `ValueTask<T>` / `Task` / `Task<T>` with optional trailing
`CancellationToken` automatically suspend the `LuaCSharp` execution context when called from `.ers`:
```csharp
public async ValueTask<int> FetchBonusAsync(int baseVal, CancellationToken ct)
{
    await Task.Delay(10, ct);
    return baseVal + 77;
}
// Called in .ers simply as: const v = MyMod.fetch_bonus(100)
```

## 2. `EraRuntime` (Default `LuaCSharp` Backend)

```csharp
using var rt = new EraRuntime()
    .UseCoreStd(rngSeed: 12345)          // Math, Str (UTF-8 Rune-safe), Rng
    .UseWorkspace(baseDirectory: "./")   // Workspace.* metaprogramming module
    .UseModuleResolver(path => File.Exists(path) ? File.ReadAllText(path) : null)
    .UseSayHandler(async (req, ct) =>
    {
        // req: EraSayRequest(Speaker, Expression, Text, Options)
        await PlayDialogueAsync(req, ct);
    });

// Register character (sets Lua global + Chara type in compiler catalog)
var dmg = new LuaTable { ["name"] = "Dark Magician Girl", ["favor"] = 120 };
rt.SetCharacter("dmg", dmg);

// Execute script and call exported function
var (compiled, returns) = await rt.ExecuteAsync(source, "quest.ers");
var exports = returns[0].Read<LuaTable>();
var fn = exports["run_quest"].Read<LuaFunction>();
var fnReturns = await rt.CallAsync(fn, [100]);

// Invoke [Talk] hooks by descending priority
int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [dmg], stopOnHandled: true);

// Query declarative config blocks
var cfg = rt.Configs.Find("chara", "dmg");
```

## 3. Built-in `CoreStd` API (Pure C#, Opt-In via `.UseCoreStd()`)

- `Math`: `clamp(v, min, max)`, `floor(v)`, `ceil(v)`, `round(v)`, `abs(v)`, `min(a, b)`, `max(a, b)`, `lerp(a, b, t)`.
- `Str` (Unicode Rune-safe, 0-based): `len(s)`, `sub(s, start, length?)`, `contains(s, sub)`, `upper(s)`, `lower(s)`, `trim(s)`.
- `Rng` (seedable): `next_int(minInclusive, maxExclusive)`, `chance(probability)`, `pick(array)`.

## 4. 6 Lua Targets (`LuaTarget`) & 4 Built-In VM Backends

| `LuaTarget` | `build.ers` Alias | `const` Emit | `continue` Emit | Dialect Extras |
| :--- | :--- | :--- | :--- | :--- |
| `Lua51` | `"lua51"` / `"5.1"` | `local x = ...` | `repeat ... until true` + `_brk` | Strict Lua 5.1, zero `goto` |
| `LuaJIT` | `"luajit"` / `"jit"` | `local x = ...` | `goto __era_cont_N` | LuaJIT 2.1 |
| `Lua52` | `"lua52"` / `"5.2"` | `local x = ...` | `goto __era_cont_N` | Default (`LuaCSharp` / `MoonSharp`) |
| `Lua53` | `"lua53"` / `"5.3"` | `local x = ...` | `goto __era_cont_N` | Lua 5.3 |
| `Lua54` | `"lua54"` / `"5.4"` | `local x <const> = ...` | `goto __era_cont_N` | Native `<const>` (`NuLua` / `NLua`) |
| `Luau` | `"luau"` / `"roblox"` | `local x = ...` | Native `continue` | Native `+=`/`-=`/`*=`/`/=` & `(if c then a else b)` (`NuLua` Luau) |

| Backend Class | Package | Underlying VM | Sandbox Guarantee |
| :--- | :--- | :--- | :--- |
| `LuaCSharpBackend` | `EraScript.Runtime` | `LuaCSharp 0.5.8` (pure C# Lua 5.2, AOT-friendly, async) | Bare `LuaState.Create()` + `EraSandboxLimits` |
| `NuLuaBackend` | `EraScript.Runtime.NuLua` | `NuLua 0.2.0` (`CreateLua54()` / `CreateLuau()`, native async) | Bare `ILuaState` stripping all Lua stdlibs + `EraSandboxLimits` |
| `NLuaBackend` | `EraScript.Runtime.NLua` | `NLua 1.7.9` (native C Lua 5.4) | Strips `os`/`io`/`debug`/`package`/`string`/`table`/`math`/`dofile`/`loadfile`/`require` + `EraSandboxLimits` |
| `MoonSharpBackend` | `EraScript.Runtime.MoonSharp` | `MoonSharp 2.0.0.0` (pure C# Lua 5.2/5.1) | `CoreModules.None` + safe `setmetatable`/`getmetatable`/`next`/`type` + `EraSandboxLimits` |

To plug in a custom Lua VM (e.g. Laylua / KeraLua / Luau), implement `IEraLuaBackend`
(`EraScript.Runtime.Abstractions`) and pass it to `new EraEngine(customBackend)`. `EraEngine`
automatically handles compilation for `backend.TargetLua`, `EraRuntimeBootstrap`, `CoreStd`,
hooks, configs, and `EraSourceMap` error line mapping.
