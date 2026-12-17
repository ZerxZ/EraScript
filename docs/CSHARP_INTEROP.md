# C# 与 EraScript（`.ers`）双向交互指南

本文档展示 **C# (.NET 10) 宿主** 与 **EraScript (`.ers`) 脚本** 之间常用交互方式，并附可直接运行的对应单元测试（见 [CSharpInteropTests.cs](../tests/EraScript.Tests/CSharpInteropTests.cs)）。

---

下列示例以 [example 工程](../example/EraScript.Example.csproj) 的引用为准。类型声明放在单独的 `.cs` 文件，调用代码在异步方法中使用。按需导入 `EraScript.Attributes`、`EraScript.Runtime` 与 `Lua`。

## 1. 推荐方式：Roslyn 零反射源生成器（C# → `.ers`）

只需在 C# 类上贴一个 `[EraModule]`、`[EraGlobal]` 或 `[EraHostType]`，编译器自动扫描模块与全局类的兼容 `public` 方法，以及宿主类型的兼容 `public` 属性和方法并将 PascalCase（含 `Async` 后缀）直接转为 `.ers` 的 `snake_case`，无需逐个成员手写特性与名字（个别排除用 `[EraIgnore]`，改名用 `[EraName("...")]`）：

```csharp
using EraScript.Attributes;

// 1) 导出带状态的模块（模块名自动去 Module 后缀 -> GameApi，方法自动转 snake_case + 去 Async）
[EraModule]
public sealed partial class GameApiModule
{
    public int PlayerDp { get; private set; } = 1000;
    public List<string> Log { get; } = [];

    public int AddDp(int amount)                                               // -> GameApi.add_dp
    {
        PlayerDp += amount;
        Log.Add($"dp+{amount}");
        return PlayerDp;
    }

    // 异步宿主函数：自动去 Async -> GameApi.ask_choice，.ers 剧本无需写 await！
    public async ValueTask<string> AskChoiceAsync(string prompt, CancellationToken ct)
    {
        Log.Add($"ask:{prompt}");
        await Task.Delay(10, ct);
        return "accept";
    }
}

// 2) 导出宿主对象类型（类型名自动取 PlayerProfile，属性与方法全自动转 snake_case）
[EraHostType]
public sealed partial class PlayerProfile
{
    public string Name { get; set; } = "决斗者";       // -> profile.name
    public int Level { get; set; } = 5;               // -> profile.level

    public int LevelUp(int gain = 1)                  // -> profile.level_up
    {
        Level += gain;
        return Level;
    }
}
```

安装到 `EraRuntime`：

```csharp
using var rt = new EraRuntime().UseCoreStd();

var gameApi = new GameApiModule();
gameApi.InstallToLua(rt.State);
GameApiModule.RegisterToCatalog(rt.Compiler.Catalog);

PlayerProfile.RegisterToCatalog(rt.Compiler.Catalog);
var profile = new PlayerProfile();
rt.SetGlobal("profile", profile.ToLuaTable());
rt.Compiler.Catalog.RegisterGlobal("profile", rt.Compiler.Catalog.NamedTypes["PlayerProfile"]);
```

---

## 2. Xmake 风格 `.erc` 配置与 `.ers` 脚本回调（`.erc` / `.ers` ↔ C#）

