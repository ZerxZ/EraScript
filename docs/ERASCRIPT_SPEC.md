# EraScript 语言与编译器规范（现代 C#/TS + Jai + YueScript → 多标准零内置库 Lua）

> **核心定位**：`EraScript`（`.ers` / `.erc` / `.erk`）是一门独立、引擎无关、使用 **纯 C# 14 / .NET 10** 构建的 **现代 EraBasic 语言（Modern EraBasic）**：
> - **`.ers`**：可完全独立使用的**现代带类型 Lua 超集**（类比 TypeScript 之于 JS，融合现代 C# 12–14、Jai 与 TS 表达力，支持渐进类型推导、内建 `Map<K, V>` 与 `Result<T, E>`，并由 `ERA223` 禁止自定义泛型体操）；
> - **`.erc`**：替代传统 EraBasic `*.csv` 的纯 **Xmake 风格声明式角色与静态数据 DSL**（零词法关键字冲突，已彻底废除旧式花括号配置块）；
> - **`.erk`**：替代传统 `KOJO_*.ERB`（`PRINTFORM`/`INPUT`）的原创文本优先口上语法；
> 统一提供编译期求值（`#assert`/`#run`）、`EraWorkspace` 编译工作台、Roslyn 零反射源生成器、AST 级多格式本地化（ParaTranz JSON / `.po` / `.csv` / `.tsv` / Godot CSV），编译输出至 **Lua 5.1 / LuaJIT / Lua 5.2 / Lua 5.3 / Lua 5.4 / Luau** 并运行在 **LuaCSharp / NuLua / NLua / MoonSharp** 四大可插拔零内置库沙箱虚拟机之上。

---

## 1. 设计目标与工程红线

### 1.1 五大核心目标
1. **零妥协的现代 C#/JS/TS + Jai 手感**：花括号 `{ }`、`.` 点号调用、`let`/`const`/`function`、`@Attribute` 装饰器特性、`enum`/`#complete`/`#through`、`defer`/`using`、增强 `for`、`+=`、`?.`、`??`，彻底消灭缩进报错与样板噪音。
2. **实用类型推导与静态校验**：95% 场景无需手写类型标注，编译器自动推导类型；结合 Roslyn 源生成的 `HostTypeCatalog`，编译期直接抓出拼错的属性名、角色表情名、素質名、枚举遗漏与空引用风险。
3. **零 `await` 线性演出 + 可插拔多 Lua VM**：默认搭载纯 C# `LuaCSharp` 裸机（原生 `async ValueTask` 挂起），同时通过 `IEraLuaBackend` 原生兼容 `NLua (C Lua 5.4)`、`MoonSharp` 等多种运行时，且全部强制零 Lua 内置标准库沙箱。
4. **AST 原生驱动多格式本地化**：直接从 AST 精准提取台词、选项与配置文本为 ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot CSV，并自动校验 `{placeholder}` 与 `[tag]` 完整性。
5. **纯 C# 14 实现，单点真源**：借助 `Pidgin` 解析组合子与 `EraScript.Generators` Roslyn 增量源生成器，零外部 Node.js / C++ 编译器依赖，毫秒级增量编译与热重载。

### 1.2 编译器边界红线（防演变成造半年通用语言的坑）
- **纳入语言核心**：基础标量/集合/可空/`Result<T, E>` 类型、双向局部类型推导、`function` 与短箭头、装饰器风格 `@Attribute` 声明特性、**轻量无深继承 `class`（主构造函数、`partial class`、`public`/`private`/`readonly`、`static`、`get`/`set`）+ 不可变 `record` + 纯编译期 `interface`**、控制流、纯 Xmake 声明式 `.erc` 数据块（`game`/`chara`/`talent`/`flag`/`item`/`location`）、演出直呼与句内标签。
- **严禁塞入语言核心**：多层 `extends` 类继承链（`virtual`/`override`/`abstract`/`protected`/`super`）、复杂用户泛型体操、宏与元编程、运算符重载、底层 IO/线程原语；**不向脚本暴露 Lua 内置标准库**（`os`/`io`/`string`/`table`/`math`/`debug`/`package` 等），所有标准库与重度算法统一由 C# (.NET 10) 按 Opt-In 导出，保持零 Lua 怪癖与绝对沙箱安全。

---

## 2. 语法全景预览

### 2.1 三文件独立分层（`.erc` 角色/配置 · `.erk` 口上 · `.ers` 通用脚本）

EraScript 原生按职责将源码拆分为三种独立文件，并由编译器与 `EraWorkspace` 静态保障边界：

| 文件后缀 | `EraFileKind` | 适用内容 | 编译期边界与自动能力 |
| :--- | :--- | :--- | :--- |
| **`.erc`** | `Config` | 6 种核心配置块 `game` / `chara` / `talent` / `flag` / `item` / `location` + `mod.erc` + `defaults(...)` / `no_auto_defaults()` / `includes(...)` / `extends(...)` / `enum` / `const` / `#assert` | **纯 Xmake 函数调用式 DSL**（已彻底废除旧关键字+花括号配置块，词法层零 `.erc` 专属关键字）；宿主可通过 `HostTypeCatalog.RegisterConfigKind` 与 `RegisterConfigKindAliases` 注册自定义配置块及多语种别名；禁止顶层脚本函数/口上运行语句（**`ERA217`**）；`EraWorkspace` 最先编译 `.erc` 并自动将 `talent`/`chara`/`flag` 同步到类型检查器白名单 |
| **`.erk`** | `Kojo` | `@TALK` / `@EVENT` / `@COMMAND` / `@DAILY` + `@KOJO` 角色口上与演出钩子、对话分支、点号表情直呼与选项 | 统一采用 **`@` 前缀 + 全大写英文口上指令**（`@KOJO`、`@IF`/`@ELSEIF`/`@ELSE`、`@MATCH`/`@CASE`、`@RANDOM`、`@WHILE`、`@CALL`/`@JUMP`、`@CHOICE` + `[WHEN:/LOCK:/REASON:]`、`@DO`、`@RETURN`、`@IMPORT`），台词与旁白支持任意语言，编译后统一归一化为标准钩子（`Talk`/`Event`/`Command` 等）；禁止声明静态配置块（**`ERA218`**）；位于 `kojo/<chara_key>/*.erk` 时自动绑定 `self`/`<chara_key>` 为 `Chara`，ParaTranz 自动生成 `kojo.<chara_key>.*` 词条键 |
| **`.ers`** | `Script` | 通用脚本逻辑、`export function`、`record`/`partial class`/`interface`/`enum`、`build.ers` 元编程构建与源码生成器 | 兼容标准 Lua 语法（合法可运行但**不推荐**，产出非阻塞 `ERA401` Info 提示）；位于 `.erc` 与 `.erk` 之间编译；禁止自定义 `<T>` 泛型与底层元表操作（**`ERA223`**）；启用 `StrictFileSeparation` 时禁止混入配置作用域与口上钩子（**`ERA219`**） |

### 2.2 静态配置与角色声明（`.erc` — 纯 Xmake DSL、精简 6 块、零词法关键字冲突、目录级 `_defaults.erc` 自动继承）

