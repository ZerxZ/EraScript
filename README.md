# EraScript (`.erc` / `.erk` / `.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#快速开始)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#项目结构)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

**EraScript（`.ers` / `.erc` / `.erk`）** 是一门使用纯 C# 14 / .NET 10 构建、面向沉浸式游戏脚本开发的 **现代 EraBasic 语言（Modern EraBasic）**：
- **`.ers`（EraScript）— 可独立使用的带类型 Lua 超集（聚焦可读性，零类型体操）**：彻底取代传统 EraBasic 臃肿的 `.ERB` 系统/逻辑脚本；支持 `EraRuntime.CreateStandalone()` 零业务耦合独立运行，提供渐进式自动类型推导、直观的 `enum`/`record`/`class`/`interface`/`T[]`/`T?`/`Map<K, V>`/`Result<T, E>`（明确禁止自定义 `<T>` 泛型体操与底层元表反射操作 `ERA223`）、Jai 特性、**6 大主流 Lua 目标**、**4 大可插拔零内置库 Lua 虚拟机后端（含 `NuLua` Lua 5.4 / Luau）**与 **Roslyn 零反射源生成器**；
- **`.erc`（Era Character / Data）— 纯 Xmake 风格声明式角色与静态数据 DSL**：彻底取代传统 EraBasic 散落且魔法数字遍地的 `Chara*.csv` / `Talent.csv` / `Base.csv` / `Flag.csv` / `Item.csv` / `GameBase.csv`（约定存放于 `data/` 目录；已彻底废除旧式关键字+花括号配置块，统一为无词法关键字冲突的 `chara("aria")` + `set_*`/`add_*`/`remove_*`/`extends(...)` 函数调用风格 DSL）；
- **`.erk`（Era Kojo）— 现代 EraBasic 文本优先口上**：彻底取代传统 `KOJO_*.ERB` 中满屏 `PRINTFORMW` / `PRINTBUTTON` / `INPUT` 的旧写法，统一采用 **`@` 前缀 + 全大写英文口上指令**（`@TALK(...)` / `@EVENT(...)` / `@KOJO 段落` / `@IMPORT` / `@IF` / `@ELSEIF` / `@ELSE` / `@CHOICE` / `@DO` / `@RETURN`）清晰分隔指令与任意语种台词（`角色.表情: 台词` / `.表情: 台词`），编译为标准 EraScript AST，共享静态类型校验、多格式本地化（ParaTranz / PO / CSV / TSV / Godot CSV）与多后端运行时。

### 三文件独立分层（现代 EraBasic 架构）

| 后缀 | 定位 | 替代传统 EraBasic | 核心写法与编译期保障 |
| :--- | :--- | :--- | :--- |
| **`.ers`** | **EraScript**（独立带类型 Lua 超集） | 系统/逻辑 `.ERB` | 通用逻辑、直观的 `enum`/`record`/`class`/`interface`、`build.ers` 元编程；支持 `EraRuntime.CreateStandalone()` 独立运行；**禁止自定义泛型 `<T>` 与底层元表/类型反射操作（`ERA223`）**；原生 Lua 写法（`local`/`then...end`/`for ... do ... end`/`repeat...until`/`obj:m()` 等）合法可运行但**不推荐**（产出非阻塞 `ERA401` Info 提示）；可选 `StrictFileSeparation` 报 `ERA219` |
| **`.erc`** | **Era Character / Data**（Xmake 风格静态数据 DSL） | `Chara*.csv` / `Talent.csv` / `Flag.csv` / `Item.csv` 等 | 纯 Xmake 函数调用式声明语法（无花括号配置块、**词法层零 `.erc` 专属关键字**）：6 种内置块 `game` / `chara` / `talent`（`bool`/`graded`/`enum` 三形态校验 `ERA222`）/ `item` / `location` / `flag`（自动同步至 `FlagBag` 供 `world.flags.<key>` 类型检查）+ 社区清单 `mod.erc` + 宿主自定义扩展块；支持目录级 `_defaults.erc`/`defaults.erc` 自动继承、按实体类型限定 `defaults("chara")`、`no_auto_defaults()`、`extends("base_key")` 及工作区级重复键/ID（`ERA228`）与断链引用校验（`ERA229`）；禁止运行期脚本逻辑（`ERA217`） |
| **`.erk`** | **Era Kojo**（现代文本优先口上） | `KOJO_*.ERB`（`PRINTFORM` / `PRINTBUTTON` / `INPUT`） | `//` 与 `/* */` 注释、`@TALK(...)`/`@EVENT(...)` + `@KOJO 段落名`、纯文本旁白（`>` 转义）、`角色.表情: 台词` / `.表情: 台词`、`${expr}` 插值、`@IF`/`@ELSEIF`/`@ELSE`、`@MATCH`/`@CASE`、`@RANDOM`（`[WEIGHT: n]`）、`@WHILE`/`@BREAK`/`@CONTINUE`、`@CALL`/`@JUMP`、`@CHOICE`（重复 ID `ERA228` 与元数据校验）、`@DO`、`@RETURN`、`@IMPORT`；禁止配置块（`ERA218`）；按 `kojo/<chara_key>/*.erk` 自动绑定强类型 `self` 与角色专属表情白名单 |

