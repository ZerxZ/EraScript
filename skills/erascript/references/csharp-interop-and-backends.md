# C# Interop, Roslyn Source Generators & Multi-Backend Reference

## 1. Roslyn Source Generator Attributes (`EraScript.Attributes`)

Use the core, runtime and analyzer references below. Adjust paths relative to your project.
```xml
<ItemGroup>
  <ProjectReference Include="../src/EraScript/EraScript.csproj" />
  <ProjectReference Include="../src/EraScript.Runtime/EraScript.Runtime.csproj" />
  <ProjectReference Include="../src/EraScript.Generators/EraScript.Generators.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
</ItemGroup>
```

| Attribute | Target | Default Naming Rule | Generated Members |
| :--- | :--- | :--- | :--- |
| `[EraModule]` or `[EraModule("Custom")]` | `partial class` (static or instance) | Strips leading `Era` and trailing `Module` (e.g. `EraMathModule` → `Math`, `DuelApiModule` → `DuelApi`). Compatible `public` methods → `snake_case`, stripping trailing `Async`. | `InstallToLua(LuaState)` + `InstallToBackend(IEraLuaBackend)` + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraGlobal]` | `partial class` (static or instance) | Exports compatible `public` methods as top-level global `snake_case` functions (stripping `Async`). | `InstallToLua(LuaState)` + `InstallToBackend(IEraLuaBackend)` + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraHostType]` or `[EraHostType("Name", IsCharacter = true)]` | `partial class` / `partial record` | Class name (or explicit `typeName`). All script-compatible `public` properties & methods → `snake_case`. | `ToLuaTable()` + `ToBackendTable(IEraLuaBackend)` (bidirectional write-back proxy) + `static RegisterToCatalog(HostTypeCatalog)` |
| `[EraConfig("recipe", RegistryName = "Recipes")]` | `partial class` / `partial record` | Single source of truth for `.erc` Xmake DSL blocks (`EraConfigGenerator`); properties → `set_<k>` / `add_<k>` / `remove_<k>`, plus `[EraConfigKey]`, `[EraConfigField(Symbolic = true)]`, `[EraConfigCompositeVerb]`, `[EraConfigMapVerb]`. | `static ConfigDescriptor` + `static RegisterToCatalog(HostTypeCatalog)` + `static FromConfigDecl(ConfigDecl, IEnumerable<ConfigEntry>?)` + `ApplyConfigEntries(...)` |
| `[EraKojoHook]` or `[EraKojoHook("DUEL_TURN")]` | `partial class` / `partial record` | Single source of truth for `.erk` hook attributes (`EraKojoGenerator`); properties → `[EraKojoHookParam]` positional / `UPPER_SNAKE_CASE` named args, default `ctx` type & aliases. | `static HookDescriptor` + `static RegisterToCatalog(HostTypeCatalog)` + `static FromAttribute(EraAttribute)` |
| `[EraKojoLibrary]` + `[EraKojoCommand]` / `[EraKojoMetaKey]` / `[EraKojoPacingTag]` | `partial class` | Single source of truth for `.erk` stage/action commands (e.g. `@BGM`, `@CUTIN`), `@CHOICE` metadata keys, and pacing tags (`EraKojoGenerator`). | `KojoDescriptor` and `RegisterToCatalog`, plus `InstallToLua` and `InstallToBackend` when `SchemaOnly = false` |
| `[EraRegistry]` or `[EraRegistry("Content")]` | `static partial class` | Collect bindings from this assembly or select types with `[EraRegistryGroup("Content")]`. | `RegisterToCatalog`, `InstallToBackend` and, when referenced, `InstallToLua` / `ConfigureLsp` |
| `[EraSerializable]` | `partial class` / `partial record` | Zero-reflection, NativeAOT-friendly bidirectional save/state serializer (`EraSerializerGenerator`). | `IEraFormatter<T>` auto-registered via `[ModuleInitializer]` across all 4 VM backends |
| `[EraName("alias")]` | `public` method / property | Overrides automatic `snake_case` name. | — |
| `[EraIgnore]` | `public` method / property | Excludes a `public` member from script export. | — |

### Register new config scopes and actions

```csharp
using EraScript.Attributes;

[EraConfig("recipe", RegistryName = "Recipes", Aliases = ["配方"])]
public sealed partial class RecipeConfig
{
    [EraConfigKey] public string Key { get; set; } = "";
    public int Price { get; set; }
    [EraConfigField(Symbolic = true, AllowRemoveVerb = true)]
    public List<string> Tags { get; set; } = [];
    [EraConfigMapVerb("set_ingredient", KeyParam = "item", ValueParam = "amount")]
    public Dictionary<string, int> Ingredients { get; set; } = new();
}

[EraKojoHook("ORDER_READY", CanonicalName = "OrderReady")]
public sealed partial class OrderReadyHook
{
    [EraKojoHookParam("ORDER_ID", PositionalIndex = 0)]
    public string OrderId { get; set; } = "";
    public int Priority { get; set; }
}

[EraKojoLibrary]
[EraKojoMetaKey("COST", "cost", Targets = EraKojoMetaTarget.Choice)]
[EraKojoPacingTag("[beat]", "beat")]
public sealed partial class CafeCommands
{
    [EraKojoCommand("BANNER", Localized = true, Aliases = ["横幅"])]
    public void Banner(string text) => Console.WriteLine(text);
}
```