`.erc` 全面统一为 **Xmake 风格声明式 DSL**（旧式 `chara "key" { ... }` / `defaults { ... }` / `include "..."` 花括号与关键字语法已彻底移除），**词法层不将 `game`/`chara`/`talent`/`flag`/`item`/`location`/`includes`/`defaults` 设为关键字**，彻底避免与 `.ers` 变量/函数名或 DSL 函数调用冲突。文本字段由编译器自动按 `<kind>.<key>.<field>` 派生 i18n Key（含 `talent` 的 `labels` 字典），并在工作台编译期自动导出强类型全局 Schema（`Game`/`Flags`/`Items`/`Locations`/`Charas`/`Talents`）与跨实体一致性校验（重复键/ID 报 `ERA228`、悬空 `extends`/`relations`/`schedule`/`connections` 引用报 `ERA229`）：

- **目录级自动继承（Auto-Include Defaults）**：任意目录中放置 `_defaults.erc` 或 `defaults.erc`，同目录与所有子目录的 `.erc` 自动按 **祖先 → 子目录（由外向内）** 静态合并默认配置，无需在每个角色文件顶部重复写 `includes(...)`（亦可通过 `no_auto_defaults()` 显式阻断继承，或通过 `EraWorkspaceOptions.AutoIncludeConfigDefaults = false` 全局关闭）；
- **按实体类型限定默认**：支持 `defaults("chara")` / `defaults("item")`（可搭配可选的 `defaults_end()`），允许在根目录 `data/_defaults.erc` 统一声明多种实体的默认字段且互不污染；
- **实体级继承与单项设置动词**：支持 `extends("base_key")` / `inherit("base_key")` 继承同类型实体，并提供 `set_talent(k, v)`、`set_relation(k, v)`、`set_skill(k, v)`、`set_schedule_slot(slot, loc)`、`set_expressions(...)`、`add_expressions(...)`。

```erc
// content/data/_defaults.erc（根目录按实体类型自动继承）
defaults("chara")
    set_stamina(1000)
    set_energy(1000)
    add_talents("cheerful")
    set_schedule({ morning: "counter", evening: "terrace" })

defaults("item")
    set_max_stack(99)
```

```erc
// content/data/chara/aria.erc（无需写 includes，自动继承上层 _defaults.erc）
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_call_name("艾莉娅")
    set_color("#60a5fa")
    set_expressions("neutral", "smile", "blush", "surprised")
    add_talents("barista_ace")
    set_talent("bravery", 1)
    set_talent("element", "light")
    set_skill("cooking", 3)
    set_relation("leo", 130)
```

6 种内置核心块（`game` / `chara` / `talent` / `flag` / `item` / `location`，另可通过 `HostTypeCatalog.RegisterConfigKind(...)` 按需注册宿主自定义块）推荐**按领域拆分独立文件或子目录**（如 `data/game.erc`、`data/talents.erc`、`data/flags.erc`、`data/items.erc`、`data/locations.erc`、`data/chara/*.erc`，大型项目亦可拆为 `data/items/*.erc` + `data/items/_defaults.erc`），`EraWorkspace` 自动递归聚合全工作区 `.erc`：

```erc
// content/data/game.erc
game("starlight_cafe")
    set_name("星光咖啡馆")
    set_version("0.2.0")

// content/data/talents.erc
talent("bravery")
    set_name("胆量")
    set_kind("graded")
    set_range(-1, 1)
    set_default(0)
    set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

// content/data/flags.erc
flag("vip_guest")
    set_name("星光贵宾")
    set_scope("global")
    set_type("bool")
    set_default(false)
```

### 2.3 现代 EraBasic 文本优先口上（`.erk` — 统一 `@` 全大写指令 + `aria.smile:` 点号表情）

`.erk` 由独立前端 **`ErkKojoParser`** 解析为标准 EraScript AST，所有指令与钩子统一采用 **`@` 前缀 + 全大写英文**，清晰隔离控制流与任意语种台词，支持 `//` 单行注释与 `/* ... */` 块注释：
- **口上段落头与目录自动绑定**：`@TALK(PRIORITY: 250, ONCE: true)` + `@KOJO first_meet`；位于 `kojo/<chara_key>/*.erk` 时自动将 `self` 与 `<chara_key>` 绑定为该角色的强类型对象（含专属 `expressions` 白名单），并自动派生 `kojo.<chara_key>.*` 本地化键；
- **零引号台词、点号表情与 `${expr}` 插值**：纯文本行直接作为旁白输出（`> 文本` 可显式转义以 `@` 或含冒号开头的纯旁白）；`alice.surprised: 台词` / `rival.smirk：台词`（兼容中英文冒号）、`.smile: 省略角色直呼`、`alice: 默认表情`；支持 `${expr}` 实时表达式插值与 `{placeholder}` 模板占位符（ParaTranz 自动归一化提取）；
- **完整控制流与演出指令**：
  - `@IF` / `@ELSEIF` / `@ELSE` 条件分支；
  - `@MATCH expr` / `@CASE pat` 多路分支；
  - `@RANDOM`（支持 `[WEIGHT: n]` 加权随机台词/分支块）；
  - `@WHILE cond` / `@BREAK` / `@CONTINUE` 循环控制；
  - `@CALL section(args)`（调用子口上段）与 `@JUMP section(args)`（尾跳转并直接返回）；
  - `@CHOICE ["id"] 选项文本 [WHEN: ..., LOCK: ..., REASON: "..."]`（静态校验重复选项 ID `ERA228` 与元数据布尔/字符串类型 `ERA204`）；
  - `@DO 语句` / `@DO { ... }` 嵌入标准 `.ers` 代码、`@RETURN`、`@IMPORT`；
- **完整静态校验**：写错表情（`alice.smiel: ...`）报 `ERA206`、写错素質（`@IF alice.talents.lovre`）报 `ERA207`、混写静态配置块报 `ERA218`，全部精确指向 `.erk` 真实行号！

```erk
// content/kojo/alice/daily_talk.erk
@TALK(PRIORITY: 250, ONCE: true)
@KOJO first_meet
    @DO trans("fade", { time: 1.5, clear_chars: true, bg: "night_street", fx: "rain" })
    @DO bgm("night_theme")

    夜色降临，街道外下起了细雨。
    > 时间: 晚上九点，街灯刚刚亮起。
    alice.surprised: 咦？[-]你这么晚还在这里吗？
    rival.smirk：哼，[shake][se boom]别浪费时间了。

    @MATCH world.slot
        @CASE "morning"
            .smile: 早安，{player}！
        @CASE "evening"
            .blush: 晚安！现在好感 ${alice.favor}。

    @RANDOM
        [WEIGHT: 3]
            .happy: 今天天气真不错！
        [WEIGHT: 1]
            .excited: 难得的稀有台词！

    @CHOICE "solo" 独自迎战
        @DO world.dp += 100
    @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
        alice.happy: 让我们并肩作战吧！
        @CALL reward_bonus(15)

    @RETURN true
```

### 2.3 现代 C# + 现代 JavaScript/TS 核心特性融合

`EraScript` 刻意吸收 **现代 C#（12–14）的安全性与表达力** 以及 **现代 JavaScript/TypeScript（ES2023–2025）的简洁数据操控**，全部无痛降级到标准 Lua 5.4：