---

## 核心特性

### 1. 现代易写的融合语法（无缩进敏感坑、无 `await` 噪音）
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
- **JS/TS & YueScript 精华**：`function`、`import`/`export`、解构与展开（`...rest`）、短箭头函数、`|>` 管道、链式比较（`50 <= f() < 200` 中间值只算一次）、`in`/`not in`（常量数组零分配静态展开）、列表推导。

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

只需在 C# `partial class` / `partial record` 上贴一个 `[EraModule]` / `[EraGlobal]` / `[EraHostType]` / `[EraSerializable]` / `[EraConfig]` / `[EraKojoHook]` / `[EraKojoLibrary]`：
- **宿主 API 与对象绑定（`[EraModule]` / `[EraGlobal]` / `[EraHostType]`）**：自动扫描全部 `public` 成员并将 C# PascalCase（含 `Async` 后缀）直接转为 `.ers` 的 `snake_case`，同时生成零反射跨后端 `InstallToBackend(IEraLuaBackend)` / `ToBackendTable(IEraLuaBackend)`、`LuaCSharp` 专用 `InstallToLua` / `ToLuaTable`（含属性双向实时写回元表代理）与 `RegisterToCatalog`（需要排除或改名时用 `[EraIgnore]` / `[EraName]`）；
- **`.erc` / `.erk` 语言扩展与存档单点真源（`[EraConfig]` / `[EraKojoHook]` / `[EraKojoLibrary]` / `[EraSerializable]`）**：`[EraConfig]` 生成 `.erc` 表驱动去糖规则、强类型全局 Schema、`FromConfigDecl` 与 LSP 动词元数据；`[EraKojoHook]` 与 `[EraKojoLibrary]`（含 `[EraKojoCommand]` / `[EraKojoMetaKey]` / `[EraKojoPacingTag]`）统一驱动 `.erk` 钩子归一化、`FromAttribute`、`@BGM`/`@CUTIN` 演出指令去糖、跨后端运行时安装、可视化编解码、格式化器、三端高亮与 LSP；`[EraSerializable]` 生成 NativeAOT 友好的双向 `IEraFormatter<T>`：

```csharp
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

EraScript 不发明另一套专有声明文件，而是直接原生打通标准 Lua 生态：
- **读取并自动推导 `.lua` 与 `.luarc.json`**：通过 `catalog.LoadFromLuaRc(".luarc.json")` / `ws.UseLuaRc(".luarc.json")` 自动识别 `runtime.version`（映射 `LuaTarget`）、`runtime.builtin`（按需加载 `string`/`table`/`math`/`utf8`/`coroutine`/`basic` 等 Lua 内置库签名）、`workspace.library`（自动解析 EmmyLua/LuaLS `---@meta` 注解与纯无注解 `.lua` 模块推导）与 `diagnostics.globals`；
- **反向输出 EmmyLua / LuaLS 注解**：支持在编译产物 `.lua` 中直接内联 `---@class` / `---@enum` / `---@generic` / `---@param` / `---@return`（`EmitLuaAnnotations = true`），并可一键生成标准 `meta/<name>.meta.lua`（`---@meta`）与 `.luarc.json`。

### 6. AST 驱动多格式本地化（ParaTranz / PO / CSV / TSV / Godot CSV）

直接遍历 AST 提取台词、选项与配置文本，原生支持 **ParaTranz JSON**、**GNU Gettext `.po`**、**RFC 4180 `.csv`**、**`.tsv`** 与 **Godot 4 原生 `.csv`** 往返编解码，并自动校验 `{placeholder}` 与 `[tag]` 译文一致性（`ERA302` / `ERA303`）。

### 7. EraScript Studio 可视化口上/角色编辑器（React 19 + HeroUI v3 + Tailwind v4）

内置零引擎耦合的本地 Web 可视化工作台 `EraScript.Studio`，底层依托纯 C# 双向 Visual IR（`src/EraScript/Visual/`），始终保持 `.erk` / `.erc` 纯文本唯一真源：
- **WebGAL 风格积木块编辑器 ↔ 源码无损同步**：可视化编辑旁白、角色/表情台词、`DO` 动作预设、`IF/ELSEIF/ELSE` 分支与 `CHOICE` 选项；
- **SVG 交互式分支流程图**：点击任意节点即时同步右侧舞台帧；
- **`.erc` 角色与素質可视化表单**：基于 `data/**/*.erc` 实时元数据一键切换 `talents` / `add_talents` 芯片并无损往返生成 Xmake DSL 源码；
- **右侧实时舞台预览、在线试玩与检查器**：支持 Studio S3 真实 VM 在线试玩（Playtest）、多格式本地化对照与分支覆盖率面板，同步展示编译器诊断、Lua 5.4 输出与动作轨。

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

```erc
// data/chara/aria.erc（自动继承同目录 _defaults.erc）
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_call_name("艾莉娅")
    set_color("#60a5fa")
    set_kojo_style(cheerful)
    set_bio("星光咖啡馆的首席咖啡师，擅长焦糖拿铁与拉花。")
    add_talents(gentle, barista_ace, night_owl)
    set_talent(bravery, 1)
    set_talent(element, light)
    set_favor(25)
    set_relation(leo, 45)
    set_schedule({ morning: counter, afternoon: counter, evening: terrace })
