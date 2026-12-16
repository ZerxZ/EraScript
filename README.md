# EraScript (`.erc` / `.erk` / `.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#快速开始)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#项目结构)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

EraScript 是用 C# 14 和 .NET 10 编写的脚本编译器与运行时。它将角色配置、游戏逻辑和口上编译为 Lua，可嵌入独立 .NET 宿主。核心库与游戏引擎解耦，默认运行时不开放 Lua 标准库。

从[星光咖啡馆示例](example/README.md)开始，或直接查看[快速开始](#快速开始)、[生成器指南](docs/GENERATORS_AND_LOCALIZATION.md)、[VS Code 扩展](tooling/vscode-erascript/README.md)和 [AI Skills](skills/README.md)。

### 三文件独立分层

| 文件 | 用途 | 去哪里看 |
| --- | --- | --- |
| `.erc` | Xmake 风格数据配置。`chara("aria")` 开启作用域，`set_*`、`add_*` 与 `remove_*` 描述字段。按领域和角色拆分文件，`_defaults.erc` 提供目录默认值 | [角色配置](example/content/data/chara/aria.erc) · [素質定义](example/content/data/talents.erc) |
| `.ers` | 逻辑、模块、类型定义和构建脚本。可通过 `EraRuntime.CreateStandalone()` 独立运行 | [咖啡馆逻辑](example/content/scripts/cafe_logic.ers) · [构建脚本](example/content/build.ers) |
| `.erk` | 角色和界面台词。`@TEXT` 提供可直接读取的正文，`@TALK` 和 `@KOJO` 组织演出与分支 | [开店口上](example/content/kojo/aria/opening.erk) |

`EraWorkspace` 按 `.erc → .ers → .erk` 分层处理输入。内置数据包括 `game`、`chara`、`talent`、`flag`、`item`、`location`。`mod.erc` 由 [Mod 加载器](docs/MODDING_AND_SECURITY.md)单独处理。配置和口上的文件边界始终生效，启用 `StrictFileSeparation` 后，`.ers` 中混写这些声明会报 `ERA219`。

---

## 核心特性

### 1. 现代易写的融合语法（`.ers` 推导与异步宿主调用）
- **现代 C# 12–14 & 装饰器特性**：`@Attribute` 声明式钩子、主构造函数 `class`（无深层继承链）、不可变 `record` + `with { ... }`、纯编译期 `interface`、`enum`、空安全与流窄化（`?.` / `??` / `??=` / `if (x is null) return`）、倒数索引与切片（`[^1]` / `[1..4]`）。
- **Jai 语言精华**：
  - `defer` 作用域退出 LIFO 逆序清理（提前 `return expr` 自动保值，循环 `break`/`continue` 自动触发）；
  - `using expr` 无缩进作用域成员引入（重名静态报 `ERA209`）；
  - 增强 `for` 循环（`for (0..5)`、`for (0..=5)`、`for (items)` 隐式 `it` / 0-based `it_index`、`for (< items)` 逆序遍历）；
  - `#assert` 编译期断言（`ERA210`）与 `#run` 编译期求值常量折叠；
  - `#complete` 枚举穷尽校验（`ERA212`）与无隐式穿透 + 显式 `#through`（`ERA213`）；
  - `EraWorkspace` 编译工作台与 `build.ers` 元编程消息拦截（支持编译中动态 `add_build_string` 注入新源码）。
- **沉浸式可读性 + 渐进式类型推导（零类型体操护栏 `ERA223`）**：
  - **所有类型标注完全非强制**：变量、无标注函数返回值、调用点多态（`function wrap(x) { return { item: x } }`）、`record`/`class` 默认值与计算属性、对象字面量结构形状（含动态追加属性自动扩展）均可全自动推导，同时产出 `InferredTypeHint` 元数据与非阻塞属性拼写提示（`ERA214`）；
  - **聚焦游戏脚本直觉可读性**：仅保留直观容器 `T[]`、`T?`、内建 `Map<K, V>` 与具名 `enum`/`record`/`class`/`interface`；**明确禁止自定义泛型 `<T>` 体操与 `setmetatable`/`getmetatable`/`rawget`/`rawset`/`typeof`/`keyof` 等底层反射操作（`ERA223`）**，杜绝难读的“类型黑魔法”。
- **JS/TS & YueScript 精华**：`function`、`import`/`export`、解构与展开（`...rest`）、短箭头函数、`|>` 管道、链式比较（`50 <= f() < 200` 中间值只算一次）、`in`/`not in`（常量数组展开为比较表达式）、列表推导。

### 2. 支持 6 大主流 Lua 标准（`LuaTarget`）

| 目标 (`LuaTarget`) | `const` 局部变量 | `continue` 降级策略 | 特色优化 |
| :--- | :--- | :--- | :--- |
| **`Lua51`** | `local x = ...` | `repeat ... until true` + `_brk` 标志 | 零 `goto` / 零 5.2+ 语法，100% 兼容 Lua 5.1 |
| **`LuaJIT`** | `local x = ...` | 原生 `goto __era_cont_N` | 兼容 LuaJIT 2.1 |
| **`Lua52`** | `local x = ...` | 原生 `goto __era_cont_N` | `LuaCSharp` / `MoonSharp` 默认目标 |
| **`Lua53`** | `local x = ...` | 原生 `goto __era_cont_N` | 兼容 Lua 5.3 VM |
| **`Lua54`** | **`local x <const> = ...`** | 原生 `goto __era_cont_N` | 原生 Lua 5.4 `<const>` 常量槽优化（`NLua` 默认） |
| **`Luau`** | `local x = ...` | **原生 `continue`** | **原生 `+=`/`-=`/`*=`/`/=`** + **原生 `(if c then a else b)`** |

### 3. 零 Lua 标准库沙箱 + 可插拔多 Lua 虚拟机后端（`IEraLuaBackend`）

所有后端默认屏蔽 `os` / `io` / `debug` / `package` / `string` / `table` / `math`，所有基础能力通过纯 C# Opt-In 提供（UTF-8 Rune 安全的 `Str`、`Math`、可设种子确定性 `Rng`）：

| 后端包 | 底层虚拟机 | 默认标准 | 特点 |
| :--- | :--- | :--- | :--- |
| **`EraScript.Runtime`** | `LuaCSharp` 0.5.8 | Lua 5.2 | 纯 C# 零原生 DLL，AOT 友好，**原生支持脚本零 `await` 异步挂起** |
| **`EraScript.Runtime.NuLua`** | `NuLua` 0.2.0 (`Lua54` / `Luau` / 任意 `ILuaState`) | Lua 5.4 / Luau | `nuskey8/NuLua` 统一高性能原生绑定，**同时原生支持 Lua 5.4 与 Luau 且支持异步挂起** |
| **`EraScript.Runtime.NLua`** | `NLua` 1.7.9 (C Lua 5.4) | Lua 5.4 | 原生 C Lua 5.4 高性能执行，原生运行 `<const>` 语法 |
| **`EraScript.Runtime.MoonSharp`** | `MoonSharp` 2.0.0.0 | Lua 5.2 / 5.1 | 纯 C# `CoreModules.None` 裸机，经典 Unity/Godot 生态兼容 |
| **自定义后端** | 任意 Lua VM | 任意 `LuaTarget` | 实现 [`IEraLuaBackend`](src/EraScript/Runtime/IEraLuaBackend.cs) 即可接入 Laylua / KeraLua 等 |

### 4. Roslyn 零反射源生成器（`EraScript.Generators`）

在消费工程中将 `EraScript.Generators` 作为 Analyzer 引用。四个生成器分别负责宿主绑定、配置、口上和序列化。

| 声明 | 生成的能力 |
| --- | --- |
| `[EraModule]` / `[EraGlobal]` / `[EraHostType]` | 模块和全局方法的安装函数、对象表代理及编译器签名。兼容成员自动转为 `snake_case` |
| `[EraConfig]` | `ConfigDescriptor` 和 `FromConfigDecl` 驱动 Xmake 去糖、强类型集合读取、取值与引用检查、LSP 补全和[配置参考](docs/CONFIG_REFERENCE.md) |
| `[EraKojoHook]` | `HookDescriptor` 和 `FromAttribute`，统一钩子拼写、参数和上下文类型 |
| `[EraKojoLibrary]` + `[EraKojoCommand]` | 动作指令、选项元数据和节奏标签的描述符。含实现的命令库还会生成跨后端绑定 |
| `[EraSerializable]` | 自动注册的 `IEraFormatter<T>` |

编译前将生成的 `RegisterToCatalog` 应用到目标目录。执行前给当前 VM 安装函数。例如下面的类需要 `DuelMathModule.RegisterToCatalog(rt.Compiler.Catalog)` 和 `DuelMathModule.InstallToLua(rt.State)`。自定义配方、`@CUTIN`、中文别名与本地化见[完整示例](docs/GENERATORS_AND_LOCALIZATION.md)。

```csharp
using EraScript.Attributes;

[EraModule] // 自动推导模块名 "DuelMath"，所有 public 方法自动转为 snake_case！
public static partial class DuelMathModule
{
    public static int CalcDamage(int atk, int def, double mult = 1.0) => // -> DuelMath.calc_damage
        (int)Math.Max(0, (atk - def) * mult);

    // 自动去 Async 后缀 -> DuelMath.fetch_bonus，脚本侧零 await 自动挂起！
    public static async ValueTask<int> FetchBonusAsync(int baseVal, CancellationToken ct)
    {
        await Task.Delay(10, ct);
        return baseVal + 77;
    }
}
```

### 5. 原生 Lua 生态双向融合（EmmyLua / LuaLS / `.luarc.json`，零 `.d.ers`）

[语言服务](docs/LSP_AND_DEBUGGER.md)支持未保存的 Era 文件参与导入补全和跳转。修改导出时，已打开的引用方会自动更新诊断。配置动词和口上指令的补全、悬停与签名共用注册目录。自定义配置键可在声明和继承引用之间跳转、重命名。

只打开内容目录时，VS Code 扩展从最近的 [`erascript.schema.json`](docs/LSP_AND_DEBUGGER.md#12-让自定义声明出现在语言服务中) 读取宿主生成的配置类型、动词、参数和约束。没有目录文件时，可按缩进推断当前文件中的自定义块名。

打开[两章示例](example/story/first.erk)，在 `@CALL welcome` 上按 F12 进入预设，按 F2 同步修改显式导入和调用。用 `Ctrl+.` 补上缺失的导入或修正标签名。输入 `@MOVE aria ` 可从附近的 `stage-resources.json` 选择位置。见[剧本编辑指南](docs/LSP_AND_DEBUGGER.md#剧本导航与快速修复)。

工作台和语言服务直接使用 LuaLS 元数据。加载类型签名不会在运行时开启 Lua 标准库。
- **读取并自动推导 `.lua` 与 `.luarc.json`**：通过 `catalog.LoadFromLuaRc(".luarc.json")` / `ws.UseLuaRc(".luarc.json")` 自动识别 `runtime.version`（映射 `LuaTarget`）、`runtime.builtin`（按需加载 `string`/`table`/`math`/`utf8`/`coroutine`/`basic` 等 Lua 内置库签名）、`workspace.library`（自动解析 EmmyLua/LuaLS `---@meta` 注解与纯无注解 `.lua` 模块推导）与 `diagnostics.globals`；
- **反向输出 EmmyLua / LuaLS 注解**：支持在编译产物 `.lua` 中直接内联 `---@class` / `---@enum` / `---@generic` / `---@param` / `---@return`（`EmitLuaAnnotations = true`），并可一键生成标准 `meta/<name>.meta.lua`（`---@meta`）与 `.luarc.json`。

### 6. AST 驱动多格式本地化（ParaTranz / PO / CSV / TSV / Godot CSV）

直接遍历 AST 提取台词、选项与配置文本，原生支持 **ParaTranz JSON**、**GNU Gettext `.po`**、**RFC 4180 `.csv`**、**`.tsv`** 与 **Godot 4 原生 `.csv`** 往返编解码，并自动校验 `{placeholder}` 与 `[tag]` 译文一致性（`ERA302` / `ERA303`）。

在 `[EraConfig]` 属性上用 `[EraConfigField(Localized = true)]` 声明可译的字符串、列表或映射值。`Localized = false` 可排除内部名称。见[字段提取与回填](docs/GENERATORS_AND_LOCALIZATION.md#声明可翻译的配置字段)。

### 7. 按领域注册宿主能力

`[EraAllowedValues]` 声明选项，`[EraReference]` 声明跨实体引用。工作台按合并后的值检查键。运行 `ers schema chara` 查看动词，`ers schema --json` 导出内置配置与 Mod 清单目录。宿主可以[导出自定义配置](docs/GENERATORS_AND_LOCALIZATION.md#跨实体引用与配置手册)。

在程序集里用 `[EraRegistry]` 声明一个 `static partial class`。生成的 `RegisterToCatalog` 注册编译期签名，`InstallToLua` 和 `InstallToBackend` 接收宿主提供的实例。可用 `[EraRegistryGroup("Content")]` 限定范围，示例见 [CafeRegistry](example/HostBindings.cs)。[生成器指南](docs/GENERATORS_AND_LOCALIZATION.md) 还介绍了配置约束、字段别名和不可变存档。

---

## 语法速览

### 1) `.ers` — 独立带类型 Lua 超集（沉浸式可读性 + 渐进推导 + Jai）

```ers
enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }
record Reward(dp: int, title: string, rank = "A")

#assert(8_000 == 8000, "初始生命值校验")

export function calc_reward(phase: DuelPhase, title: string): Reward {
    const label = phase switch #complete {
        DuelPhase.Draw | DuelPhase.Standby => "准备阶段",
        DuelPhase.Main1 | DuelPhase.Main2  => "主要阶段",
        DuelPhase.Battle                   => "战斗阶段",
        DuelPhase.End                      => "结束阶段"
    }

    let bonus = 0
    for (1..=5) {
        if (it == 2) continue
        bonus += it * 10
    }

    return Reward(100 + bonus, title) with { rank: label == "战斗阶段" ? "S" : "A" }
}
```

### 2) `.erc` — Xmake 风格声明式角色与静态数据（零关键字冲突 + 目录自动继承）

下面这份角色配置可替换[示例中的同名文件](example/content/data/chara/aria.erc)。检查时将整个 [data 目录](example/content/data/) 纳入工作台，让编译器能找到 `barista_ace`、`bravery`、`element`、`leo` 和日程中的地点。

```erc
// data/chara/aria.erc（自动继承同目录 _defaults.erc）
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_call_name("艾莉娅")
    set_color("#60a5fa")
    set_kojo_style(cheerful)
    set_bio("星光咖啡馆的首席咖啡师，擅长焦糖拿铁与拉花。")
    add_talents(gentle, barista_ace)
    set_talent(bravery, 1)
    set_talent(element, light)
    set_favor(25)
    set_relation(leo, 45)
    set_schedule({ morning: counter, afternoon: counter, evening: terrace })
```

### 3) `.erk` — 现代 EraBasic 文本优先口上（统一 `@` 大写指令，告别 `PRINTFORMW` / `INPUT`）

问候、题词、回信正文等可与演出写在同一个 `.erk`。宿主编译成功后通过 `result.KojoTexts` 读取，显示界面时无需调用钩子。键在文件内唯一，允许 `letter.note` 这样的点分名称。详见[静态台词与演出](docs/ERASCRIPT_SPEC.md)和 [C# 取值](docs/CSHARP_INTEROP.md)。

单行写 `@TEXT reply: 在店里等你`，台词中写 `你选了「{#reply}」。`。多条短文案可共用一个 `@TEXT`，如下例的菜单和问候。输入 `{#` 可补全当前文件的键。

```erk
// kojo/aria/opening.erk
@TEXT
    greeting: 早安！靠窗的位置给你留着呢。
    menu.latte: 点一杯焦糖拿铁

@TALK(PRIORITY: 250, ONCE: true)
@KOJO morning_opening
    @TRANS "fade", { time: 1.2, bg: "starlight_counter" }
    @TITLE 第一幕 开店前的风铃
    @SHOW aria smile left
    @BGM "morning_bossa"
    风铃轻轻晃动。
    aria.smile:
        欢迎光临，{player}！[>] [ID: cafe.welcome]
        还是老样子吗？[-]靠窗的位置还空着。

    @CHOICE "latte" {#menu.latte}
        .happy: 好的，立刻为你拉花！
        @DO aria.favor += 8
    @CHOICE "special" 尝试隐藏手冲 [LOCK: aria.favor < 30, REASON: "需要好感 >= 30"]
        @DO aria.favor += 15
```

---

同一角色连续发言时，只写一次 `aria.smile:`，缩进后每行一句。默认表情可以简写为 `aria:`，临时换表情用 `.happy: 台词`。退回原缩进就结束这段发言。见[打烊剧本](example/content/kojo/aria/evening.erk)。

两人一起说一句可以写 `aria,leo.normal: 请慢用！ [AS: 咖啡馆全员]`。`@CALL serve(table_number: 3)` 可以调用写在文件后面的段落。`@CHOICE` 会过滤隐藏项并拒绝锁定项。见[早间开店](example/content/kojo/aria/opening.erk)和[玩家回看接入](docs/CSHARP_INTEROP.md)。

`@ALIAS 店长 = aria.smile` 让 `店长:` 继承默认表情。`@JUMP #menu` 跳转到当前段落的 `@LABEL menu`。句中写 `[-][@VOICE bell]` 可以在确认后播放语音。在 `@FRAGMENT serve(table_number: int)` 中用 `{table_number}` 引用参数。`@RANDOM` 下直接缩进几句台词即可等概率抽取一句，`--seed 2026` 可复现预览。详见[剧本语法](docs/ERASCRIPT_SPEC.md)和[多语言配音](docs/CSHARP_INTEROP.md)。

在[预览命令](docs/LSP_AND_DEBUGGER.md)里用 `--set` 指定条件、`--choose` 试走分支。宿主可以用 [EraDialogueCursor](src/EraScript/Kojo/Playback/EraDialogueCursor.cs) 保存步骤、跳过已读台词或定时翻页。`[-]` 和 `[PAUSE]` 始终需要明确确认。

用 `@IMPORT { counter, focus } FROM "./counter.erk"` 引入[独立片段库](example/content/kojo/aria/counter.erk)。[开场剧本](example/content/kojo/aria/opening.erk)通过 `@CALL counter(actor: "aria")` 复用演出，用 `[@SHOW leo smirk right & @ANIMATE aria nod 0.3 & @STOP_VOICE]` 同时让里奥登场、艾莉娅点头并停音。宿主可用 [EraStageTimeline](src/EraScript/Kojo/Playback/EraStageTimeline.cs) 回到上句的舞台状态，结算前调用 `Seal()` 截断历史。

`@SCENE starlight_counter fade 1.2` 切换背景。`@ANIMATE aria nod 0.3` 只播放一次动作。[离线时间线](docs/LSP_AND_DEBUGGER.md)用 `--timeline opening.html` 导出当前分支的台词、动作和等待。宿主可用[整句书签](docs/CSHARP_INTEROP.md)保存场景、角色和阅读位置，读档时直接重绘。

在段落里用 `@LET cups = 2` 声明变量，台词用 `{cups}`，条件写 `@IF cups > 0`，递减用 `@SET cups = cups - 1`。局部变量随当前块结束，编译器会检查同名声明、越界赋值和非布尔条件。见[变量和预设](docs/ERASCRIPT_SPEC.md#剧本局部变量和条件)。

要让下一章记得玩家来过几次，在用到该值的文件开头声明 `@STATE visits = 0`，进店时写 `@SET visits = visits + 1`。同一 VM 中再次声明会保留进度。用[两章试走示例](example/README.md#跨章节试走)体验快照传递和组合预设。编译器会提示无条件循环调用和跳转后无法执行的台词。

把走位和取景写在同一个 `@PRESET` 里，在不同角色发言前调用 `@CALL focus("leo", "right")`。[咖啡馆预设](example/content/kojo/aria/counter.erk)使用 `@MOVE` 和 `@CAMERA`。预览时传入 `--resources example/stage-resources.json`，可对照[资源清单](example/stage-resources.json)检查剧本与片段中的资源键。

在上述资源检查命令中追加 `--locale zh-Hans-CN --locale ja --fallback-locale en` 可逐语言检查缺项。[清单规则](docs/LSP_AND_DEBUGGER.md#静态资源检查)与运行时共用语言回退顺序。

改动原文后，用 `ers i18n status source.json ja.json` 查看覆盖率，`diff` 核对变化，`sync` 保存新表与复核报告，`check` 检查发布条件。详见[增量维护译文](docs/GENERATORS_AND_LOCALIZATION.md#增量维护译文)。

按语言合并译文用 `ers i18n resolve`。参见[日英双语示例](example/README.md#合并语言包)，演示父语言命中、后备语言补齐和原文兜底。

角色发言时用 `mei.smile:`。听者的表情和外观可以独立变化，例如 `[@FACE leo normal & @CAMERA left]` 和 `@LOOK aria apron`。[分支报告](docs/LSP_AND_DEBUGGER.md)用 `--branches branches.html` 显示条件、隐藏选项、锁定原因和随机池的本次判定。

台词末尾的 `ID` 可以在改稿时保留翻译键，并作为默认配音键。正文末尾的 `[>]` 自动继续，`[-]` 或 `[PAUSE]` 等玩家确认。原来用 `[-]` 表示短暂停顿的地方改写为 `[WAIT 0.25]`。宿主按需使用[逐段播放器](src/EraScript/Kojo/Playback/EraDialoguePlayer.cs)，每句只产生一条历史记录。见[咖啡馆接入示例](example/CafeDialogue.cs)和[语法说明](docs/ERASCRIPT_SPEC.md)。


剧本写到最后一句就结束。需要提前退场时写 `@RETURN`。两者都返回 `true`。如果宿主按首个处理成功的钩子停止调度，写 `@RETURN false` 可以继续交给下一位。舞台指令按[人物、字幕、节奏、声音](docs/ERASCRIPT_SPEC.md)分别接入，见[示例组件](example/CafeDirections.cs)。

`@BGM "morning_bossa"` 等价于 `@DO bgm("morning_bossa")`。内置舞台描述符提供指令元数据，宿主负责音频、台词、选项和角色实例。完整运行方式见[示例说明](example/README.md)。

给[整份剧本](example/story/letters.erk)打标签，在文件开头写 `@FILE_TAGS("NTR")`。给[单个段落](example/story/events.erk)打标签，在 `@KOJO` 上方写 `@TAGS("纯爱", "日常")`。宿主用 `vm.EventFilter.SetEnabled("NTR", false)` 关闭标签。运行 `dotnet run --project example -- --events -i` 可以现场切换标签，见[事件过滤规则](docs/ERASCRIPT_SPEC.md#事件标签与玩家偏好)。

[脚本](example/filters/cafe.ers)也支持 `@FILE_TAGS` 和函数上的 `@TAGS`，条件分支可以调用 `tags_enabled("纯爱")`。[配置](example/filters/cafe.erc)用 `set_file_tags("日常")` 限制整份文件，用 `set_event_tags("庆典")` 限制单个实体。给[整个 Mod](docs/MODDING_AND_SECURITY.md#按玩家偏好筛选-mod)设限时，在 `mod.erc` 里用 `set_event_tags`，或在 `mod.json` 里写 `eventTags`。运行 `dotnet run --project example -- --filters` 比较四组偏好。

## 项目结构

单文件、工作台和热重载共用[文件分析](src/EraScript/Compilation/FileAnalyzer.cs)和 [Lua 发射](src/EraScript/Compilation/FileAnalysis.cs)。`CheckAsync` 保留内存事件，禁用工作台写盘。热重载从磁盘复用 Lua 时仍执行配置校验并返回类型和翻译词条。

[热重载示例](docs/MODDING_AND_SECURITY.md)展示如何用 `RemoveFile`、`RenameFile` 和 `SetFile` 一起调整路径与引用，再通过 `ApplyChangesAsync()` 提交。配置键变化会更新直接读取注册表的脚本及其引用方。

```text
EraScript/
├── EraScript.sln
├── Directory.Build.props
├── LICENSE
├── README.md / README.en.md
├── AGENTS.md
├── docs/
│   ├── ERASCRIPT_SPEC.md                 # 完整语言、Xmake .erc、.erk、Jai 特性与编译器规范
│   ├── CSHARP_INTEROP.md                 # C# 与 .ers / .erc 双向交互指南
│   ├── BACKENDS_AND_TARGETS.md           # 6 大 Lua 标准目标与 4 大可插拔 VM 后端指南
│   ├── GENERATORS_AND_LOCALIZATION.md    # Roslyn 源生成器、Workspace 与多格式 i18n 指南
│   ├── COOKBOOK_LUA_INTEROP.md           # Lua / .luarc.json / EmmyLua 双向互操作实战
│   ├── MIGRATION_FROM_ERABASIC.md        # 传统 EraBasic 迁移至现代 .erc / .erk / .ers 指南
│   ├── MODDING_AND_SECURITY.md           # 社区 Mod 架构、四层沙箱安全与热重载规范
│   ├── LSP_AND_DEBUGGER.md               # LSP、统一格式化器、源码级 DAP 调试与 EraBundle
│   ├── REFACTORING.md                    # 重构顺序、兼容范围和验收测试
│   └── ROADMAP.md                        # 项目库演进路线图与文档总规划（v0.1 → v1.0）
├── skills/                               # 供外部 AI 编程助手与下游项目直接复用的 EraScript Skills 合集
│   ├── README.md                         # Claude Code / Codex / Cursor / Antigravity 安装指引
│   ├── erascript/                        # .ers / .erc / .erk 编写、C# 绑定、工作台与本地化 Skill
│   ├── xmake-dsl-design/                 # Xmake 风格声明式 DSL（build.ers / .erc / mod.erc）Skill
│   ├── era-game-architecture/            # 现代反绿皮 Era 游戏架构、6 块 .erc 与三形态 talent Skill
│   ├── erascript-dev/                    # 上游编译器、生成器与工具链维护 Skill
│   └── erascript-modding-and-tooling/    # 社区 Mod 沙箱、ers CLI、LSP/DAP、EraBundle 与 Lua 混用 Skill
├── .agents/skills/                       # 本仓库开发内置 Agent Skills（含编译器维护专用 erascript-dev）
├── tooling/
│   ├── vscode-erascript/                 # 官方 VS Code 插件（LSP、代码片段与 TextMate 语法）
│   └── grammars/                         # 单点真源自动生成的 CodeMirror 6 与 highlight.js 语法包
├── example/
│   ├── content/                          # 星光咖啡馆完整项目（build.ers、data/**/*.erc、scripts/*.ers、kojo/**/*.erk、lua_interop/）
│   └── mods/                             # 社区双 Mod 联动示例（mod.json 增量茶饮包 + mod.erc 依赖覆写星夜祭包）
├── src/
│   ├── EraScript/                        # 编译器核心（Lexing / Parsing / Compilation / Semantics / CodeGen / Workspace / Modding / Debugging / Packaging / Formatting / Visual）
│   ├── EraScript.Generators/             # Roslyn 零反射增量源生成器 （绑定、配置、口上及序列化，netstandard2.0）
│   ├── EraScript.Cli/                    # 独立命令行工具 `ers`（check / build / run / fmt / i18n / pack / dap）
│   ├── EraScript.Lsp/                    # 纯 C# 语言服务器与三端单源语法生成器（TextMate / CodeMirror / highlight.js）
│   ├── EraScript.Runtime/                # LuaCSharp 默认裸机运行时、CoreStd 与 Workspace/BuildDSL 模块
│   ├── EraScript.Runtime.NLua/           # 原生 C Lua 5.4 沙箱后端
│   ├── EraScript.Runtime.NuLua/          # NuLua (Lua 5.4 / Luau) 统一原生异步沙箱后端
│   ├── EraScript.Runtime.MoonSharp/      # 纯 C# MoonSharp 裸机沙箱后端
└── tests/
    ├── EraScript.Performance/            # 热重载、语言服务、剧本解析与编译缓存测量
    └── EraScript.Tests/                  # xUnit 端到端测试（编译器、Xmake DSL、协程调度、零反射序列化、VFS 与双 Mod 沙箱、DAG 热重载、ers CLI、Formatter、LSP、EraDebugger+DAP、EraBundle、跨 4 大 VM 后端）
```

---

## 快速开始

### 1. 构建与运行测试

需要 .NET 10 SDK。从仓库根执行以下命令，最后一条运行五段示例，包括双 Mod 联动。

```powershell
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
dotnet run --project src/EraScript.Cli -- check example/content/data
dotnet run --project example/EraScript.Example.csproj
```

用 `dotnet run -c Release --project tests/EraScript.Performance` 测量热重载、工作区首次索引、跨文件引用查找、配置编辑、打开文档的语义分析、大型剧本解析与编译缓存命中开销。测量范围与生成器缓存验证见[增量编辑性能](docs/REFACTORING.md#增量编辑性能)。

每个 `EraCompiler` 实例按最近使用顺序缓存成功结果。`CacheCapacity` 默认 256 条，`CacheByteCapacity` 默认按 64 MiB 估算，任一上限设为 0 即停用。详见[单文件编译缓存](docs/ERASCRIPT_SPEC.md#单文件编译缓存)。

### 2. 使用默认 `LuaCSharp` 后端（支持零 `await` 异步挂起）

```csharp
using EraScript.Runtime;

using var rt = new EraRuntime()
    .UseCoreStd(rngSeed: 12345);

var (compiled, results) = await rt.ExecuteAsync("""
    const msg = Str.sub("黑魔导女孩", 0, 3)
    return msg
    """, "hello.ers");
```

### 3. 切换任意 Lua 运行时后端（如原生 C Lua 5.4 / MoonSharp）

```csharp
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;
using EraScript.Runtime.MoonSharp;

// 原生 C Lua 5.4（自动启用 local x <const>）
using var nluaEngine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
var (_, r1) = await nluaEngine.ExecuteAsync("const x = 42; return x", "demo.ers");

// 纯 C# MoonSharp（Lua 5.2 或 Lua 5.1 模式）
using var moonEngine = new EraEngine(new MoonSharpBackend(LuaTarget.Lua51)).UseCoreStd();
var (_, r2) = await moonEngine.ExecuteAsync("const x = 42; return x", "demo.ers");
```

---

`EraRuntime` 和 `EraEngine` 共用[运行时规则](docs/REFACTORING.md#4-运行时与后端)。同优先级事件按注册顺序触发。使用工作台预编译模块时，可将 `ExecuteCompiledAsync` 返回的导出表交给 `RegisterModule`。热重载时用 `InvalidateModule` 清理旧导出，再依次安装变更模块和引用方。见[卸载与安装示例](docs/MODDING_AND_SECURITY.md#卸载与安装)。

## 文档导航

- 完整语言与编译器规范：[docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md)
- C# 与 `.ers` / `.erc` 双向交互指南：[docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md)
- 多 Lua 标准目标与 4 大 VM 后端指南：[docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md)
- Roslyn 源生成器、工作台与多格式本地化：[docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md)
- Lua / `.luarc.json` / EmmyLua 双向互操作实战：[docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md)
- 传统 EraBasic 迁移至现代 `.erc`/`.erk`/`.ers` 指南：[docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md)
- 社区 Mod 架构、四层沙箱安全与热重载规范：[docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md)
- LSP、统一格式化器、源码级 DAP 调试与 `EraBundle` 预编译：[docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md)
- [重构计划与兼容性验收](docs/REFACTORING.md)
- 项目库演进路线图与文档总规划（v0.1 → v1.0）：[docs/ROADMAP.md](docs/ROADMAP.md)
- 可分发的 AI Agent Skills 合集（供其他 AI 与下游仓库直接使用）：[skills/README.md](skills/README.md)
- 仓库开发规范：[AGENTS.md](AGENTS.md)

---

## 参考语言与致谢（Inspirations & Acknowledgments）

`EraScript` 在设计、编译器架构与运行时实践过程中汲取并致敬了以下优秀编程语言与开源项目：

### 参考编程语言
- **[C# 12–14](https://learn.microsoft.com/dotnet/csharp/)**：主构造函数 `class`、`record` + `with` 不可变表达式、`switch` 表达式与关系/属性模式、可空流窄化、`[^1]` 与 `[a..b]` 切片（`.ers` 中特性采用 `@Attribute` 装饰器写法）。
- **[Jai（Jonathan Blow）](https://jai.community/)**：`defer` 作用域 LIFO 清理、`using` 无缩进成员展开、区间/隐式 `it`/`it_index`/逆序 `<` 的 `for` 循环、`#assert` / `#run` 编译期求值、`#complete` 枚举穷尽与 `#through` 显式穿透，以及 `EraWorkspace` 编译工作台与消息拦截元编程模型。
- **[TypeScript](https://www.typescriptlang.org/) / Modern JavaScript**：`function`、`let`/`const`、`import`/`export`、解构与展开、短箭头函数与上下文类型推导。
- **[YueScript](https://yuescript.org/)**：`|>` 管道运算符、链式比较、`in`/`not in` 成员测试、列表推导、`with` 隐式目标块及面向 Lua 的优雅降级思路。
- **[Lua 5.1–5.4](https://www.lua.org/) / [LuaJIT](https://luajit.org/) / [Luau](https://luau.org/)**：多目标方言代码生成与轻量表/元表对象语义。

### 参考开源仓库与上游依赖
- **YueScriptSharp**：借鉴其可插拔多 Lua 后端契约（`IYueLuaBackend`）、优先级事件总线（`YueEventBus`）及 Roslyn 零反射源生成器架构思路。
- **ChibiRuby（极简嵌入式脚本思路）**：参考其精简内核、零标准库膨胀、完全由宿主按需 Opt-In 注入能力的设计哲学。
- **[Naninovel](https://naninovel.com/)**：参考其面向对话演出与视觉小说的零 `await` 线性剧本、表情直呼与句内节奏标签体验。
- **[Lua-CSharp](https://github.com/nuskey8/Lua-CSharp) & [NuLua](https://github.com/nuskey8/NuLua)**（`nuskey8`）：分别提供零原生 DLL、AOT 友好的纯 C# Lua 5.2 运行时，以及统一支持原生 Lua 5.4 与 Luau 的高性能异步后端。
- **[NLua](https://github.com/NLua/NLua) & [KeraLua](https://github.com/NLua/KeraLua)**：提供原生 C Lua 5.4 高性能后端支持。
- **[MoonSharp](https://github.com/moonsharp-devs/moonsharp)**：提供纯 C# `CoreModules.None` 裸机沙箱后端支持。
- **[Pidgin](https://github.com/benjamin-hodgson/Pidgin)**：提供高性能、零回溯失控风险的 .NET Parser Combinators 解析基础设施。
- **[ParaTranz](https://paratranz.cn/) / [GNU Gettext](https://www.gnu.org/software/gettext/) / [Godot Engine Localization](https://docs.godotengine.org/)**：本地化词条模型与 `.json` / `.po` / `.csv` / `.tsv` 多格式兼容标准。

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源许可。
