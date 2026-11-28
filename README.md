# EraScript (`.ers`)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#快速开始)
[![C# 14](https://img.shields.io/badge/C%23-14-239120)](#项目结构)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

[简体中文](README.md) | [English](README.en.md)

**EraScript（`.ers`）** 是一门使用纯 C# 14 / .NET 10 构建、面向 **Era / 视觉小说 / 卡牌 RPG 游戏与 Mod 生态** 的现代静态检查脚本语言。  
它融合了 **C# 12–14**、**Jai**、**TypeScript/JS** 与 **YueScript** 的语法精华，编译为**零 Lua 内置库依赖**的标准 Lua 代码，原生支持 **6 大主流 Lua 目标**、**可插拔多 Lua 虚拟机后端**、**Roslyn 零反射源生成器** 以及 **AST 驱动多格式本地化（ParaTranz / PO / CSV / TSV / Godot CSV）**。

---

## 核心特性

### 1. 现代易写的融合语法（无缩进敏感坑、无 `await` 噪音）
- **现代 C# 12–14**：`[Attribute]` 声明式钩子、主构造函数 `class`（无深层继承链）、不可变 `record` + `with { ... }`、纯编译期 `interface`、`enum`、空安全与流窄化（`?.` / `??` / `??=` / `if (x is null) return`）、倒数索引与切片（`[^1]` / `[1..4]`）。
- **Jai 语言精华**：
  - `defer` 作用域退出 LIFO 逆序清理（提前 `return expr` 自动保值，循环 `break`/`continue` 自动触发）；
  - `using expr` 无缩进作用域成员引入（重名静态报 `ERA209`）；
  - 增强 `for` 循环（`for (0..5)`、`for (0..=5)`、`for (items)` 隐式 `it` / 0-based `it_index`、`for (< items)` 逆序遍历）；
  - `#assert` 编译期断言（`ERA210`）与 `#run` 编译期求值常量折叠；
  - `#complete` 枚举穷尽校验（`ERA212`）与无隐式穿透 + 显式 `#through`（`ERA213`）；
  - `EraWorkspace` 编译工作台与 `build.ers` 元编程消息拦截（支持编译中动态 `add_build_string` 注入新源码）。
- **渐进式类型推导 + 一等公民泛型（动态语言书写自由 + 静态语言精准提示）**：
  - **所有类型标注完全非强制**：变量、无标注函数返回值、调用点多态（`function wrap(x) { return { item: x } }`）、`record`/`class` 默认值与计算属性、对象字面量结构形状（含动态追加属性自动扩展）均可全自动推导，同时产出 `InferredTypeHint` 元数据与非阻塞属性拼写提示（`ERA214`）；
  - **一等公民泛型（零运行时开销擦除）**：支持泛型函数 `first<T>(items: T[]): T?`、泛型 `record Pair<A, B>`、泛型 `class Stack<T>` / 泛型方法 / 泛型 `interface`、泛型约束 `<T: INamed>`（`ERA216`）、高阶函数类型 `(x: T) => R` 与内建 `Map<K, V>`，支持显式 `<T>` 与省略 `<T>` 自动合一推导。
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
| **`EraScript.Runtime.NLua`** | `NLua` 1.7.9 (C Lua 5.4) | Lua 5.4 | 原生 C Lua 5.4 高性能执行，原生运行 `<const>` 语法 |
| **`EraScript.Runtime.MoonSharp`** | `MoonSharp` 2.0.0.0 | Lua 5.2 / 5.1 | 纯 C# `CoreModules.None` 裸机，经典 Unity/Godot 生态兼容 |
| **自定义后端** | 任意 Lua VM | 任意 `LuaTarget` | 实现 [`IEraLuaBackend`](src/EraScript/Runtime/IEraLuaBackend.cs) 即可接入 Laylua / KeraLua / Luau 等 |

### 4. Roslyn 零反射源生成器（`EraScript.Generators`）

只需在 C# 类上贴一个 `[EraModule]` / `[EraGlobal]` / `[EraHostType]`，源生成器会自动扫描全部 `public` 成员并将 C# PascalCase（含 `Async` 后缀）直接转为 `.ers` 的 `snake_case`，同时生成零反射 `InstallToLua`、`RegisterToCatalog` 与 `ToLuaTable`（需要排除或改名时用 `[EraIgnore]` / `[EraName]`）：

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

### 5. AST 驱动多格式本地化（ParaTranz / PO / CSV / TSV / Godot CSV）

直接遍历 AST 提取台词、选项与配置文本，原生支持 **ParaTranz JSON**、**GNU Gettext `.po`**、**RFC 4180 `.csv`**、**`.tsv`** 与 **Godot 4 原生 `.csv`** 往返编解码，并自动校验 `{placeholder}` 与 `[tag]` 译文一致性（`ERA302` / `ERA303`）。

---

## 语法速览

```ers
enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }
record Reward(dp: int, rank: string = "A")

#assert(8_000 == 8000, "初始生命值校验")

[Talk(priority: 250, once: true)]
function battle_intro(dmg: Chara, phase: DuelPhase): Reward {
    using dmg
    camera_zoom(1.3)
    defer camera_zoom(1.0) // 无论从哪条路径返回，离开作用域自动恢复镜头

    const phaseText = phase switch #complete {
        DuelPhase.Draw | DuelPhase.Standby => "准备阶段",
        DuelPhase.Main1 | DuelPhase.Main2 => "主要阶段",
        DuelPhase.Battle => "战斗阶段",
        DuelPhase.End => "结束阶段"
    }

    smile("现在是 {phase}，交给我吧！", { phase: phaseText })
    favor += 15

    let bonus = 0
    for (1..=5) {
        if (it == 2) continue
        bonus += it * 10
    }

    return Reward(100 + bonus) with { rank: "S" }
}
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
│   ├── ERASCRIPT_SPEC.md                 # 完整语言、Jai 特性与编译器规范
│   ├── CSHARP_INTEROP.md                 # C# 与 .ers 双向交互指南
│   ├── BACKENDS_AND_TARGETS.md           # 多 Lua 标准目标与可插拔 VM 后端指南
│   ├── GENERATORS_AND_LOCALIZATION.md    # Roslyn 源生成器、Workspace 与多格式 i18n 指南
│   └── ROADMAP.md                        # 项目库演进路线图（v0.1 → v1.0）
├── .agents/skills/
│   ├── erascript/                        # .ers 脚本编写与 C# 宿主集成 Agent Skill
│   └── erascript-dev/                    # EraScript 编译器与多后端维护 Agent Skill
├── src/
│   ├── EraScript/                        # 编译器核心、AST、类型检查、Comptime、Workspace、多格式本地化、IEraLuaBackend
│   ├── EraScript.Generators/             # Roslyn 零反射增量源生成器 (netstandard2.0)
│   ├── EraScript.Runtime/                # LuaCSharp 默认裸机运行时、CoreStd 与 Workspace 模块
│   ├── EraScript.Runtime.NLua/           # 原生 C Lua 5.4 沙箱后端
│   └── EraScript.Runtime.MoonSharp/      # 纯 C# MoonSharp 裸机沙箱后端
└── tests/
    └── EraScript.Tests/                  # 40 项 xUnit 端到端、泛型推导与跨 VM 一致性测试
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

---

## 文档导航

- 完整语言与编译器规范：[docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md)
- C# 与 `.ers` 双向交互指南：[docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md)
- 多 Lua 标准目标与多 VM 后端指南：[docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md)
- Roslyn 源生成器、工作台与多格式本地化：[docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md)
- 项目库演进路线图（v0.1 → v1.0）：[docs/ROADMAP.md](docs/ROADMAP.md)
- AI Agent Skills：[.agents/skills/erascript/SKILL.md](.agents/skills/erascript/SKILL.md) / [.agents/skills/erascript-dev/SKILL.md](.agents/skills/erascript-dev/SKILL.md)
- 仓库开发规范：[AGENTS.md](AGENTS.md)

---

## 参考语言与致谢（Inspirations & Acknowledgments）

`EraScript` 在设计、编译器架构与运行时实践过程中汲取并致敬了以下优秀编程语言与开源项目：

### 参考编程语言
- **[C# 12–14](https://learn.microsoft.com/dotnet/csharp/)**：`[Attribute]` 声明式特性、主构造函数 `class`、`record` + `with` 不可变表达式、`switch` 表达式与关系/属性模式、可空流窄化、`[^1]` 与 `[a..b]` 切片。
- **[Jai（Jonathan Blow）](https://jai.community/)**：`defer` 作用域 LIFO 清理、`using` 无缩进成员展开、区间/隐式 `it`/`it_index`/逆序 `<` 的 `for` 循环、`#assert` / `#run` 编译期求值、`#complete` 枚举穷尽与 `#through` 显式穿透，以及 `EraWorkspace` 编译工作台与消息拦截元编程模型。
- **[TypeScript](https://www.typescriptlang.org/) / Modern JavaScript**：`function`、`let`/`const`、`import`/`export`、解构与展开、短箭头函数与上下文类型推导。
- **[YueScript](https://yuescript.org/)**：`|>` 管道运算符、链式比较、`in`/`not in` 成员测试、列表推导、`with` 隐式目标块及面向 Lua 的优雅降级思路。
- **[Lua 5.1–5.4](https://www.lua.org/) / [LuaJIT](https://luajit.org/) / [Luau](https://luau.org/)**：多目标方言代码生成与轻量表/元表对象语义。

### 参考开源仓库与上游依赖
- **YueScriptSharp**：借鉴其可插拔多 Lua 后端契约（`IYueLuaBackend`）、优先级事件总线（`YueEventBus`）及 Roslyn 零反射源生成器架构思路。
- **[ChibiRuby](https://github.com/ruby/ruby)（极简嵌入式脚本思路）**：参考其精简内核、零标准库膨胀、完全由宿主按需 Opt-In 注入能力的设计哲学。
- **[Naninovel](https://naninovel.com/)**：参考其面向对话演出与视觉小说的零 `await` 线性剧本、表情直呼与句内节奏标签体验。
- **[Lua-CSharp](https://github.com/nuskey8/Lua-CSharp)**（`nuskey8/Lua-CSharp`）：提供零原生 DLL、AOT 友好且原生支持 `async ValueTask` 挂起的纯 C# Lua 5.2 运行时。
- **[NLua](https://github.com/NLua/NLua) & [KeraLua](https://github.com/NLua/KeraLua)**：提供原生 C Lua 5.4 高性能后端支持。
- **[MoonSharp](https://github.com/moonsharp-devs/moonsharp)**：提供纯 C# `CoreModules.None` 裸机沙箱后端支持。
- **[Pidgin](https://github.com/benjamin-hodgson/Pidgin)**：提供高性能、零回溯失控风险的 .NET Parser Combinators 解析基础设施。
- **[ParaTranz](https://paratranz.cn/) / [GNU Gettext](https://www.gnu.org/software/gettext/) / [Godot Engine Localization](https://docs.godotengine.org/)**：本地化词条模型与 `.json` / `.po` / `.csv` / `.tsv` 多格式兼容标准。

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源许可。