```

### 3) `.erk` — 现代 EraBasic 文本优先口上（统一 `@` 大写指令，告别 `PRINTFORMW` / `INPUT`）

```erk
// kojo/alice/daily_talk.erk
@TALK(PRIORITY: 250, ONCE: true)
@KOJO first_meet
    @DO trans("fade", { time: 1.5, bg: "night_street", clear_chars: true })
    @DO bgm("night_theme")

    夜色降临，街道外下起了细雨。
    alice.surprised: 咦？[-]你这么晚还在这里吗？
    rival.smirk：哼，[shake]别浪费时间了。
    .smile: 别在意他，我们一起行动吧！[>]

    @IF alice.talents.lover
        .blush: 有你在身边，我一点都不怕，{player}！

    @CHOICE "solo" 独自迎战
        alice.excited: 交给你了！
        @DO world.dp += 100
    @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
        alice.happy: 让我们并肩作战吧！
        @DO alice.favor += 15

    @RETURN true
```

---

## 项目结构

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
│   ├── STUDIO_AND_VISUAL_EDITOR.md       # EraScript Studio 可视化编辑器与在线试玩架构
│   ├── COOKBOOK_LUA_INTEROP.md           # Lua / .luarc.json / EmmyLua 双向互操作实战
│   ├── MIGRATION_FROM_ERABASIC.md        # 传统 EraBasic 迁移至现代 .erc / .erk / .ers 指南
│   ├── MODDING_AND_SECURITY.md           # 社区 Mod 架构、四层沙箱安全与热重载规范
│   ├── LSP_AND_DEBUGGER.md               # LSP、统一格式化器、源码级 DAP 调试与 EraBundle
│   └── ROADMAP.md                        # 项目库演进路线图与文档总规划（v0.1 → v1.0）
├── skills/                               # 供外部 AI 编程助手与下游项目直接复用的 EraScript Skills 合集
│   ├── README.md                         # Claude Code / Codex / Cursor / Antigravity 安装指引
│   ├── erascript/                        # .ers / .erc / .erk 编写、C# 绑定、工作台与本地化 Skill
│   ├── xmake-dsl-design/                 # Xmake 风格声明式 DSL（build.ers / .erc / mod.erc）Skill
│   ├── era-game-architecture/            # 现代反绿皮 Era 游戏架构、6 块 .erc 与三形态 talent Skill
│   └── erascript-modding-and-tooling/    # 社区 Mod 沙箱、ers CLI、LSP/DAP、EraBundle 与 Lua 混用 Skill
├── .agents/skills/                       # 本仓库开发内置 Agent Skills（含编译器维护专用 erascript-dev）
├── tooling/
│   ├── vscode-erascript/                 # 官方 VS Code 插件（LSP + DAP 调试 + 单点真源 TextMate 语法）
│   └── grammars/                         # 单点真源自动生成的 CodeMirror 6 与 highlight.js 语法包
├── example/
│   ├── content/                          # 星光咖啡馆完整项目（build.ers、data/**/*.erc、scripts/*.ers、kojo/**/*.erk、lua_interop/）
│   └── mods/                             # 社区双 Mod 联动示例（mod.json 增量茶饮包 + mod.erc 依赖覆写星夜祭包）
├── src/
│   ├── EraScript/                        # 编译器核心（Lexing / Parsing / Semantics / CodeGen / Workspace / Modding / Debugging / Bundling / Formatting / Visual）
│   ├── EraScript.Generators/             # Roslyn 零反射增量源生成器 ([EraModule]/[EraHostType]/[EraSerializable], netstandard2.0)
│   ├── EraScript.Cli/                    # 独立命令行工具 `ers`（new / check / build / run / fmt / i18n / pack / studio / dap）
│   ├── EraScript.Lsp/                    # 纯 C# 语言服务器与三端单源语法生成器（TextMate / CodeMirror / highlight.js）
│   ├── EraScript.Runtime/                # LuaCSharp 默认裸机运行时、CoreStd 与 Workspace/BuildDSL 模块
│   ├── EraScript.Runtime.NLua/           # 原生 C Lua 5.4 沙箱后端
│   ├── EraScript.Runtime.NuLua/          # NuLua (Lua 5.4 / Luau) 统一原生异步沙箱后端
│   ├── EraScript.Runtime.MoonSharp/      # 纯 C# MoonSharp 裸机沙箱后端
│   └── EraScript.Studio/                 # ASP.NET Core 10 + React 19 + HeroUI v3 可视化编辑器宿主
└── tests/
    └── EraScript.Tests/                  # 152+ 项 xUnit 端到端测试（编译器、Xmake DSL、协程调度、零反射序列化、VFS 与双 Mod 沙箱、DAG 热重载、ers CLI、Formatter、LSP、EraDebugger+DAP、EraBundle、Studio S3、跨 4 大 VM 后端）
```