| 来源 | 语言特性 | `EraScript` 写法示例 | 编译与工程价值 |
| :--- | :--- | :--- | :--- |
| **现代 C#** | **`switch` 表达式 + 关系/属性模式 + `when`** | `let rank = dmg.favor switch { >= 500 when dmg.talents.lover => "挚爱", >= 50 => "牌友", _ => "初识" }` | 彻底消灭冗长 `if/else if` 与易漏 `break` 的旧 `switch`，支持穷尽性检查 |
| **现代 C#** | **空安全全家桶（`T?`/`?.`/`??`/`??=`/`is not null`）** | `target.flags.nick ??= target.call_name` / `if (partner is not null) { ... }` | 编译期消灭 Lua 运行时 `attempt to index a nil value` |
| **现代 C#** | **不可变 `record` + `with` 非破坏性拷贝** | `record Reward(dp: int, favor: int)` / `let hard = base_r with { dp: base_r.dp * 2 }` | 声明轻量数据模型无需写重型 `class` 继承，编译为轻量 Lua 表浅拷贝 |
| **现代 C#** | **命名参数 & 默认参数** | `start_duel(opponent: kaiba, partner: dmg, mode: "2v2")` | 多参数调用自带文档可读性，免记忆参数顺序 |
| **现代 C#** | **范围切片与倒数索引（`..` / `^1`）** | `let last = hand[^1]` / `let top3 = deck[0..3]` | 打牌与卡组检索逻辑极度顺手（统一 0-based） |
| **现代 JS/TS** | **解构赋值 & 属性简写** | `const { player_won, turns } = start_duel({ mode, opponent, partner })` / `const [first, ...rest] = list` | 减少临时变量噪声，拆包返回结果一行搞定 |
| **现代 JS/TS** | **展开运算符（Spread `...`）** | `const talents = [...base_talents, "energetic"]` / `const opts = { ...defaults, lp: 4000 }` | 配置组合与状态派生极其干净 |
| **现代 JS/TS** | **不可变集合链式方法 + 短箭头 `=>`** | `party.filter(c => c.stamina >= 200).map(c => c.call_name)` | 箭头参数 `c` 自动双向推导为 `Chara`，集合过滤/映射/查找（`filter`/`map`/`find`/`some`/`every`/`count`/`sort_by`）全内建 |
| **现代 JS/TS** | **ES 模块系统（`import` / `export`）** | `import { calc_bonus } from "../lib/era_math.ers"` / `export function calc_bonus(...)` | 彻底告别 Lua 全局污染与 `local M = {}; return M` 样板，编译期检测循环依赖 |
| **现代 JS/TS** | **可选调用 `?.()` / 数字分隔符 / 尾随逗号** | `const cap = 1_000_000` / `on_done?.(res)` | 贴合现代代码习惯，尾随逗号让 Git Diff 更干净 |
| **YueScript 精华** | **管道运算符 `\|>`** | `hand \|> filter(c => c.level == 4) \|> take(3)` | 拉直多层嵌套调用，编译期零开销直接静态展开 |
| **YueScript 精华** | **链式比较（Chained Comparisons）** | `if (50 <= dmg.favor < 200) { ... }` | Era 数值区间判定极高频，自动暂存中间值防重复求值 |
| **YueScript 精华** | **`in` / `not in` 成员测试** | `if (ctx.cause_card_code in [4031928, 45986603])` | 右侧为常量字面量列表时静态展开为 `== or ==`，**零临时表分配** |
| **YueScript 精华** | **C 风格 `with (obj) { ... }` 聚焦块** | `with (dmg) { .smile("早安！"); .favor += 5 }` | 多人对话/批量改属性零重复前缀，编译期直接展开零闭包开销 |
| **YueScript 精华** | **零闭包列表推导 `[expr for x of xs if cond]`** | `let names = [c.call_name for c of party if c.stamina >= 200]` | 编译为单趟原生 Lua `for` 循环，零闭包与中间表分配 |
| **YueScript 精华** | **`if` / `switch` 皆表达式** | `let dp = if (res.player_won) { 300 } else { 100 }` | 分支直接产出值，减少先声明空变量再赋值的样板 |

> **字符串与本地化分工约定**：
> - 面向玩家的台词与配置文本使用双引号 `"..."` + `{player}` 命名占位符（由 AST 自动抽取到 **ParaTranz JSON**）；
> - 反引号模板字符串 `` `turn=${res.turns}` `` 仅用于内部日志、调试信息或非翻译动态 Key 拼装（编译器若在 `dmg.smile(...)` 等演出调用里检测到模板字符串，可给出本地化提示警告！）。

#### 综合语法示例

```ts
// content/scripts/lib/duel_eval.ers
import { is_night } from "./time_utils.ers"

export record DuelBonus(dp: int, favor: int, rank: string)

export function evaluate_duel(res: DuelResult, partner: Chara?): DuelBonus {
    // C# 属性模式匹配 + 关系模式
    let base_dp = res switch {
        { player_won: true, turns: <= 3 } => 500,
        { player_won: true }              => 300,
        { surrendered: true }             => 0,
        _                                 => 100,
    }

    // C# 空安全 + 控制流窄化 + 空合并赋值
    let favor = 0
    if (partner is not null) {
        partner.flags.duel_count ??= 0
        partner.flags.duel_count += 1
        favor = res.player_won ? 8 : 4
    }

    let rank = base_dp switch {
        >= 500 => "S",
        >= 300 => "A",
        >= 100 => "B",
        _      => "C",
    }

    let result = DuelBonus(base_dp, favor, rank)
    return is_night() ? result with { dp: result.dp + 50 } : result
}

// JS 解构 + 集合链式操作 + C# 倒数索引
export function pick_ready_partners(all: Chara[]): Chara[] {
    let ready = all
        .filter(c => c.stamina >= 200 && c.talents.female)
        .sort_by(c => -c.favor)

    let top = ready[0..3]
    let best = top[^1]
    debug_log(`候选人数=${ready.length}, 末位=${best?.call_name ?? "无"}`)
    return top
}
```

### 2.4 类、记录与接口声明（现代 C# 主构造函数风格，零深继承负担）

统一采用 **组合优于继承** 的三件套分工：`record` 管不可变数据、`class` 管可变状态与行为、`interface` 管纯编译期契约（零运行时产物）：

```ts
// 纯编译期接口（编译至 Lua 后完全擦除）
export interface ISessionSummary {
    summary(): string
}

// C# 12+ 风格主构造函数类（推荐主写法，同时兼容显式 constructor）
export class DuelTracker(
    public readonly opponent: Chara,
    public turns: int = 0,
) implements ISessionSummary {
    private stolen_cards: int[] = []

    // 计算属性（get / set）
    public get is_quick_win(): bool => this.turns <= 3

    // 实例方法（脚本侧始终用 . 点号调用，零 \）
    public record_steal(card_code: int) {
        this.stolen_cards.push(card_code)
    }

    public summary(): string {
        return `turns=${this.turns}, stolen=${this.stolen_cards.length}`
    }

    public static create_default(opponent: Chara): DuelTracker {
        return new DuelTracker(opponent, 0)
    }
}

// 使用示例
let tracker = new DuelTracker(kaiba)
tracker.turns += 1
tracker.record_steal(38033121)
let detached = tracker.record_steal   // 脱离调用点传递时由编译器自动绑定 this，绝不丢上下文
```