In an async method using `EraScript.Semantics` and `EraScript.Runtime`, apply the registrations before parsing.

```csharp
static void Configure(HostTypeCatalog catalog)
{
    RecipeConfig.RegisterToCatalog(catalog);
    OrderReadyHook.RegisterToCatalog(catalog);
    CafeCommands.RegisterToCatalog(catalog);
}

using var rt = new EraRuntime();
Configure(rt.Compiler.Catalog);
new CafeCommands().InstallToLua(rt.State);
var (compiled, _) = await rt.LoadKojoAsync("""
    @ORDER_READY("latte", PRIORITY: 100)
    @KOJO serve
        @横幅 "拿铁做好了"
    """, "kojo/serve.erk");
int fired = await rt.Hooks.InvokeAsync(rt.State, "OrderReady");
```

For stage cues, derive the components the host needs from `EraCastCommands`, `EraCaptionCommands`, `EraPacingCommands` or `EraAudioCommands` in `EraScript.Kojo`. Call `captions.InstallToBackend(rt.Backend)` on your concrete instance. The backend shares `rt.State`. With `EraEngine` use `engine.Backend`. Let the runtime own disposal. Implement `WaitAsync` and `PauseAsync` with cancellation on asynchronous VMs. On synchronous VMs record the cue for playback and return `ValueTask.CompletedTask`.

Index `result.KojoTexts` by file and key. A spoken `{#reply}` reference already contains the declared value when the host receives the line. Recompile after changing a value. A runtime dictionary edit does not alter a compiled scene.

For dialogue, instantiate `new EraDialoguePlayer(rt.Backend, rt.Compiler.Catalog.KojoCatalog)` after registration. In `UseSayHandler` call `player.Plan(request.Text, request.Options)` before returning from the callback. A plan has `Id`, `Speed` and ordered `Steps`. For static previews use `plan.VisibleText`. The incoming `request.Text` still contains markup. Play each `Confirm` step exactly once. A final `[>]` suppresses only the default prompt. `Voice` suggests a resource key. Resolve it in the current scene and tolerate missing recordings. Handle `Text`, `Delay`, `Confirm`, `Clear` and `Tag` through the host. `await plan.PlayAsync(present, ct)` waits for each step. Synchronous backends can enqueue the plan and return `ValueTask.CompletedTask`. Substitute player-supplied values after splitting the translated text into steps.

For group lines `request.Speaker` is the primary object. Validate every actor in `plan.SpeakerIds` before resolving `plan.SpeakerName(primaryName, resolveName)`. Solo lines have an empty ID list. Keep one `EraDialogueBacklog` per session. After playback call `RecordLine(plan, name, request.Expression, displayedText)` with the final substituted text. `RecordNarration` and `RecordChoice` add narration and accepted labels. `Snapshot()` can be read after VM disposal. `LOG: false` excludes this line from the backlog and prevents stage rollback across it.

Use `new EraDialogueCursor(plan, scope, saved)` for resumable playback. Scope the bookmark by slot, file, actor and stable line location. Save `Capture()` after each successful `PlayNextAsync(present, autoPlay, ct)`. Restore `DisplayedText` directly after a successful resume. `Restart()` retains the read flag, and `TrySkipRead()` only skips a previously completed version. Persist scene position and choices separately. Never replay a transaction to restore a line.

Use `EraStageTimeline.PlayAsync(plan, actorId, expression, present, ct)` to commit a snapshot after the full line succeeds. `TryRollback()` restores the previous `Current` snapshot. Redraw it without repeating commands or transactions. Call `Seal()` on branch selection, scene exit and settlement. Hosts converting `plan.Steps` manually must handle `Parallel` via `step.StageActions`. The player and cursor already start each callback and wait for the full group. Cancel external media separately on failure.

Install `new EraSceneCommands(PresentCue).InstallToBackend(vm.Backend)` for standalone directions. Inline actions expose the same `EraStageCue` through `action.Cue`. Call `stage.Commit(cue)` for standalone scene, camera and movement cues. Feed standalone cast changes such as `@SHOW` through `stage.CommitAction(action)` so later moves find the actor. Timeline playback already projects inline actions. Restore the camera anchor, zoom and final positions from the snapshot. Keep interpolation in the renderer.