本地化配置时，先注册宿主类型，按 `[EraConfigField(Localized = true)]` 标记说明、列表或映射。用 `EraConfigLocalization.Map` 取得显示声明，再调用生成的 `FromConfigDecl`。保留源声明供业务校验和脚本读取。见[配置示例](GENERATORS_AND_LOCALIZATION.md#声明可翻译的配置字段)。

本节使用默认的宽松文件分层。开启 `StrictFileSeparation` 后，需将 `@Talk` 移入 `.erk`，否则会收到 `ERA219`。静态角色/数据通过 Xmake 风格 `.erc` 声明（`chara("dmg")` + `set_*`），运行期逻辑与钩子在 `.ers`（或口上 `.erk`）中调用上述 C# 模块、宿主对象、定义 `record` 并导出 `function` 给 C# 主动调用：

```erc
// data/chara/dmg.erc
chara("dmg")
    set_id(101)
    set_name("黑魔导女孩")
    set_favor(120)
```

```ers
// scripts/quest.ers
record BattleSummary(total_dp: int, rank: string, choice: string)

@Talk(priority: 200)
function on_morning_talk(dmg: Chara): bool {
    using dmg
    smile("早安，{name}！要来决斗吗？")
    favor += 10
    return true
}

export function run_quest(bonus: int = 50): BattleSummary {
    const choice = GameApi.ask_choice("接受黑魔导女孩的挑战？")
    const newLevel = profile.level_up(1)
    const totalDp = GameApi.add_dp(bonus + newLevel * 10)
    return BattleSummary(totalDp, totalDp >= 1100 ? "S" : "A", choice)
}
```

---

## 3. C# 主动加载 `.erc`、调用 `.ers` 函数、触发钩子与读取返回值

### 不播放剧情时读取界面台词

下面读取[开店文件](../example/content/kojo/aria/opening.erk)中的 `@TEXT greeting`。`compiler` 使用游戏现有的宿主目录。若已经构建工作台，可直接取 `unit.CompileResult`。

```csharp
var result = compiler.Compile(source, "kojo/aria/opening.erk", strictFileSeparation: true);
if (!result.Success) throw new InvalidDataException(string.Join("\n", result.Diagnostics));
var texts = result.KojoTexts.ToDictionary(t => t.Key, t => t.Text, StringComparer.Ordinal);
string greeting = texts["greeting"];
```

`KojoTexts` 也保留每个段头的 `Span`。同一键可在多位角色的不同文件中复用。若宿主要合并为全局键表，合并时检查冲突。只接收静态正文的入口可检查 `result.Ast!.Declarations.All(d => d is KojoTextDecl)`，类型位于 `EraScript.Ast`。混合场景若已执行 `ExecuteAsync`，使用返回的 `CompileResult` 即可。

`@TEXT reply: 在店里等你` 和多行声明使用相同的 `KojoTextDecl`。`result.Ast!.KojoTextReferences` 列出本文件的引用及键所在位置。编译器把 `{#reply}` 换成字符串字面量，宿主收到的发言已含正文，无需再做键替换。直接改动宿主端字典不会改写已编译的脚本。语言包若要变更这些值，请在编译前应用对应翻译。

### 执行脚本并接收对白

当一行只写 `mei.smile:` 时，每个缩进的台词行独立触发一次发言回调。标题行不产生空台词。`.happy: 台词` 只覆盖当前行的表情，`>` 旁白继续交给 `nar`。宿主可以沿用单句台词的接收逻辑。

```csharp
// 1) 拦截角色台词演出（可异步等待前端文字演出播完再继续跑下一句！）
var dialogueLog = new List<string>();
rt.UseSayHandler(async (req, ct) =>
{
    await Task.Delay(5, ct);
    dialogueLog.Add($"{req.Expression}:{req.Text}");
});

// 2) 执行 .erc 配置块、注入角色对象并执行 .ers 文件（获取模块导出的表）
await rt.ExecuteAsync(ercSource, "data/chara/dmg.erc");

var dmgTable = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 120 };
rt.SetCharacter("dmg", dmgTable);

var (_, moduleReturns) = await rt.ExecuteAsync(scriptSource, "quest.ers");
var exports = moduleReturns[0].Read<LuaTable>();

// 3) C# 主动调用 .ers 导出的 run_quest(100)，并读取返回的 record 字段
var runQuestFn = exports["run_quest"].Read<LuaFunction>();
var questRes = await rt.CallAsync(runQuestFn, [100]);
var summary = questRes[0].Read<LuaTable>();
double totalDp = summary["total_dp"].Read<double>(); // 1160
string rank = summary["rank"].Read<string>();        // "S"
string choice = summary["choice"].Read<string>();    // "accept"

// 4) C# 按优先级触发 .ers 中注册的 @Talk 钩子
int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [dmgTable], stopOnHandled: true);

// 5) C# 读取 .erc 声明的 chara 配置块
var dmgCfg = rt.Configs.Find("chara", "dmg");
string charaName = dmgCfg!.Data["name"].Read<string>(); // "黑魔导女孩"
```

---

### 事件开关

两套运行时都按优先级从高到低调度，同优先级保持跨文件注册顺序。分发开始时固定本轮候选名单，调用前重新检查标签与一次性状态。调用前取消不会消耗 `ONCE`。一旦进入处理函数，抛错或中途取消仍视为已触发，避免重入时重复执行。按源文件替换处理函数时参考[热重载指南](MODDING_AND_SECURITY.md#卸载与安装)。

[整份文件](../example/story/letters.erk)使用 `@FILE_TAGS("NTR")`。宿主可以先用 `vm.EventFilter.Allows(result.KojoFileTags)` 判断文件是否可见。读取界面文案时用 `result.GetVisibleKojoTexts(vm.EventFilter)`，预编译后用 `entry.GetVisibleKojoTexts(vm.EventFilter)`。仅有文件标签影响顶层 `@TEXT`。翻译导出继续读取完整的 `KojoTexts`，菜单切换后要刷新已缓存的文案。`Ast.KojoEventTags` 是文件涉及的标签全集，其中可能包含个别选项的标签，不适合判断整份文件是否可见。

`EraRuntime` 和 `EraEngine` 各自持有 `EventFilter`。在首次执行前加载玩家偏好，设置界面改动时调用同一实例的 `SetEnabled`。下面对应[打烊事件示例](../example/story/events.erk)。

```csharp
using var vm = new EraRuntime();
vm.SetCharacter("aria", new Lua.LuaTable());
vm.EventFilter.SetEnabled("NTR", false);
await vm.LoadKojoAsync(await File.ReadAllTextAsync("example/story/events.erk"), "events.erk");
int count = await vm.InvokeEventAsync("after_close");   // 纯爱路线
vm.EventFilter.SetEnabled("纯爱", false);
await vm.InvokeEventAsync("after_close");               // 无标签的普通问候
vm.EventFilter.SetEnabled("NTR", true);
await vm.InvokeEventAsync("after_close");               // 之前跳过的一次性事件
```

- `InvokeEventAsync` 只检查给定 ID，按优先级从高到低分发，默认遇到返回 `true` 的段落就停止。返回值是实际调用数。若需要广播，传 `stopOnHandled: false`。通用的 `Hooks.InvokeAsync` 和 `InvokeHooksAsync` 仍按钩子类别分发，并遵守同一过滤器。
- `IsEnabled(tag)` 读取开关。仅开放指定标签时，先 `Reset()`，设 `EnabledByDefault = false`，再逐个 `SetEnabled(tag, true)`。没有标签的兜底段落仍可用。`Reset()` 只清空偏好并恢复默认开启，保留已经消耗的 `ONCE` 记录。
- 设置菜单可以从编译结果的 `Ast.KojoEventTags` 收集每个文件的标签，包含选项和随机分支。跨文件合并时使用 `StringComparer.OrdinalIgnoreCase`。由游戏保存玩家偏好，读档时重新应用，`@STATE` 快照只记录剧情进度。
- 需要自行抽选时，在抽签前用 `vm.Hooks.GetEligibleHooks("Event")`（`EraEngine` 用 `vm.GetEligibleHooks("Event")`）取可用候选。`GetHooks` 保留完整注册表。直接调用 `Handler` 仍检查段落标签，但不代替分发器记录 `ONCE`。宿主提前把剧本执行成台词列表时，应在执行前设置偏好，切换后重新生成受影响的列表。

### 将同一组偏好用于配置、脚本和 Mod

在扫描清单后、创建工作台前设置开关。将 `new EraModLoadOptions { EventFilter = vm.EventFilter }` 传给 `EraModManager.CreateWorkspaceWithMods`，见[完整示例](../example/CafeContentFilters.cs)。未传过滤器时，加载器保留原有的启用策略。

- 直接从编译结果生成菜单或数据库时，遍历 `result.GetVisibleConfigs(vm.EventFilter)`。`result.Ast.Declarations` 仍包含全部配置。正常执行 `.erc` 时，运行时只注册允许的配置。
- 判断文件整体可用性用 `vm.EventFilter.Allows(result.FileTags)`。设置菜单可以合并各编译单元的 `result.EventTags` 和已发现的 `package.Manifest.EventTags`。其中包含局部标签，不能用于整份文件的可见性判断。
- `.ers` 中的 `tags_enabled(...)` 和已加载函数的 `@TAGS` 读取即时偏好。整份模块在加载时关闭会跳过初始化。更改文件、配置或包的可用性后，重建工作台、挂载层和运行时，再载入需要的内容。已有的配置表和模块缓存不会随开关自动更新。

## 4. 跨 Lua 后端通用交互（`EraEngine` + 四大 VM 后端）

如果你希望宿主代码完全不绑定到 `LuaCSharp`，可以在 **`LuaCSharpBackend`**、**`NuLuaBackend`（原生 Lua 5.4 & Luau 异步）**、**`NLuaBackend`（原生 C Lua 5.4）** 或 **`MoonSharpBackend`** 上使用同一套 `EraEngine` API（Roslyn 源生成器同样提供跨后端 `InstallToBackend(engine.Backend)` 与 `ToBackendTable(engine.Backend)`）：

```csharp
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;

using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
var api = new GameApiModule();
GameApiModule.RegisterToCatalog(engine.Compiler.Catalog);
api.InstallToBackend(engine.Backend);

var (_, ret) = await engine.ExecuteAsync("""
    export function calc(a: int, b: int): int {
        return GameApi.add_dp(a * b) + 1
    }
    """, "math_bridge.ers");

// 在 C# 侧调用脚本导出的 calc(6, 7) -> 1043
var exports = engine.Backend.ReadDictionary(ret[0]!);
var calcRes = await engine.Backend.CallAsync(exports["calc"]!, [6.0, 7.0]);
int answer = Convert.ToInt32(calcRes[0]); // 1043
```

### 按步骤呈现一条台词

在配置完指令目录后创建 `EraDialoguePlayer`。下面是一个可以直接运行的控制台检查，使用 `EraScript.Kojo`、`EraScript.Runtime` 和 `Lua`。它打印各步骤，实际游戏可把步骤转交文字框、语音和输入组件。

```csharp
using var rt = new EraRuntime();
rt.SetCharacter("mei", new LuaTable());
var player = new EraDialoguePlayer(rt.Backend, rt.Compiler.Catalog.KojoCatalog);
rt.UseSayHandler((request, ct) =>
{
    var plan = player.Plan(request.Text, request.Options);
    return plan.PlayAsync((step, token) =>
    {
        Console.WriteLine($"{plan.Id} {plan.Speed}x {step.Kind} {step.Value} {step.Seconds}");
        return ValueTask.CompletedTask;
    }, ct);
});
await rt.LoadKojoAsync("mei: 等等[WAIT 0.4]，给你。 [ID: ticket]", "station.erk");
```

`Plan` 在回调中读完 VM 选项，返回的 `EraDialoguePlan` 只含普通 .NET 数据。`Voice` 给出候选语音键，宿主应按场景区分文件内 ID，并自行处理资源不存在的情况。`Text` 追加文字，显示速度取 `plan.Speed`。`Delay` 与 `Confirm` 分别等待秒数和确认，`Clear` 清屏，`Tag` 交给宿主扩展。`PlayAsync` 逐步等待并传递取消令牌，同一并行组内的回调可重叠，正在等待的回调应响应令牌。翻译后再分段，分段后再替换玩家输入的占位符。

`request.Text` 保留整句中的标签。历史面板、列表、决斗短句等只需显示正文的界面可以读取 `plan.VisibleText`，它按顺序拼接所有文字片段，保留换行和转义后的字面内容。`先等[-]再走。[>]` 的可见正文是「先等再走。」。播放时只在「先等」后等待确认。宿主按步骤推进即可，无需再补句尾确认。

使用 `EraEngine` 时传入 `engine.Backend` 和 `engine.Compiler.Catalog.KojoCatalog`。同步 VM 可以在回调里仅构建并排队计划，立即返回 `ValueTask.CompletedTask`，在游戏主循环中播放。没有接入播放器的宿主仍会收到含节奏标签的整句 `Text`。参见[控制台接入](../example/CafeDialogue.cs)和[跨后端测试](../tests/EraScript.Tests/KojoDialoguePlaybackTests.cs)。


### 合说、选项和玩家回看

`mei,lin.smile: 一起出发！ [AS: 两人]` 仍只触发一次回调。`request.Speaker` 是第一位角色的对象。合说时 `plan.SpeakerIds` 按原文顺序包含全部 ID，单人时为空。先校验名单，再调用 `plan.SpeakerName(primaryName, resolveName)`。`AS` 优先于组合名，不能用显示名判断身份。

每次阅读会话创建一个 [EraDialogueBacklog](../src/EraScript/Kojo/Playback/EraDialogueBacklog.cs)，默认保留最近 200 条。以下操作分别放在台词播放完成、旁白显示完成和选项确认的位置。

```csharp
var log = new EraDialogueBacklog(capacity: 100);
log.RecordLine(plan, speaker, request.Expression, displayedText);
log.RecordNarration(narration);
var menu = EraChoiceMenu.Read(rt.Backend, options);
log.RecordChoice(menu, selectedId);
var entries = log.Snapshot();
```

`displayedText` 传占位符替换后的可见文本，省略时使用 `plan.VisibleText`。`LOG: false` 让 `RecordLine` 略过这句，也会截断可选的舞台回退历史。`Snapshot()` 返回独立快照，`Clear()` 清空会话。回看不会重放 VM、回滚变量或再次触发选择。

在 `ask` 回调中用 [EraChoiceMenu.Read](../src/EraScript/Kojo/Playback/EraChoiceMenu.cs) 复制标准字段。`menu.Choices` 保留可见项顺序和锁定原因，`menu.Selected(id)` 只返回允许选择的项。宿主返回字符串 ID，`RecordChoice` 只记录有效答案的文案与 ID。完整接入见[咖啡馆](../example/CafeDialogue.cs)。


### 句中演出

独立 `@VOICE bell` 通过宿主安装的舞台组件调用。句中的 `[-][@VOICE bell]` 由 [EraDialoguePlayer](../src/EraScript/Kojo/Playback/EraDialoguePlayer.cs) 生成 `Confirm` 和 `Stage` 两步，宿主在收到确认后再处理 `Stage`。调用 `plan.PlayAsync` 或逐步读取游标时检查 `step.Action`。它的 `Directive`、`Effect` 与 `Arguments` 分别给出命令名、演出语义和只读字面量参数。解析过程不会调用 Lua 全局函数。

```csharp
if (step.Action is { Effect: EraKojoStageEffect.Voice } cue)
{
    string clip = cue.Arguments[0];
    // 按当前场景与语言查找资源，交给宿主音频组件。
}
```

`plan.VoiceKey` 仍只表示句首语音。`plan.VisibleText` 和回看不包含命令。句中切换音轨无需再生成一条台词。用 `[EraKojoCommand(..., AllowInline = true)]` 公开自定义行内命令，限制见[生成器说明](GENERATORS_AND_LOCALIZATION.md)。


### 按语言查找配音

`plan.VoiceKey` 优先取 `VOICE`，再取 `ID`。两者都没有时返回 `null`。把查找限制在台词所属的项目、包和场景中，资源路径由宿主决定。

```csharp
var voices = new Dictionary<(string Language, string Key), string>
{
    [("zh", "cafe.welcome")] = "zh/cafe.welcome.ogg"
};
var resource = EraVoiceResolver.Resolve(plan.VoiceKey, "zh_Hans_CN",
    (language, key) => voices.GetValueOrDefault((language, key)), fallbackLocale: "en");
```

[查找器](../src/EraScript/Kojo/Playback/EraVoiceResolver.cs)依次尝试 `zh-hans-cn`、`zh-hans`、`zh`、`en` 和空语言标签，命中即停。当前语言和后备语言共享的父级只查询一次。没有资源时略过语音，照常播放文字与停顿。保持原始播放计划，切换语言不会因为文件路径改变而使书签失效。示例见 [CafeDialogue](../example/CafeDialogue.cs)。

同一套规则也适用于背景、立绘、音乐和由宿主管理的译文。`EraVoiceResolver` 委托给 [EraResourceResolver](../src/EraScript/Kojo/Playback/EraResourceResolver.cs)。先用稳定 ID 找到资源所属的包，再在该包内查询语言变体。空标签代表通用条目。无匹配时返回 `null`。以下示例只从已验证的清单中取值。

```csharp
var images = new Dictionary<(string Locale, string Key), string>
{
    [("zh", "harbor")] = "art/zh/harbor.png",
    [("", "harbor")] = "art/harbor.png"
};
string? image = EraResourceResolver.Resolve("harbor", "zh_Hans_CN",
    (tag, key) => images.GetValueOrDefault((tag, key)), fallbackLocale: "en");
```

批量检查可枚举 `EraResourceResolver.LanguageChain(locale, fallbackLocale)`。`NormalizeLocale` 对非法标签返回 `null`。查找器保留原始键，不改变大小写，也不解码文件。CLI 的 [Locales 清单](LSP_AND_DEBUGGER.md#静态资源检查)采用相同顺序。

已导出的原文和译文表可以分别交给 `new EraTranslationCatalog(source)` 和 `catalog.AddLocale("ja", translated)`，再用 `catalog.Resolve(key, "ja-JP", "en")` 取值。见[合并语言包](GENERATORS_AND_LOCALIZATION.md#按语言合并译文)。

### 读写剧本进度

`EraRuntime` 和 `EraEngine` 都提供 [StoryState](../src/EraScript/Runtime/EraStoryState.cs)。文件开头的 `@STATE visits = 0` 在当前 VM 第一次遇到这个键时初始化。宿主可以在两场演出之间保存或恢复这些值。

```csharp
using EraScript.Runtime.Abstractions;

// vm 是已经配置好的 EraRuntime 或 EraEngine。
string json = EraStorySnapshot.ToJson(vm.StoryState.Capture());
vm.StoryState.Reset(); // 新游戏
vm.StoryState.Restore(EraStorySnapshot.FromJson(json)); // 读档
```

- `Capture()` 返回独立的只读快照。JSON 根对象形如 `{"visits":2,"metAria":true}`，值限字符串、布尔和有限数字。重复键、`null`、嵌套对象或数组会被拒绝。
- `Restore` 完整校验后替换进度。快照缺少已加载的键时使用声明初值，未加载章节的键会保留到首次声明时再检查类型。已注册的段落随后读取新值。`Reset` 恢复已声明的初值，清掉其余键。
- 宿主管理存档位置、版本和键名迁移。角色属性、演出书签和当前执行位置各自保存。将试走结果用作起点时，先确认 `route.Stop == ErkPreviewStop.End`，再传入 `vm.StoryState.Restore(route.StoryState)`。

参考[四种后端与静态试走的互通测试](../tests/EraScript.Tests/KojoStoryStateTests.cs)和[两章示例](../example/README.md#跨章节试走)。

### 断点续读与自动播放


[EraDialogueCursor](../src/EraScript/Kojo/Playback/EraDialogueCursor.cs) 负责一句台词的进度。用 `scope` 区分项目、档案、文件、发言人和句子位置。下例假设已有 `plan`，以及上次保存的 `EraDialogueBookmark? saved`。`PresentAsync` 按上节的步骤类型处理显示、计时和输入，`Save` 由宿主实现。

```csharp
var cursor = new EraDialogueCursor(plan, "slot-1/port.erk/mei/ticket", saved);
if (cursor.Restored)
    ShowWithoutEffects(cursor.DisplayedText);

if (replay && cursor.IsFinished)
    cursor.Restart();
if (!skipRead || !cursor.TrySkipRead())
{
    while (await cursor.PlayNextAsync(PresentAsync, autoPlay, ct))
        Save(cursor.Capture());
}
else
    Save(cursor.Capture());
```

`NextStep` 指向下一步。书签只含版本键、步骤号和已读状态。成功完成一步才前移，取消、异常或重复调用不会提前标为已读。完成后恢复仍停在句尾，`Restart()` 从头重读并保留已读状态。内容变化或步骤越界时 `Restored` 为 `false`，从头开始。清屏前的文字不会重新出现。占位符替换和显示样式由宿主恢复。

`plan.AutoPlaySeconds` 只在默认句尾确认时有值。自动模式将这一步替换为 `Delay`，显式确认仍交给宿主。`TrySkipRead()` 只跳过已读版本的剩余呈现步骤。剧情分支、场景索引、玩家选择和世界数据由宿主另存，恢复时避免重跑已产生副作用的脚本。见[游标测试](../tests/EraScript.Tests/KojoCursorTests.cs)。


### 跨文件剧本和整句回退

用 `EraRuntime.UseFileSystem` 挂载只读源码。`ExecuteCompiledAsync` 和 `LoadKojoAsync` 都要传真实的虚拟文件名，便于解析 `./` 和 `../`。下例使用 [咖啡馆片段](../example/content/kojo/aria/counter.erk) 的目录结构，假设角色与演出组件已经安装。

```csharp
var files = new EraMemoryFileSystem(readOnly: true)
    .AddFile("aria/counter.erk", counterSource);
rt.UseFileSystem(files);
await rt.LoadKojoAsync(openingSource, "aria/opening.erk");
```

`EraEngine.UseModuleResolver` 和 `EraRuntime.UseModuleResolver` 接收原始导入串，宿主应只返回允许读取的模块源码。编译期需要片段签名，执行期加载模块导出，两次查询应对应同一份源码。单独调用 `EraCompiler.Compile` 时可传 `fragmentResolver` 或 `importedModules`。工作台直接链接已登记的模块。只遍历场景入口时跳过 `CompileResult.Ast.IsFragmentLibrary` 为真的单元。离线发布见[打包格式](LSP_AND_DEBUGGER.md)。

[EraStageTimeline](../src/EraScript/Kojo/Playback/EraStageTimeline.cs) 保存最近完成的整句快照。每个正在阅读的场景共用一条时间线，宿主将首位角色的稳定 ID 和表情传给 `PlayAsync`。合说成员取自 `plan.SpeakerIds`。

```csharp
var stage = new EraStageTimeline(capacity: 64);
await stage.PlayAsync(first, "mei", "smile", PresentAsync, ct);
await stage.PlayAsync(second, "lin", "normal", PresentAsync, ct);
if (stage.TryRollback())
    Redraw(stage.Current);
stage.Seal();
```

- [EraStageState](../src/EraScript/Kojo/Playback/EraStageState.cs) 保存背景键、角色表情、站位、发言标记、清屏后正文和音频键。`Project` 只计算下一帧，`Apply` 可接收单个动作。宿主负责变量替换、立绘、音频设备及回退后的重绘。
- `plan.Steps` 中的 `Parallel` 保留整组动作。手动转换计划时遍历 `step.StageActions`。使用 `plan.PlayAsync`、`cursor.PlayNextAsync` 或时间线时，宿主分别收到多个 `Stage` 回调。异步回调可以重叠，全部完成后才推进。回调要避免阻塞线程或并发进入同一 VM。
- 异常或取消会保留原来的游标或快照。已经开始的音频和动画需要宿主停止。回退不会执行 Lua、撤销世界状态或重发奖励。切换场景、接受分支或完成交易时调用 `Seal()` 清理历史。`LOG: false` 的句子不能回退到，也不能跨越。见[并行及历史测试](../tests/EraScript.Tests/KojoStageTimelineTests.cs)。


### 场景动作与整句存档

独立指令经 `new EraSceneCommands(PresentCue).InstallToBackend(rt.Backend)` 传给宿主。句中动作从 `step.Action?.Cue` 取得相同的 [EraStageCue](../src/EraScript/Kojo/Playback/EraStageCue.cs)，手动遍历并行组时用 `step.StageActions`。宿主检查资源键、可用预设和项目时长上限。独立指令呈现成功后可调用 `stage.Commit(cue)`。`stage.PlayAsync` 内的动作由整句投影统一提交，回调中不能再次提交。

`@CAMERA` 对应 `cue.Camera`，其中 `Anchor` 是焦点，`Zoom` 为倍率。`@MOVE` 用 `cue.Target` 标识角色，`cue.Preset` 标识站位。两个指令共用 `cue.Seconds`。独立登退场可在 `EraCastCommands` 实现中调用 `stage.CommitAction(action)`。`stage.Current` 与书签都保留镜头目标和多人站位，读档不重新插值。

同一个生成组件处理 `ChangeAppearance` 和 `ChangeExpression`。`cue.Target` 是演员 ID，`cue.Preset` 是外观或表情键。宿主可按角色、`EraStageActor.Appearance` 和 `Expression` 查找立绘。独立指令通过 `stage.Commit(cue)` 更新，行内动作随整句播放提交。读档恢复目标值，客户端掌握过渡时长和纹理。参见[四后端示例](../tests/EraScript.Tests/KojoAppearanceTests.cs)。

需要预检资源时，在执行剧本前枚举 `ErkVisualCodec.CollectStageResources(doc, route)`，按每个引用的 `Kind` 和 `Key` 查宿主目录。`FilePath` 和 `Line` 可直接用于提示。省略 `route` 仍会检查所有分支里的固定键。

```csharp
// scope 区分档案和路线。revision 应覆盖正文、依赖片段、选项和语言版本。
string json = stage.Capture(scope, revision, nextLine).ToJson();
if (EraStageBookmark.TryRead(json, scope, revision, lineCount, out var saved))
{
    stage = new EraStageTimeline(initial: saved.State);
    nextLine = saved.NextLine;
    Redraw(stage.Current);
}
```

`NextLine` 是宿主序列的下一句下标，可等于总句数。播放中、首句提交前、`LOG: false` 或 `Seal()` 后均不可捕获。版本、范围、格式或大小校验失败时 `TryRead` 返回 `false`；旧版 v1 存档省略 `Camera` 或 `Appearance` 时会自动补齐默认值，未知扩展字段会被忽略，显式写入非法 `null` 仍会被拒绝。存档含可见正文与资源键，宿主应重新核对资源。它不含撤销历史、动画进度或 VM。恢复只重绘静态画面，语音是否重播由宿主决定。句中续播另用 `EraDialogueCursor`。参见[书签与并行演出测试](../tests/EraScript.Tests/KojoSceneTests.cs)与[跨版本存档兼容测试](../tests/EraScript.Tests/SaveCompatibilityTests.cs)。

### 按组件安装演出能力

`EraRuntime.Backend` 与 `rt.State` 共享同一裸机。`EraEngine` 也公开 `Backend`。对每个需要的组件调用一次生成的 `InstallToBackend`，由运行时统一释放后端。以下代码使用 `EraScript.Kojo` 和 `EraScript.Runtime`。

```csharp
using var rt = new EraRuntime();
new Captions().InstallToBackend(rt.Backend);
await rt.LoadKojoAsync("@CAPTION 三天后，旧车站。", "station.erk");

sealed class Captions : EraCaptionCommands
{
    public override void Title(string text) => Console.WriteLine(text);
    public override void Caption(string text) => Console.WriteLine(text);
    public override void Clear() => Console.WriteLine();
}
```

`EraPacingCommands.WaitAsync` 和 `PauseAsync` 返回 `ValueTask` 并接收 `CancellationToken`。在支持异步宿主回调的 VM 上，可以等待计时器或玩家确认后再继续。同步后端请记录事件到时间线并同步返回 `ValueTask.CompletedTask`，由播放器执行等待。示例见[暂停与跨后端测试](../tests/EraScript.Tests/KojoStageTests.cs)。

启用 `stopOnHandled: true` 时，`@KOJO` 的自然段尾与 `@RETURN` 都会停止本轮分发。希望继续时写 `@RETURN false`，或让宿主使用默认的全量分发。

## 5. 为宿主扩展配置和口上

| 需求 | 注册和读取方式 |
| --- | --- |
| 读取内置角色数据 | `EraCharaConfig.FromConfigDecl(declaration)` 读取 AST 中的静态字段。`rt.Configs.Find("chara", key)` 查询已执行的配置，`rt.SetCharacter` 提供可变角色实例 |
| 按领域注册 | 为 `static partial class` 标记 `[EraRegistry("Content")]`。同程序集中的参与类型标记 `[EraRegistryGroup("Content")]`。先调用 `RegisterToCatalog`，再用 `InstallToBackend` 传入实际模块实例。见[完整示例](GENERATORS_AND_LOCALIZATION.md) |
| 自定义 `recipe("latte")` | 在 `partial class` 上标记 `[EraConfig("recipe", RegistryName = "Recipes")]`，给键加 `[EraConfigKey]`。解析前调用生成的 `RegisterToCatalog`。对多文件项目，在工作台目录中完成同样的注册 |
| 枚举选项与配置引用 | 用 `[EraAllowedValues]` 描述字符串选项，用 `[EraReference("item", MapKey = true)]` 标记原料表的键。对合并后的数据运行 `workspace.CheckAsync()`。见[声明、复核和导出](GENERATORS_AND_LOCALIZATION.md#跨实体引用与配置手册) |
| 有序编号和映射 | 声明 `List<int>`、`int[]` 或 `Dictionary<string, int>`，注册生成的描述符后用 `EraCompiler.Compile` 校验范围。列表读取保留重复项和顺序，参见[配置示例](GENERATORS_AND_LOCALIZATION.md) |
| 解析继承 | `LoadConfigAsync` 执行同文件的 `extends`，跨文件使用 `EraWorkspace`。`FromConfigDecl` 仅读取调用者传入的默认项和当前声明 |
| 自定义事件 | `[EraKojoHook]` 定义拼写、规范名与上下文类型名。用 `FromAttribute` 读取参数，调用 `Hooks.InvokeAsync` 或 `InvokeHooksAsync` 时传入规范名和上下文对象 |
| 自定义演出 | 用 `[EraKojoLibrary]` 和 `[EraKojoCommand]` 标注命令。在编译目录注册后，调用实例的 `InstallToLua(rt.State)` 或 `InstallToBackend(engine.Backend)` |

若编辑器能补全 `@BGM` 而运行时报 `bgm` 为空，检查当前 VM 的函数安装步骤。`EraCommonStageCommands` 中的 `@BGM` 等声明采用 `SchemaOnly = true`。人物、字幕、节奏、声音组件则从抽象方法生成安装入口。示例宿主在 [HostBindings.cs](../example/HostBindings.cs) 用 `[EraGlobal]` 实现音效等函数。新增免括号动作、别名和本地化文本时可直接使用[生成器指南](GENERATORS_AND_LOCALIZATION.md)中的命令库写法。