---

## 3. 静态类型系统与类型推导设计

EraScript 采用 **务实、零心智负担的双向局部类型推导（Bidirectional Local Type Inference）**：

### 3.1 类型体系

| 类型分类 | 语法示例 | 说明 |
| :--- | :--- | :--- |
| **基础标量** | `int`、`float`、`bool`、`string`、`void`、`null` | `int` 可隐式拓宽至 `float` |
| **可空类型** | `Chara?`、`string?` | 编译期强制空安全检查，支持 `if (c != null) { ... }` 自动窄化为 `Chara`，以及 `?.` / `??` |
| **容器与错误处理** | `T[]`（0-based 列表）、`Map<K, V>`、`Result<T, E>` | 字面量自动推导元素公共类型；`Result<T, E>` 配合 `Ok`/`Err` 与后缀 `?` 传播错误 |
| **结构记录** | `{ id: string, label: string, lock?: bool }` | 轻量结构化类型（含 `{ id, label }` 属性简写），校验选项对象字段拼写 |
| **字面量联合（内容 Key）** | `TalentKey`、`CharaKey`、`LocationKey`、`ExprKey<dmg>` | 由 `.erc` 加载阶段自动生成并注入类型检查器，**写错素質/表情/地点/标志名在编译期直接报错** |
| **C# 宿主类型** | `Chara`、`World`（及宿主外部注册的自定义类型） | 由 C# Roslyn 源生成器自动导出 `HostTypeCatalog`，与后端 C# 永远 100% 同步 |

### 3.2 渐进式推导与零类型体操护栏（动态语言优势 + 静态语言提示）
1. **所有类型标注完全非强制**：
   - 变量 `let x = 10` → `int`；`record Reward(dp = 100, rank = "A")` → 自动从默认值推导字段类型；`class Counter(public count = 0)` → 字段、getter 与方法返回值全部自动推导；
   - **无标注多态函数按调用点特化推导**：写 `function wrap(x) { return { item: x } }` 时，调用 `wrap(dmg)` 自动推导出 `{ item: Chara }`（拼错表情立即报 `ERA206`），调用 `wrap(42)` 自动推导出 `{ item: int }`；
   - **对象字面量结构推导 + 动态扩展**：`let bag = { hp: 100 }; bag.mp = 50` 自动扩展形状为 `{ hp: int, mp: int }`；若读取未声明属性 `bag.hpp`，触发**非阻塞静态提示警告 `ERA214`**（列出已知属性），不阻断动态脚本运行。
2. **内建容器 + 禁止自定义泛型体操（`ERA223`）**：
   - 内建提供零开销容器 `T[]`、`T?`、`Map<K, V>`（整数键不发生 Lua `+1` 偏移）、`StringBuilder` 与零异常 `Result<T, E>`（`Ok(v)` / `Err(e)` / `expr?`）；
   - 为确保游戏与剧情脚本长期高可读性，编译器**明确禁止自定义泛型 `<T>` 函数/类/记录/接口声明以及 `setmetatable`/`getmetatable`/`rawget`/`rawset`/`typeof`/`keyof` 等底层元表反射操作（`ERA223`）**，统一使用具名 `interface`、无标注调用点特化或 `partial class` 源代码生成器替代类型黑魔法。
3. **上下文反向推导与控制流窄化**：
   - 宿主通过 `HostTypeCatalog.RegisterHookAttribute("CustomHook", defaultContextTypeName: "CustomContext")` 注册钩子特性后，未标注参数类型时自动推导上下文类型（在 `.erk` 中还可自动注入隐式 `ctx`）；
   - `if (c is null) return`（含顶层语句与函数体内）自动把后续作用域中的 `c` 窄化为非空类型；
   - 编译结果 `EraCompileResult.TypeInfo` 直接暴露 `TopLevelSymbols`、`Functions`、`ExprTypes` 与 `TypeHints`（`InferredTypeHint`），为 IDE Inlay Hints 与悬停提示提供完整静态元数据。

---

## 4. 纯 C# 14 编译器与运行时架构（`Pidgin` + 借鉴 `ChibiRuby` 架构精髓）

编译器与运行时完全脱离任何游戏引擎，独立存在于 `src/EraScript.*`，100% 可做 xUnit 单元测试，并吸收了 **`ChibiRuby`** 的现代 .NET 脚本引擎工程实践与 **`Pidgin` (v3.5.1)** 解析器组合子方案：

```mermaid
flowchart LR
    SRC[".ers 源码<br/>(UTF-8)"] --> LEX["1. Lexer<br/>ReadOnlySpan&lt;char&gt;<br/>切分 EraToken + SourceSpan"]
    LEX --> PARSE["2. Pidgin Parser<br/>Parser&lt;EraToken, AstNode&gt;<br/>ExpressionParser 优先级表"]
    PARSE --> AST["Typed AST"]
    AST --> CHECK["3. Binder & TypeChecker<br/>符号表 / 渐进类型推导 & 泛型<br/>空安全 / 宿主 sig & 内容 Key 校验"]
    CHECK --> EMIT["4. Multi-Target Lua Emitter<br/>生成干净 Lua + EraSourceMap"]
    CHECK --> CONF["4b. ConfigExtractor<br/>静态配置直出 C# 注册表"]
    CHECK --> I18N["4c. ParaTranzExtractor<br/>AST 精准导出多格式 i18n & 校验"]
    EMIT --> CACHE["5. SHA-256 缓存 / 预编译产物<br/>+ EraRuntime / EraEngine (零标准库 Lua 沙箱)"]
```

### 4.1 为什么用 **两段式 `Lexer → Pidgin`**（而不是让 Pidgin 直接啃字符流）

| 设计点 | 具体做法 | 收益 |
| :--- | :--- | :--- |
| **前端分词（`Lexer`）** | 用 `ReadOnlySpan<char>` 一次性处理空白、`//` 与 `/* */` 注释、字符串/插值、关键字与 `SourceSpan(File, Line, Col, Len)`，输出 `EraToken[]` | 彻底消灭组合子到处手写吞空白/注释的漏网 Bug，解析速度提升 5～10 倍 |
| **语法组合子（`Pidgin 3.5.1`）** | 在 `Parser<EraToken, T>` 上构建声明式文法；表达式直接用 `ExpressionParser.Build(...)` 声明 C#/TS 完整运算符优先级表；嵌套语句用 `Parser.Rec(...)` | 几百行可读性极高的声明式 C# 即可覆盖全部语句、表达式与配置块，修改/新增语法糖成本极低 |
| **受控回溯与精准报错** | 仅在极少数歧义点（如短箭头参数 `(a, b) =>` vs 括号表达式）使用 `Try(...)`，并用 `Labelled(...)` 给出可读中文/英文期望提示 + `SourceSpan` | 避免指数级回溯，报错精确到 Token 行列 |