Use `ErkVisualCodec.CollectStageResources(doc, route)` to collect literal keys from all branches and imported libraries, plus resolved stage actions from the previewed route. Report errors with `FilePath` and `Line`. Check dynamic keys again when binding to actual host assets.

Handle `ChangeExpression` and `ChangeAppearance` through `EraSceneCommands`. Use `cue.Target` for the actor, `cue.Preset` for the resource key and `cue.Seconds` for the blend duration. Keep textures in the host. Restore `EraStageActor.Appearance`, `Expression` and `Position` together. Use `ErkRoutePreview.Branches` for source locations and counts of actual outcomes. An empty `Outcomes` map means the group was never reached on this run.

Serialize `stage.Capture(scope, revision, nextLine).ToJson()` after an eligible line. Playback in progress, `LOG: false` and `Seal()` block capture. Include dependency and locale changes in your route revision. Check `EraStageBookmark.TryRead(json, scope, revision, lineCount, out var saved)` before restoring `new EraStageTimeline(initial: saved.State)` and advancing from `saved.NextLine`. Revalidate resource keys. Avoid replaying actions, VM calls or settlements.

For `.erk` modules, use a read-only `EraRuntime.UseFileSystem` with the correct virtual filename or a stable `UseModuleResolver`. The resolver can be called for signatures and again for execution. Register character types at compile time. Skip `Ast.IsFragmentLibrary` units in the scene installation loop. Use `ExecuteCompiledAsync` with the virtual path and upgrade the bundle reader before distributing libraries.

Inside `ask`, copy the menu with `EraChoiceMenu.Read(backend, options)`. Present `Choices` in order with disabled rows and reasons. Return an ID accepted by `Selected(id)`. Only `@CHOICE` filters hidden options and validates results in generated Lua. An ordinary `ask(...)` call retains the host contract.


- A successful run prints the banner and fires one hook. Check `compiled.ParaTranzEntries` for its text. A choice marked `[COST: 10]` passes `cost` to the host's `ask` handler. The UI interprets `[beat]`.
- `RecipeConfig.FromConfigDecl(decl, inheritedDefaults)` applies supplied defaults, then the declaration. Give the model a parameterless constructor, writable properties and initialized collections. `OrderReadyHook.FromAttribute(attr)` reads hook arguments from a function declaration.
- Use `[EraRequired]` for presence after inheritance, `[EraRange(1, 50)]` for scalar values, `[EraLength(2, 4)]` for count and `[EraElementRange(1, 30)]` for individual list or dictionary values. Bounds are inclusive. An `[EraConfigField(Aliases = ["amounts"])]` alias resolves to the same AST key, runtime field and LSP metadata. `KeyOptional = false` requires a key and `AllowExtends = false` rejects both inheritance spellings.
- Use `[EraAllowedValues("slow", "fast", IgnoreCase = true)]` to share legal strings with completion. Keep `Symbolic = true` on `[EraConfigField]` if bare identifiers are permitted.
- Mark ID fields with `[EraReference("item")]`. On a dictionary, use `[EraReference("item", MapKey = true)]` for keys and a second attribute for string values when needed. Missing targets report `ERA229` after workspace merging. Only set `AllowEmptyCatalog = true` when the target kind can be absent entirely.
- Export `catalog.ConfigDesugarCatalog.Descriptors.Values` with `EraConfigDocumentation.ToMarkdown` or `ToJson` to include host-defined schemas. The CLI only knows the built-ins and `mod.erc`.
- `[EraSerializable]` handles `init`, `required`, readonly record structs, nullable enums and nested typed collections. Map public constructor parameters to properties by name and type. Store oversized unsigned 64-bit values as decimal strings for portable round trips.
- `params T[]` signatures check every script argument. Use `[EraName]` to disambiguate overloads and `[EraIgnore]` for C# helpers with unsupported parameter types. `ERAGEN` errors refer to the consuming C# source.
- Use initialized `List<int>` or writable `int[]` properties for ordered IDs and `Dictionary<string, int>` for keyed limits. The generator infers element types. `set_` replaces, `add_` appends in order and `remove_` removes every matching literal. Use `[EraConfigField(AllowRemoveVerb = true)]` to include removal in completion. Reserve `HashSet<T>` for unique values.
- Register the model before `EraCompiler.Compile` to diagnose literal type and range errors. `EraParser.Parse` alone skips this check. `EraConfigAstReader.TryReadList<T>` rejects the entire list on an unreadable element or spread. Keep business rules such as positive IDs in the host.
- `LoadConfigAsync` resolves same-file `extends` when emitting Lua. Use `EraWorkspace` for cross-file parents. `FromConfigDecl` reads the original AST, so supply resolved inherited entries explicitly. When reading large Lua 5.4 integers from `NLuaBackend`, handle both `double` and `long`. Native integers outside the safe double range retain their `long` value.
- Apply `Configure(ws.Compiler.Catalog)` to independent workspaces. In an embedded LSP use `new EraLspWorkspace { ConfigureCatalog = Configure }`. Pass the configured catalog to `ErcVisualCodec.FromSource`, `ErcVisualCodec.ToSource`, `ErkVisualCodec.FromSource` and `EraFormatter.Format`. Static editor grammars use built-in declarations.
- With `EraEngine`, use `Configure(engine.Compiler.Catalog)` and `new CafeCommands().InstallToBackend(engine.Backend)`. Invoke the canonical hook name with `engine.InvokeHooksAsync`. The built-in schema-only stage library describes commands such as `@BG` and `@BGM`. Install actual functions in the host.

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
    .UseWorkspaceDirectory("./content")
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