---

## 快速开始

### 1. 构建与运行测试

```powershell
dotnet build EraScript.sln
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj
```

### 2. 使用默认 `LuaCSharp` 后端（支持零 `await` 异步挂起）

```csharp
using EraScript.Runtime;

using var rt = new EraRuntime()
    .UseCoreStd(rngSeed: 12345)
    .UseWorkspace();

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

### 4. 启动可视化编辑器 `EraScript.Studio`

```powershell
dotnet run --project src/EraScript.Studio/EraScript.Studio.csproj -- example/content
# 打开浏览器访问 http://127.0.0.1:5270
```

---

## 文档导航

- 完整语言与编译器规范：[docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md)
- C# 与 `.ers` / `.erc` 双向交互指南：[docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md)
- 多 Lua 标准目标与 4 大 VM 后端指南：[docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md)
- Roslyn 源生成器、工作台与多格式本地化：[docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md)
- 可视化编辑器与舞台预览（`EraScript.Studio`）：[docs/STUDIO_AND_VISUAL_EDITOR.md](docs/STUDIO_AND_VISUAL_EDITOR.md)
- Lua / `.luarc.json` / EmmyLua 双向互操作实战：[docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md)
- 传统 EraBasic 迁移至现代 `.erc`/`.erk`/`.ers` 指南：[docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md)
- 社区 Mod 架构、四层沙箱安全与热重载规范：[docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md)
- LSP、统一格式化器、源码级 DAP 调试与 `EraBundle` 预编译：[docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md)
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
- **[ChibiRuby](https://github.com/ruby/ruby)（极简嵌入式脚本思路）**：参考其精简内核、零标准库膨胀、完全由宿主按需 Opt-In 注入能力的设计哲学。
- **[Naninovel](https://naninovel.com/)**：参考其面向对话演出与视觉小说的零 `await` 线性剧本、表情直呼与句内节奏标签体验。
- **[Lua-CSharp](https://github.com/nuskey8/Lua-CSharp) & [NuLua](https://github.com/nuskey8/NuLua)**（`nuskey8`）：分别提供零原生 DLL、AOT 友好的纯 C# Lua 5.2 运行时，以及统一支持原生 Lua 5.4 与 Luau 的高性能异步后端。
- **[NLua](https://github.com/NLua/NLua) & [KeraLua](https://github.com/NLua/KeraLua)**：提供原生 C Lua 5.4 高性能后端支持。
- **[MoonSharp](https://github.com/moonsharp-devs/moonsharp)**：提供纯 C# `CoreModules.None` 裸机沙箱后端支持。
- **[Pidgin](https://github.com/benjamin-hodgson/Pidgin)**：提供高性能、零回溯失控风险的 .NET Parser Combinators 解析基础设施。
- **[ParaTranz](https://paratranz.cn/) / [GNU Gettext](https://www.gnu.org/software/gettext/) / [Godot Engine Localization](https://docs.godotengine.org/)**：本地化词条模型与 `.json` / `.po` / `.csv` / `.tsv` 多格式兼容标准。
- **[WebGAL](https://github.com/OpenWebGAL/WebGAL) / [WebGAL Terre](https://github.com/OpenWebGAL/WebGAL_Terre) / [Konado](https://github.com/godothub/konado) / [VoidNovelEngine](https://github.com/VoidmatrixHeathcliff/VoidNovelEngine) / [Godot Dialogue Manager](https://github.com/nathanhoad/godot_dialogue_manager) / [YukimiScript](https://github.com/Strrationalism/YukimiScript)**：为 `EraScript.Studio` 的积木块编辑、分支流程图与实时舞台预览提供了重要交互启发。
- **[HeroUI v3](https://heroui.com/) & [Tailwind CSS v4](https://tailwindcss.com/)**：为 `EraScript.Studio` 提供现代语义化 React 组件与主题设计系统。

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源许可。