### 4.2 深度借鉴 `ChibiRuby` 的 7 大工程设计

1. **全链路纯 C# 托管、零原生脚本 DLL（首选 `Lua-CSharp` 作为 Lua 后端）**：
   - `EraScript` 编译器（`Pidgin`）与运行时通过 `IEraLuaBackend` 抽象解耦；**默认首选纯 C# 托管 Lua VM（`LuaCSharp`）**，使整个脚本编译+运行链路实现和 `ChibiRuby` 一样的 **100% 纯托管零原生库**（同时原生支持按需切换 `NLuaBackend` / `MoonSharpBackend`）。
   - **编译与运行双轨分发**：开发与 Mod 期实时编译 `.ers` 热重载；发布期支持将核心脚本离线预编译为字节码或嵌入式 C# `ReadOnlySpan<byte>`（`.g.cs`），实现启动零 IO、零编译开销。
2. **零装箱标记值 `EraValue` + UTF-8 键驻留（借鉴 `MRubyValue.cs`）**：
   - C# ↔ Lua 边界传值采用轻量值语义与 `[MethodImpl(AggressiveInlining)]`，热路径传值尽量零装箱、零堆分配；高频成员名预驻留，避免 UTF-16 ↔ UTF-8 反复转码。
3. **零闭包 `Await<TState>` + One-Shot `EraContinuation`（借鉴 `MRubyFiberScheduler.cs`）**：
   - **`EraCoroutineScheduler.Await`** 及零闭包重载 **`Await<TState>(state, static (rt, s) => ...)`**：将等待点击、选项或外部异步任务无缝映射为 `.ers` 里的同步直写调用（写手零 `await` 负担，热路径零闭包分配）。
   - **`Suspend()` → One-Shot `EraContinuation`**：先在 `ConcurrentDictionary` 登记停靠槽再立即 `Yield`，通过原子 `TryRemove` 结算 `Resume(val)` / `SetCancelled()` / `SetException(ex)`，彻底杜绝“先 Resume 后 Suspend”竞态与双挂起（No double-parking）；切场景或热重载释放时通过 `DisposalToken` 自动安全取消所有挂起协程。
4. **零 Lua 内置标准库 + 全 C# Opt-In 宿主库（借鉴 `ChibiRuby` vs `ChibiRuby.NIO` 最小权限思想）**：
   - Lua VM **纯粹作为轻量的字节码与协程执行底座**，启动时不加载 Lua 内置标准库（不向脚本暴露 `os` / `io` / `package` / `debug` / `dofile` / `loadfile` / `string` / `table` / `math` / `utf8`），仅保留极小内部原语给编译器生成的 `__era_*` 运行时使用。
   - **全部面向脚本的标准库统一由 C# (.NET 10) 按 Opt-In 方式提供**：
     - `UseCoreStd()`：C# 提供的安全数学（`Math.clamp`/`floor`/`lerp`）、UTF-8 中文安全的字符串操作（告别 Lua `string.sub` 切烂中文的问题）、可序列化确定性随机数（`Rng.next_int`/`Rng.chance`/`Rng.pick`）；
     - 宿主按需通过 `[EraModule]` / `[EraGlobal]` / `[EraHostType]` 注入业务模块。
   - **热路径性能守则**：算术/逻辑运算、局部表读写、列表推导 `for` 循环与 `switch` 分支仍直接编译为原生 Lua 指令（避免高频跨 C#/Lua 边界封送）；语义化能力与状态访问才经零反射绑定进入 C#。
   - **天然收益**：安全性拉满、彻底摆脱 Lua 1-based / 字节截断 / 全局随机种子污染，且所有标准库签名与 **`---@meta` Lua 声明文件 + `.luarc.json`** 100% 由 C# Roslyn 源生成器与 `LuaAnnotationEmitter` 自动同源产出！
5. **零反射、AOT 友好的双向绑定与序列化（借鉴 `ChibiRuby.Serializer` + `SourceGenerator`）**：
   - 通过 `[EraModule]` / `[EraGlobal]` / `[EraHostType]` / `[EraName]` / `[EraIgnore]` 增量源生成零反射 Lua 绑定与双向 `Formatter`，全面兼容裁剪与 NativeAOT。
6. **原生 EmmyLua / LuaLS 双向融合（零 `.d.ers`，内置到 `.lua` 与 `.luarc.json`）**：
   - 不额外维护专有声明文件格式：编译器通过 `LuaAnnotationLoader`、`LuaStdLibCatalog` 与 `LuaRcConfig` **直接读取 `.luarc.json`、任意 `.lua` 文件（EmmyLua/LuaLS `---@meta` 或纯无注解 Lua 模块自动推导）与 Lua 内置标准库**；
   - 反向通过 `LuaAnnotationEmitter` 与 `EraEmitOptions.EmitLuaAnnotations` 自动生成标准 `---@meta` Lua 声明、`.luarc.json` 以及带内联 `---@class`/`---@generic`/`---@param`/`---@return` 的 `.lua` 输出，开箱即用对接 VS Code（LuaLS）与 JetBrains Rider（EmmyLua）。
7. **协议无关调试内核 + 断连防卡死 + 极薄 DAP（借鉴 `MRubyDebugger.cs` + `ChibiRuby.Debugger.Dap`）**：
   - 调试器严格分层：`EraDebugger` 内核（跨线程 `BlockingCollection<DebugCommand>` 队列，不绑定任何传输协议，内建 `hadAttachedClient` 断连保护——IDE 中途断开时自动唤醒阻塞队列并把后续 `debugger` 变为 no-op，防止卡死宿主线程）+ 极薄本地 TCP DAP 壳（如 `127.0.0.1:4711`）。
   - 仅在开发模式启用，依托 `EraSourceMap` 直接在 **VS Code / Rider（LSP4IJ）** 里给 `.ers` 打断点、单步、看局部变量与执行 `debugger`。

### 4.3 关键编译降级规则（EraScript → 多目标标准 Lua）