| Backend Class | Package | Underlying VM | VM setup |
| :--- | :--- | :--- | :--- |
| `LuaCSharpBackend` | `EraScript.Runtime` | `LuaCSharp 0.5.8` (pure C# Lua 5.2, AOT-friendly, async) | Bare `LuaState.Create()` |
| `NuLuaBackend` | `EraScript.Runtime.NuLua` | `NuLua 0.2.0` (`CreateLua54()` / `CreateLuau()`, native async) | Bare `ILuaState` stripping all Lua stdlibs |
| `NLuaBackend` | `EraScript.Runtime.NLua` | `NLua 1.7.9` (native C Lua 5.4) | Strips `os`/`io`/`debug`/`package`/`string`/`table`/`math`/`dofile`/`loadfile`/`require` |
| `MoonSharpBackend` | `EraScript.Runtime.MoonSharp` | `MoonSharp 2.0.0.0` (pure C# Lua 5.2/5.1) | `CoreModules.None` + safe `setmetatable`/`getmetatable`/`next`/`type` |

To plug in a custom Lua VM (e.g. Laylua / KeraLua / Luau), implement `IEraLuaBackend`
(`EraScript.Runtime.Abstractions`) and pass it to `new EraEngine(customBackend)`. `EraEngine`
handles compilation for `backend.TargetLua`, `EraRuntimeBootstrap`, opt-in `CoreStd`,
hooks, configs, and `EraSourceMap` error line mapping.


`UseSandboxLimits` enables step and timeout checks for instrumented execution. `ExecuteAsync` selects instrumentation when configured before compilation. Precompiled Lua and bundles retain their original emission options. Target Lua 5.2 for `EraRuntime` and use `engine.TargetLua` for `EraEngine`.

### Chapter progress

Both `EraRuntime` and `EraEngine` expose `StoryState`. Use `EraStorySnapshot` from `EraScript.Runtime.Abstractions` to share the CLI preview format.

```csharp
string saved = EraStorySnapshot.ToJson(vm.StoryState.Capture());
vm.StoryState.Restore(EraStorySnapshot.FromJson(saved));
```

Save between scenes. Keep dialogue bookmarks and host-owned gameplay data separately. Restore validates the whole snapshot before replacement, keeps keys for unloaded chapters and fills missing known keys from defaults. Call `vm.StoryState.Reset()` on a new game. Migrate renamed keys in existing saves.

### Localized voice lookup

Read `plan.VoiceKey` inside the host, using `VOICE` first and `ID` second. Scope the lookup to the current content pack and scene. `EraVoiceResolver.Resolve(plan.VoiceKey, "zh_Hans_CN", lookup, "en")` passes `(locale, key)` to the callback, trying `zh-hans-cn`, `zh-hans`, `zh`, `en` and the empty locale in order. Return null for missing audio. Keep playback plans and bookmarks independent of resolved file paths.

Resolve backgrounds, portraits and audio under the same locale policy. `EraResourceResolver.LanguageChain("zh_Hans_CN", "en")` yields `zh-hans-cn`, `zh-hans`, `zh`, `en` and the empty string. `Resolve` passes each tag and the unchanged key to the host. Return `null` on a miss. Restrict lookups to approved keys in the owning pack. `EraVoiceResolver` uses this same resolver.

Use `EraTranslationCatalog` with the current source entries. Load each locale via `AddLocale` after decoding with `LocalizationCodec`. Query `Resolve(key, locale, fallbackLocale)` or export `ResolveAll`. Blank translations fall through to the next language, then the original text.

### Inline stage data

Use `AllowInline = true` on a visible `[EraKojoCommand]` accepting literal names or no arguments. Check `SupportsInline` on its generated descriptor. `EraDialoguePlayer` emits an `EraDialogueStepKind.Stage` step with `Action.Directive`, `Action.Effect` and `Action.Arguments`. Dispatch only supported effects in order, never run text as Lua. Keep `VoiceKey` for the initial voice. `[@VOICE bell]` marks a later change within a line. Test history, cancellation and playback with missing assets.