| EraScript 源码 | 编译出的 Lua | 关键语义保障 |
| :--- | :--- | :--- |
| `let x = 10` / `const y = 20` | `local x = 10` / `local y = 20`（Lua 5.4 为 `local y <const> = 20`） | `const` 重赋值在 TypeChecker 期直接报编译错 |
| `a != b` / `a && b` / `!x` | `a ~= b` / `a and b` / `not x` | 完整遵循 C#/JS 运算符优先级 |
| `a += b` | `a = a + b`（Luau 为原生 `a += b`） | 复合赋值目标若含副作用表达式则自动暂存局部临时变量，防止重复求值 |
| `a?.b` / `fn?.(x)` | `__era_opt(a, "b")` / `__era_opt_call(fn, x)` | `nil` 时安全短路返回 `nil`，不抛异常 |
| `a ?? b` / `a ??= b` | `__era_coalesce(a, b)` / `if a == nil then a = b end` | **严格只判断 `a == nil`**（`false ?? true` 结果为 `false`，修掉 Lua `or` 的经典坑！） |
| `x switch { ... }` | `if / elseif / else` 链（属性模式与关系模式静态展开） | 零运行时模式解析开销，编译期检查通配 `_` 或 `#complete` 穷尽 |
| `record R(...)` / `r with { k: v }` | 构造表 / `__era_with(r, { k = v })` | 轻量浅拷贝不可变更新，值相等语义 |
| `class C(...)` / `obj.method(x)` / `let f = obj.method` | 共享元表类 / `obj:method(x)` / `function(...) return obj:method(...) end` | 写手始终用 `.` 零 `\`；直接调用走零分配元表分派，脱离调用点自动绑定 `this` 防丢失 |
| `interface I { ... }` | *(完全擦除，0 字节输出)* | 仅在 `TypeChecker` 阶段做结构化/显式契约校验 |
| `const { a, b } = obj` / `[...xs, y]` | `local a, b = obj.a, obj.b` / `__era_spread(...)` | 解构与展开编译为直观局部赋值与轻辅助函数 |
| `arr[i]` / `arr[^1]` / `arr[a..b]` | `arr[(i) + 1]` / `arr[#arr]` / `__era_slice(arr, a, b)` | 统一 0-based 索引与 C# 范围语义，Emitter 自动转换（`Map<K, V>` 整数键不 `+1`） |
| `arr.filter(fn).map(fn)` | `__era_filter` / `__era_map`（或直接内联 `for` 循环） | 统一现代 JS 链式集合操作，可做简单融合减少中间表分配 |
| `x \|> f(a) \|> g()` | `g(f(x, a))` | 编译期零开销静态展开，不产生任何运行时包装 |
| `50 <= x < 200` | `local _t = x; (50 <= _t and _t < 200)` | 链式比较保证中间表达式仅求值一次 |
| `x in [1, 2, 3]` | `x == 1 or x == 2 or x == 3`（非常量则走 `__era_in`） | 常量列表零临时表分配 |
| `with (dmg) { .smile("Hi"); .favor += 5 }` | `local _w = dmg; _w.smile("Hi"); _w.favor = _w.favor + 5` | 零闭包分配，无点号调用正常访问外部/全局作用域 |
| `[c.name for c of xs if c.ok]` | 单趟 `for _, c in ipairs(xs) do if c.ok then _r[#_r+1] = c.name end end` | 零闭包、零中间表，热路径极速 |
| `import { f } from "./m.ers"` | `local _m = __era_import("m"); local f = _m.f` | 隔离模块作用域，编译期检测循环依赖 |
| `cond ? a : b` | `(function() if cond then return a else return b end end)()`（Luau 为 `(if cond then a else b)`） | 同样避免 `a == false` 时 Lua `and/or` 误判 |
| `for (let x of arr)` | `for _, x in ipairs(arr) do ... end` | 零心智负担遍历 |
| `dmg.smile("你好")` | `__era_say(dmg, "smile", "你好", ...)` | **编译期直接注入稳定文本 Key**，运行时零哈希开销直查 ParaTranz 翻译表！ |
| `@Talk(priority: 250) function first_meet() { ... }` | `local function first_meet() ... end; __era_register_hook("Talk", "first_meet", { priority = 250 }, first_meet)` | 对接 `EraHookRegistry` 优先级与分发，同时保留函数名供 ParaTranz / `once` / 调试器使用 |

> **编译器自身的现代 C# 14 工程规范**：`EraScript` 内部实现同样贯彻现代 .NET 10 实践——不可变 `sealed record` AST 节点 + C# `switch` 模式匹配遍历、`ReadOnlySpan<char>` 零分配分词、`FrozenDictionary` 关键字查找、Primary Constructors、Collection Expressions `[...]`、全链路 `<Nullable>enable</Nullable>` 与 0 警告构建。

### 4.4 SourceMap 与诊断体验
- 每个编译单元生成精确的 `LuaLine -> (EraFile, EraLine, EraColumn)` 映射表（`EraSourceMap`）。
- 编译期报错支持多错误收集（v0.2 强化 Parser 错误恢复）。
- 运行期 Lua 异常自动经 `EraSourceMap.RewriteErrorMessage` 翻译回 `.ers` 源文件的真实行号与代码片段。

---

## 5. 上游架构借鉴与解耦边界

| 参考架构 | 解耦与吸收策略 |
| :--- | :--- |
| **下游宿主（如 Godot / Unity / .NET 游戏）** | **100% 零反向耦合**：`EraScript` 核心库绝不引用任何引擎或特定游戏业务命名空间，下游宿主仅单向引用 `EraScript` + `EraScript.Generators`。 |
| **`YueScriptSharp`** | **去前端、留后端思路**：不引入原生 C++ `.yue` 依赖，吸收其可插拔 `IEraLuaBackend` 沙箱契约、优先级事件钩子与 Roslyn 增量源生成器模式。 |

---

## 6. 多格式本地化与 IDE 工具链（已全面交付）

1. **多格式本地化一级原生支持**：
   - `ParaTranzExtractor` 直接遍历 `.erc`/`.ers`/`.erk` AST 精准生成词条（含 `key`、`original`、`context`），通过 `LocalizationCodec` 原生读写 ParaTranz JSON、GNU Gettext `.po`、RFC 4180 `.csv`、`.tsv` 与 Godot 4 `.csv`，并静态校验 `{placeholder}` 与 `[tag]`（`ERA302` / `ERA303`）。
2. **单源语法高亮 + 纯 C# LSP + DAP 源码级调试器**：
   - **`EraGrammarSpec` 单点真源生成**：从编译器元数据一键生成 VS Code / Rider TextMate（`.tmLanguage.json`）、CodeMirror 6（`.ts`）与 highlight.js（`.js`）三端语法包；
   - **`EraScript.Lsp` + `EraDebugger`（DAP）**：完整提供实时诊断、智能补全（含 `.erc` Xmake 动词/`mod.erc`/`.erk` 表情/素質/跨模块导入）、跳转定义、查找引用、重命名、`EraFormatter` 统一格式化与 `.ers`/`.erk` 源码级断点单步调试（详见 [LSP_AND_DEBUGGER.md](LSP_AND_DEBUGGER.md)）。


---

## 13. 借鉴 Jai 语言的核心特性与 Roslyn 源生成器（已实现）

### 13.1 Jai 风格四大核心特性

1. **`defer` 作用域退出清理（LIFO 逆序执行）**：
   - 支持单语句 `defer camera_reset()` 或块级 `defer { ... }`；
   - 离开当前词法块、循环 `break`、或函数提前 `return expr` 时自动按 **后进先出（LIFO）** 逆序展开；`return expr` 会先暂存返回值再执行 `defer`，确保返回值不被副作用破坏。
2. **`using` 无缩进作用域成员引入**：
   - `using dmg` 将目标的已知属性与角色表情直接引入当前作用域（零大括号嵌套）；
   - 若多个 `using` 目标暴露同名成员，编译器直接报静态歧义错误 **`ERA209`**。
3. **Jai 风格增强 `for` 循环**：
   - 区间迭代：`for (0..5)`（半开）、`for (0..=5)`（闭区间）、`for (i of 0..=5)`；
   - 隐式迭代变量：`for (cards)` 自动提供 `it` 与 0-based `it_index`；
   - 逆序迭代：`for (< cards)`、`for (< 0..4)`，编译为原生 Lua 数值倒序循环。
4. **`#assert` 与 `#run` 编译期求值（Comptime）**：
   - `#assert(cond, "msg")` 在编译期由纯 C# `ComptimeEvaluator` 校验（失败报 **`ERA210`**，运行期 0 字节输出）；
   - `#run expr` 在编译期执行纯函数/常量表达式并将结果直接折叠为 Lua 字面量（运行期零调用开销）。

### 13.2 Roslyn 零反射源生成器（`EraScript.Generators`）

为了彻底消除"在 C# 运行时手写 `new LuaFunction(...)` + 在 `HostTypeCatalog` 再抄一遍类型签名"以及"每个方法/属性都手填蛇形名"的重复代码，通过 `IIncrementalGenerator`（[EraBindingGenerator.cs](../src/EraScript.Generators/EraBindingGenerator.cs)）实现零成员特性自动绑定：

- **类级单特性驱动**：只需在 `partial class` 上标记 `[EraModule]`、`[EraGlobal]` 或 `[EraHostType]`，无需逐个手写成员特性；
- **自动转 `.ers` 风格**：所有兼容的 `public` 方法与属性自动转换为 `snake_case`（自动剥离方法 `Async` 后缀、自动从类名剥离 `Era` 前缀与 `Module` 后缀推导出默认模块名，并把参数名同步转为 `snake_case`），同时自动生成零反射 `InstallToLua(LuaState)`、`RegisterToCatalog(HostTypeCatalog)` 与 `ToLuaTable()`；
- **逃生舱**：需要特殊命名时用 `[EraName("custom_name")]` 覆盖，不希望暴露给脚本的 `public` 成员用 `[EraIgnore]` 排除。


### 13.3 Jai 风格编译工作台（`EraWorkspace` + `build.ers` 元编程）

对齐 Jai 的 `compiler_create_workspace` / `add_build_file` / `add_build_string` / 消息拦截流水线：

- **纯 C# API（[EraWorkspace.cs](../src/EraScript/Workspace/EraWorkspace.cs)）**：
  - `EraWorkspace.Create("core_mod", options)` 创建相互隔离的编译工作台；
  - `ws.Define("MASTER_LP", 8000)` 注入编译期常量（供 `#assert` / `#run` 使用）；
  - `ws.AddBuildFile` / `ws.AddBuildDirectory` / `ws.AddBuildString` 添加 `.ers` 源码；
  - `ws.OnMessage(...)` 订阅 `FileParsed` / `TypeChecked` / `CodeEmitted` / `ParaTranzExtracted` / `Diagnostic` / `Complete` 消息流，且允许在编译过程中动态调用 `AddBuildString` 注入新生成的 `.ers` 代码；
  - 统一输出 `.lua` 产物与聚合 `*.paratranz.json`。
- **脚本侧元编程模块（[EraWorkspaceModule.cs](../src/EraScript.Runtime/Workspace/EraWorkspaceModule.cs)）**：
  - 通过 `EraRuntime.UseWorkspace()` 按需注入（同样由 Roslyn 源生成器 `[EraModule("Workspace")]` 零反射生成），支持直接编写 `build.ers` 自行创建并编排工作台构建。


### 13.4 Jai 风格模式匹配（`enum` + `#complete` + `#through` + 区间/`|` 模式）

- **声明 `enum`**：`enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }`（支持显式值与 `export enum`）；
- **表达式 & 语句双形态**：同时支持 `phase switch #complete { ... }` 表达式与 `switch #complete (phase) { case ...: ... }` 语句；
- **默认无隐式穿透 + 显式 `#through`**：`switch` 语句分支默认不穿透（无需手写 `break`），需要级联时显式写 `#through`（在 `switch` 外误用报 **`ERA213`**）；
- **`#complete` 枚举穷尽校验**：编译期验证是否覆盖全部枚举成员，遗漏直接报 **`ERA212`** 并列出缺失成员名；
- **丰富模式**：支持区间模式（`0..50` / `80..=100`）、多值或模式（`"B" | "C"`、`DuelPhase.Draw | DuelPhase.Standby`）、关系模式（`>= 500`）、属性模式（`{ dp: >= 200 }`）与 `when` 守卫。


### 13.5 多格式本地化导出/导入（ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot `.csv`）

通过 [LocalizationFormats.cs](../src/EraScript/Localization/LocalizationFormats.cs) 的 `LocalizationCodec` 与 `EraWorkspace` 无缝打通：

- **ParaTranz JSON**（`.paratranz.json`）：原生对接 paratranz.cn 协作翻译平台；
- **GNU Gettext `.po`**（`ToPo` / `FromPo`）：使用 `msgctxt` 承载唯一 key、`#.` 承载语境注释，兼容 Poedit / Weblate / Crowdin 与 Godot 4 原生 PO 导入；
- **RFC 4180 `.csv` & `.tsv`**（`ToCsv` / `FromCsv` / `ToTsv` / `FromTsv`）：完整支持跨行文本、引号、逗号与制表符转义；
- **Godot 4 原生多语言 `.csv`**（`ToGodotCsv` / `FromGodotCsv`，格式 `keys,zh_CN,en`）：可直接拖入 Godot 4.7 生成 `.translation` 资源；
- **译文一致性校验**：`LocalizationCodec.ValidateTranslations` 自动比对原文与译文的 `{placeholder}` 与 `[tag]` 集合（不一致报 `ERA302` / `ERA303`）；
- **工作台与 `build.ers` 联动**：在 `EraWorkspaceOptions.ExportLocalizationFormats` 添加格式，或在 `build.ers` 中调用 `Workspace.export_localization(ws, "po")` / `"csv"` / `"tsv"` / `"godot_csv"` 即可一次构建多格式同步导出。


---

## 14. 主流 Lua 标准目标与可插拔多运行时后端

### 14.1 支持的 Lua 标准目标（[LuaTarget.cs](../src/EraScript/CodeGen/LuaTarget.cs)）

| 目标 (`LuaTarget`) | `const` 局部变量 | `continue` 降级策略 | 特色原生语法优化 | 典型运行时 |
| :--- | :--- | :--- | :--- | :--- |
| **`Lua51`** | `local x = ...` | `repeat ... until true` + `_brk` 标志 | 零 `goto` / 零 5.2+ 语法，100% 兼容 5.1 | Love2D、旧嵌入式引擎、MoonSharp (5.1) |
| **`LuaJIT`** | `local x = ...` | 原生 `goto __era_cont_N` | 5.1 语义 + `goto` 零开销循环跳过 | LuaJIT 2.1 / OpenResty |
| **`Lua52`** | `local x = ...` | 原生 `goto __era_cont_N` | 默认通用标准 | `LuaCSharp`、`MoonSharp` |
| **`Lua53`** | `local x = ...` | 原生 `goto __era_cont_N` | 5.3 语义兼容 | Lua 5.3 VM |
| **`Lua54`** | **`local x <const> = ...`** | 原生 `goto __era_cont_N` | 原生 Lua 5.4 `<const>` 常量槽优化 | **`NLua` (C Lua 5.4)**、KeraLua |
| **`Luau`** | `local x = ...` | **原生 `continue`** | **原生 `+=`/`-=`/`*=`/`/=`** + **原生 `(if c then a else b)`** | Roblox Luau |

在 `build.ers` 中可通过 `Workspace.set_target(ws, "lua54")`（或 `"lua51"` / `"luajit"` / `"lua52"` / `"lua53"` / `"luau"`）自由切换输出目标。

### 14.2 后端无关运行时契约（`IEraLuaBackend` + `EraEngine`）

核心库提供 [IEraLuaBackend.cs](../src/EraScript/Runtime/IEraLuaBackend.cs)、零 Lua 标准库通用引导 [EraRuntimeBootstrap.cs](../src/EraScript/Runtime/EraRuntimeBootstrap.cs) 与通用引擎 [EraEngine.cs](../src/EraScript/Runtime/EraEngine.cs)，官方内置 **4 套**即插即用沙箱后端：

- **[LuaCSharpBackend.cs](../src/EraScript.Runtime/LuaCSharpBackend.cs)**（`Lua 5.2`，纯 C# 零原生 DLL，原生支持脚本侧零 `await` 异步挂起）
- **[NLuaBackend.cs](../src/EraScript.Runtime.NLua/NLuaBackend.cs)**（`Lua 5.4`，原生 C Lua 5.4，自动剥离全部内置标准库，保留零内置库沙箱）
- **[MoonSharpBackend.cs](../src/EraScript.Runtime.MoonSharp/MoonSharpBackend.cs)**（`Lua 5.2 / 5.1`，纯 C# `CoreModules.None` 裸机沙箱）
- **[NuLuaBackend.cs](../src/EraScript.Runtime.NuLua/NuLuaBackend.cs)**（`Lua 5.4 / Luau`，纯 C# 异步挂起沙箱）

---

## 15. 核心语言与运行时增强特性（大规模工程底座）

1. **`match` 上下文语法与 O(1) 常量跳表优化**（[EraParser.cs](../src/EraScript/Parsing/EraParser.cs)、[LuaEmitter.cs](../src/EraScript/CodeGen/LuaEmitter.cs)）：
   - 支持 `match (#complete)? (x) { pat => expr, ... }` 表达式与 `match (#complete)? (x) { case pat: ... }` 语句（上下文敏感，`match` 仍可作为变量/函数名使用）。
   - 对 4 个及以上纯常量键且无守卫/`#through` 的 `switch`/`match`，编译器自动降级为 O(1) Lua 常量查表/跳表，替代线性 `elseif` 链。
2. **原生可变参数（`...args: T[]`）与函数级静态局部变量（`static let`）**：
   - 支持在函数、类方法、接口方法及箭头函数末尾声明 `...args: T[]`（位置/默认值校验 `ERA227`，元素类型校验 `ERA204`），全目标编译为 `...` + `local args = { ... }`。
   - 支持在函数与类方法内声明 `static let` / `static const`，由编译器提升至外层模块私有槽并带首次调用惰性初始化保护，跨调用持久且兼容词法遮蔽。
3. **Lua 200 局部变量自动溢出保护（`LocalSpillThreshold`）**：
   - 当函数或顶层脚本声明的局部变量数量超过 `EraEmitOptions.LocalSpillThreshold`（默认 `150`）时，自动分配单张 `__era_locals` 表承载溢出变量，彻底规避 Lua 5.1–5.4 VM 的 200 局部变量硬上限。
4. **SourceMap Unicode 标识符反向还原**（[SourceMap.cs](../src/EraScript/CodeGen/SourceMap.cs)）：
   - 自动记录 `_u_xxxx` 混淆名到原始中文/Unicode 标识符的映射，运行期报错时同时还原 `.ers` 精确行号与原始变量名。
5. **`.erc` 零关键字化、目录级自动默认与 Schema 自动导出**（[ErcXmakeDesugarer.cs](../src/EraScript/Parsing/ErcXmakeDesugarer.cs)、[HostTypeCatalog.ConfigSchema.cs](../src/EraScript/Semantics/HostTypeCatalog.ConfigSchema.cs)、[EraWorkspace.ConfigDefaults.cs](../src/EraScript/Workspace/EraWorkspace.ConfigDefaults.cs)）：
   - 词法层无 `.erc` 专属关键字（`game`/`chara`/`talent`/`flag`/`item`/`location`/`include`/`defaults` 均为普通 `Identifier`），零变量名/DSL 冲突；
   - 目录级 `_defaults.erc` / `defaults.erc` 自动按祖先 → 子目录静态合并（支持 `defaults("chara")` 按实体类型限定与 `no_auto_defaults()` 显式阻断）；
   - `HostTypeCatalog.RegisterConfigSchema` 自动合并 `defaults`、`extends("base_key")` 与文件级 `const`，导出强类型全局注册表（`Game` / `Flags` / `Items` / `Locations` / `Charas` / `Talents`）、同步 `flag` 至 `FlagBag`（`world.flags.<key>`）并保留角色专属 `expressions` 白名单；工作区级检查重复实体键/ID（`ERA228`）与断链引用（`ERA229`）。
6. **一等 `Result<T, E>` 类型与零标准库原语**（[EraRuntimeBootstrap.cs](../src/EraScript/Runtime/EraRuntimeBootstrap.cs)）：
   - 内建 `Result<T, E>`（省略 `E` 默认 `string`）与 `Ok(v)` / `Err(e)` 构造器，提供 `.is_ok` / `.is_err` / `.value` / `.error` / `.unwrap()` / `.unwrap_or(fallback)` / `.map(fn)` / `.map_err(fn)` / `.and_then(fn)`，跨全部 VM 后端一致可用。
7. **一等交互挂起与阶段状态机原语（`EraFlowController`）与工作台体检（`EraWorkspace.CheckAsync`）**：
   - `EraRuntime.UseFlow()` / `EraEngine.UseFlow()` 注入强类型 `Flow` 模块（`Flow.suspend` / `Flow.transition` / `Flow.current_stage`），配合 `RunStageLoopAsync(...)` 实现后端无关的异步挂起/恢复与跨栈阶段切换（[EraFlowPrimitives.cs](../src/EraScript/Runtime/EraFlowPrimitives.cs)）。
   - `EraWorkspace.CheckAsync()` 执行全量不落盘静态校验并产出结构化 `EraWorkspaceCheckReport`（文件通过率、按诊断码统计、导出符号数与配置 Schema 统计）。
8. **单一职责（SRP）编译器与工具链模块化架构**：
   - `EraParser` / `ErcXmakeDesugarer` / `EraParser.Recovery`、`ErkKojoParser` / `Directives` / `Scanning`、`EraType` / `HostTypeCatalog` / `ConfigSchema`、`EraTypeChecker`（Core / Declarations / Statements / Expressions / Calls / Configs）、`LuaEmitter`（Core / Declarations / Statements / Expressions）、`EraWorkspace`（Models / Core / Dependencies / ConfigDefaults）、`LuaAnnotationLoader`（Core / Inference / SyntaxUtils）、`EraLspFeatures` & `EraLspWorkspace` 均按单一职责拆分为低耦合模块，`EraRuntimeHelpers` 与 `EraGrammarSpec` 统一收敛跨运行时与三端高亮单点真源。
