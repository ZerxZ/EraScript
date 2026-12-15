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
2. **实用类型推导与静态校验**：编译器可推导局部变量、返回值和对象字段的类型；结合 Roslyn 源生成的 `HostTypeCatalog`，编译期直接抓出拼错的属性名、角色表情名、素質名、枚举遗漏与空引用风险。
3. **零 `await` 线性演出 + 可插拔多 Lua VM**：默认搭载纯 C# `LuaCSharp` 裸机（原生 `async ValueTask` 挂起），同时通过 `IEraLuaBackend` 原生兼容 `NLua (C Lua 5.4)`、`MoonSharp` 等多种运行时，且全部强制零 Lua 内置标准库沙箱。
4. **AST 原生驱动多格式本地化**：直接从 AST 精准提取台词、选项与配置文本为 ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot CSV，并自动校验 `{placeholder}` 与 `[tag]` 完整性。
5. **纯 C# 14 实现，单点真源**：借助 `Pidgin` 解析组合子与 `EraScript.Generators` Roslyn 增量源生成器，零外部 Node.js / C++ 编译器依赖，支持增量编译与热重载。

### 1.2 编译器边界红线（防演变成造半年通用语言的坑）
- **纳入语言核心**：基础标量/集合/可空/`Result<T, E>` 类型、双向局部类型推导、`function` 与短箭头、装饰器风格 `@Attribute` 声明特性、**轻量无深继承 `class`（主构造函数、`partial class`、`public`/`private`/`readonly`、`static`、`get` 计算属性）+ 不可变 `record` + 纯编译期 `interface`**、控制流、纯 Xmake 声明式 `.erc` 数据块（`game`/`chara`/`talent`/`flag`/`item`/`location`）、演出直呼与句内标签。
- **严禁塞入语言核心**：多层 `extends` 类继承链（`virtual`/`override`/`abstract`/`protected`/`super`）、复杂用户泛型体操、宏与元编程、运算符重载、底层 IO/线程原语；**不向脚本暴露 Lua 内置标准库**（`os`/`io`/`string`/`table`/`math`/`debug`/`package` 等），所有标准库与重度算法统一由 C# (.NET 10) 按 Opt-In 导出，沙箱边界和配额见 [Mod 指南](MODDING_AND_SECURITY.md)。

---

## 2. 语法全景预览

### 2.1 三文件独立分层（`.erc` 角色/配置 · `.erk` 口上 · `.ers` 通用脚本）

EraScript 原生按职责将源码拆分为三种独立文件，并由编译器与 `EraWorkspace` 静态保障边界：

| 文件后缀 | `EraFileKind` | 适用内容 | 编译期边界与自动能力 |
| :--- | :--- | :--- | :--- |
| **`.erc`** | `Config` | 6 种核心配置块 `game` / `chara` / `talent` / `flag` / `item` / `location` + `mod.erc` + `defaults(...)` / `no_auto_defaults()` / `includes(...)` / `extends(...)` / `enum` / `const` / `#assert` | **纯 Xmake 函数调用式 DSL**（已彻底废除旧关键字+花括号配置块，词法层零 `.erc` 专属关键字）；宿主用 `[EraConfig]` 声明自定义配置块、别名与字段，再调用生成的 `RegisterToCatalog`；禁止顶层脚本函数/口上运行语句（**`ERA217`**）；`EraWorkspace` 最先编译 `.erc` 并自动将 `talent`/`chara`/`flag` 同步到类型检查器白名单 |
| **`.erk`** | `Kojo` | `@TEXT` 具名静态台词、`@TALK` / `@EVENT` / `@COMMAND` / `@DAILY` + `@KOJO` 角色口上与演出钩子、对话分支、点号表情直呼与选项 | 统一采用 **`@` 前缀 + 全大写英文口上指令**（`@KOJO`、`@IF`/`@ELSEIF`/`@ELSE`、`@MATCH`/`@CASE`、`@RANDOM`、`@WHILE`、`@CALL`/`@JUMP`、`@CHOICE` + `[WHEN:/LOCK:/REASON:]`、`@DO`、`@RETURN`、`@IMPORT`），静态台词保留在编译结果中，演出钩子归一化为标准名称（`Talk`/`Event`/`Command` 等）；禁止声明静态配置块（**`ERA218`**）；位于 `kojo/<chara_key>/*.erk` 时自动绑定 `self`/`<chara_key>` 为 `Chara`，ParaTranz 自动生成 `kojo.<chara_key>.*` 词条键 |
| **`.ers`** | `Script` | 通用脚本逻辑、`export function`、`record`/`partial class`/`interface`/`enum`、`build.ers` 元编程构建与源码生成器 | 兼容标准 Lua 语法（合法可运行但**不推荐**，产出非阻塞 `ERA401` Info 提示）；位于 `.erc` 与 `.erk` 之间编译；禁止自定义 `<T>` 泛型与底层元表操作（**`ERA223`**）；启用 `StrictFileSeparation` 时禁止混入配置作用域与口上钩子（**`ERA219`**） |

### 2.2 静态配置与角色声明（`.erc` — 纯 Xmake DSL、精简 6 块、零词法关键字冲突、目录级 `_defaults.erc` 自动继承）

`.erc` 全面统一为 **Xmake 风格声明式 DSL**（旧式 `chara "key" { ... }` / `defaults { ... }` / `include "..."` 花括号与关键字语法已彻底移除），**词法层不将 `game`/`chara`/`talent`/`flag`/`item`/`location`/`includes`/`defaults` 设为关键字**，彻底避免与 `.ers` 变量/函数名或 DSL 函数调用冲突。文本字段由编译器自动按 `<kind>.<key>.<field>` 派生 i18n Key（含 `talent` 的 `labels` 字典），并在工作台编译期自动导出强类型全局 Schema（`Game`/`Flags`/`Items`/`Locations`/`Charas`/`Talents`）与跨实体一致性校验（重复键/ID 报 `ERA228`、悬空 `extends`/`relations`/`schedule`/`connections` 引用报 `ERA229`）：

- **目录级自动继承（Auto-Include Defaults）**：任意目录中放置 `_defaults.erc` 或 `defaults.erc`，同目录与所有子目录的 `.erc` 自动按 **祖先 → 子目录（由外向内）** 静态合并默认配置，无需在每个角色文件顶部重复写 `includes(...)`（亦可通过 `no_auto_defaults()` 显式阻断继承，或通过 `EraWorkspaceOptions.AutoIncludeConfigDefaults = false` 全局关闭）；
- **按实体类型限定默认**：支持 `defaults("chara")` / `defaults("item")`（可搭配可选的 `defaults_end()`），允许在根目录 `data/_defaults.erc` 统一声明多种实体的默认字段且互不污染； 宿主注册块别名后，`defaults("配方")` 与 `defaults(配方)` 都按主名称 `recipe` 匹配。其他位置的字符串值保留原文。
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

6 种内置核心块（`game` / `chara` / `talent` / `flag` / `item` / `location`，宿主可通过 `[EraConfig]` 扩展）推荐**按领域拆分独立文件或子目录**（如 `data/game.erc`、`data/talents.erc`、`data/flags.erc`、`data/items.erc`、`data/locations.erc`、`data/chara/*.erc`，大型项目亦可拆为 `data/items/*.erc` + `data/items/_defaults.erc`），用 `ws.AddDataDirectory("data")` 递归纳入这些文件：

```erc
// content/data/game.erc
game("starlight_cafe")
    set_name("星光咖啡馆")
    set_version("0.2.0")

// content/data/talents.erc
talent("cheerful")
    set_name("开朗")
talent("barista_ace")
    set_name("首席咖啡师")
talent("element")
    set_name("属性")
    set_kind("enum")
    set_values("light", "dark")
    set_labels({ light: "光", dark: "暗" })
talent("bravery")
    set_name("胆量")
    set_kind("graded")
    set_range(-1, 1)
    set_default(0)
    set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

// content/data/chara/leo.erc
chara("leo")
    set_id(1002)
    set_name("雷欧")

// content/data/locations.erc
location("counter")
    set_name("吧台")
location("terrace")
    set_name("露台")

// content/data/items.erc
item("latte")
    set_name("拿铁")

// content/data/flags.erc
flag("vip_guest")
    set_name("星光贵宾")
    set_scope("global")
    set_type("bool")
    set_default(false)
```

将以上三段按注释中的路径分成文件后，运行 `ers check content/data --strict` 可验证默认值和跨文件引用。只检查 `aria.erc` 会遗漏被引用的角色和素質。

#### 配置作用域和字段

`[EraConfig]` 将配置类型映射为 `ConfigDescriptor`。`ErcXmakeDesugarer` 通过 `HostTypeCatalog.ConfigDesugarCatalog` 查找作用域和字段。相邻实体、显式 `chara_end()` 等结束调用或文件末尾结束当前块。花括号仍可用于 `set_schedule({ morning: counter })` 这样的对象实参。

| 写法 | 含义 |
| --- | --- |
| `set_kind(graded)` | 字段标有 `Symbolic`，允许免引号符号值。普通文本仍写成字符串 |
| `set_tags(indoor, public)` / `add_tags(shop)` / `remove_tags(shop)` | 替换、追加或移除集合元素。以字段描述符支持的动词为准 |
| `set_range(-1, 1)` | `[EraConfigCompositeVerb]` 将两个位置参数分别写入 `min`、`max` |
| `set_schedule_slot(morning, counter)` | `[EraConfigMapVerb]` 更新 `schedule` 的单项 |
| `mod("festival_event")` | 由 `EraModManifest` 单独注册，清单交给 [Mod 加载器](MODDING_AND_SECURITY.md) 读取 |

`KeyOptional = false` 要求非空键。`AllowExtends = false` 禁止 `extends` 和 `inherit`。字段别名在去糖时映射到主键，`[EraRequired]`、`[EraRange]`、`[EraLength]` 和 `[EraElementRange]` 检查合并后的静态值。

强类型列表字段支持单值、多个位置实参和数组字面量。`set_` 替换，`add_` 保留原顺序和重复项，`remove_` 删除所有匹配的字面量。注册的数值字段、列表元素和映射值在编译时按 C# 类型检查字面量，越界报告 `ERA222`。只注册块名时，单值 `set_` 保持标量，后续追加会把原有字面量作为首项。具体类型见[生成器指南](GENERATORS_AND_LOCALIZATION.md)。

单文件编译和 `LoadConfigAsync` 允许 `extends` 引用同文件中稍后声明的同类实体。默认值只应用一次，随后依次合并各级父实体与当前实体。循环继承报告 `ERA229`。单文件中找不到的父实体会留给 `EraWorkspace` 解析，多文件项目应在工作台中检查缺失引用。

[内置声明](../src/EraScript/Config/EraBuiltInConfigs.cs) 定义六种配置，`RegisterConfigKind` 和 `RegisterConfigKindAliases` 仍可用于仅需注册名称的场景。静态注册表描述可访问字段，宿主仍需装载配置、提供角色实例和游戏状态。

### 2.3 现代 EraBasic 文本优先口上（`.erk` — 统一 `@` 全大写指令 + `aria.smile:` 点号表情）

#### 界面台词与演出共用一个文件

`.erc` 负责人物、场景引用和选项顺序。需要单独显示的问候、信件、题词或选项文案在 `.erk` 顶层用 `@TEXT` 声明。播放器按钩子进入 `@KOJO` 时只播放段落内的台词。

```erk
@TEXT greeting: 欢迎回来，{name}。

@TEXT
    letter.title: 回信
    letter.reply: 搭船去接你

@TEXT letter.note
    时间：下午三点。
    >
    > @小夏，记得带伞。

@EVENT("visit")
@KOJO visit_counter
    aria.smile: {#greeting}
    aria: 你在信里写了「{#letter.reply}」。
    @CHOICE "ship" {#letter.reply}
        aria.happy: 那就码头见！
```

- 一个文件可以只含 `@TEXT`，也可以与演出交错。键由一个或多个标识符以点连接，大小写敏感，文件内唯一。跨文件查找由宿主按路径或场景 ID 区分。
- 单行写 `@TEXT 键: 正文`。同一页有多项短文案时，单独写一行 `@TEXT`，在下方用相同缩进每行写一项。第一个半角或全角冒号分开键和正文，正文内的冒号原样保留。
- 多行写 `@TEXT 键`，在下方缩进正文。去掉每行首尾空白后以 `\n` 连接。空白和注释行略过，单独的 `>` 保留一行空白。用 `> @...`、`> //...` 或 `> >...` 显示特殊前缀。
- 正文中的冒号、`{name}` 和 `${expr}` 都是原文。宿主负责替换占位符。需要脚本插值、随机选择、表情或动作时写入 `@KOJO`。
- 台词、旁白、`@CHOICE` 标签和 `REASON` 字符串可用 `{#键}` 引用同一文件的文案。声明可写在引用之后。写 `\{#letter.reply}` 显示引用本身。编译器只展开一次，静态正文中的 `{#...}` 和 `${...}` 都不会再求值。插入台词的节奏标签仍由播放器处理。
- 每个键对应一个 `KojoTextDecl` 和一条翻译词条。声明本身不产生发言。引用处的译文保留 `{#键}`，编译生成的脚本使用引用的实际正文。修改原文后重新编译这个文件即可。
- 非法键、未知引用、重复声明、缺少正文、分组缩进不一致、嵌套声明或多行块中未转义的 `@` 指令报 `ERA100`。

#### 同一角色连续发言

角色名和表情只写一次。把台词缩进到下一层，每行分别播放、记录、提取翻译。下面的梅说了四句，其中第三句临时换成 `happy`，第四句恢复 `smile`。

```erk
@TALK
@KOJO station
    mei.smile:
        我还以为你赶不上了。
        给你留了靠窗的位置。
        .happy: 看，车来了！
        > 汽笛声从远处传来。
        走吧。
    两人跑上了站台。
    joe: 等等我！
```

- `mei:` 使用默认表情 `normal`。英文冒号和中文冒号都可以。只说一句时，照旧写 `mei.smile: 欢迎回来。`。
- 块内 `.happy: 台词` 只改本句的表情。连续几句换表情时，单写 `.happy:` 并再缩进一级。块外的 `.happy:` 仍然指向 `self`，不会沿用上一位角色。
- 空行、注释和演出指令不切换角色。`@IF` 与 `@CHOICE` 的正文继承外层发言人。`>` 引出一行旁白。块内的 `时间：九点` 整行都是台词，换人时将新角色退回到与 `mei.smile:` 相同的缩进。
- 冒号后留空时必须有缩进正文，否则报告 `ERA100`。角色行本身不播放，也不占翻译词条。多行合成一条静态文本时用顶层 `@TEXT`。


#### 合说、段落复用与条件选项

```erk
@TALK
@KOJO arrival
    @CALL welcome
    @CHOICE "ship" 乘船 [LOCK: mei.favor < 20, REASON: "需要 20 点好感"]
        @JUMP sail
    @CHOICE "walk" 步行
        mei: 我来带路。
    @CHOICE "secret" 走密道 [WHEN: world.flags.has_secret]
        lin: 跟我来。

@KOJO welcome
    mei,lin.smile:
        欢迎回来！ [ID: station.welcome, AS: 接站的两人]
        .normal: 请保管好车票。 [LOG: false]

@KOJO sail
    lin: 开船了！
```

- 合说用逗号或中文逗号分隔角色。各角色共享表情、语音和节奏，每行只播放、翻译一次。可以单写一行，也能像上例一样缩进。角色重复报 `ERA100`。编译器对已登记的角色逐一检查表情，宿主负责核对实际名单。
- `@CALL welcome` 执行完后回到选项，子段返回 `false` 也会继续。`@JUMP sail` 直接用目标段的结果结束当前段。两者都能调用同文件后文的段落，参数写作 `@CALL greet("星")`，对应 `@KOJO greet(name: string)`。只有挂上钩子的段落才参与事件调度。
- 连续同级 `@CHOICE` 组成一组，省略 ID 时按原始次序生成 `choice_1`、`choice_2` 等。`WHEN` 为假时选项从传给 `ask` 的列表移除。`LOCK` 为真时仍可展示 `REASON`，但不可选。所有条件只求值一次，没有可选项时跳过 `ask`。宿主返回隐藏、锁定、未知 ID 或空值都不会执行分支，剧情从整组之后继续。
- **宿主迁移**　根据选项的 `id` 返回结果。筛选后数组下标会变化。手写脚本直接调用 `ask(...)` 的行为由宿主决定。


#### 台词 ID、配音与句内节奏

```erk
@TALK
@KOJO station
    mei.smile:
        等等[WAIT 0.4]，还有票。[-]给你。 [ID: station.ticket, SPEED: 1.2]
        我们走吧。[>] [ID: station.leave, VOICE: mei/leave_02]
```

每行依然只发言一次。末尾用空格隔开一组方括号，参数之间用逗号分隔。参数只读字面量，不执行脚本。`@TEXT` 和旁白不解析这些参数。

| 参数 | 默认行为 | 显式写法 |
|---|---|---|
| `ID` | 翻译键按角色、表情和正文计算哈希 | `ID: station.ticket` 在文件内唯一，允许字母、数字、点、下划线和短横线。编辑台词、换表情或改段落名时保持翻译键稳定 |
| `VOICE` | 播放器以 `ID` 为候选语音键，无 ID 时跳过配音 | `VOICE: mei/leave_02` 覆盖本句的语音键。资源名含空格时加双引号 |
| `SPEED` | `1` 倍 | `SPEED: 1.2` 设置正数文字显示倍率，计时器仍以秒计 |
| `AUTO` | 句尾等待确认 | `AUTO: true` 跳过默认句尾确认，句中的显式等待仍生效 |
| `AS` | 由宿主解析角色名，合说默认用顿号连接 | `AS: 两人` 只改变本句显示称呼，含空格时加双引号 |
| `LOG` | `true` | `LOG: false` 让接入回看的宿主略过本句。仍正常播放、提取翻译并保留 `SayHistory` |

[播放器](../src/EraScript/Kojo/Playback/EraDialoguePlayer.cs)默认在句尾等一次确认。上例第一句先等 0.4 秒，显示到「还有票。」后等玩家确认，再显示「给你。」并等玩家翻页。第二句显示完便自动继续。

| 写法 | 播放行为 |
|---|---|
| `[-]` 或 `[PAUSE]` | 等一次玩家确认。句末已有确认时不会再补一次。`[wait]` 也表示确认 |
| `[WAIT 0.25]` | 等待指定秒数，和显示倍率无关。`[WAIT 0]` 不拆分文字，也不等待 |
| `[>]` | 放在正文末尾、参数组之前，省略默认的句尾确认。放在句中不显示，也不改变句尾行为 |
| `[br]`、`[clear]` | 分别换行、请求清屏 |

`等我[-]一下。[>]` 只在「等我」之后等一次。`[>]` 和 `AUTO: true` 都不会取消显式确认或定时等待。已注册的其他标签交给宿主处理，未知标签原样显示。标签保留在整句翻译和 `SayHistory` 中，译者可以按语言调整位置。行末参数只进入发言选项。只需展示正文时读取 `plan.VisibleText`。

**旧稿迁移**　这次直接切换语义。要保留旧效果，先把旧 `[-]` 改成 `[WAIT 0.25]`，再把旧 `[>]` 改成 `[-]` 或 `[PAUSE]`。译文中的标签也要一起改。静态 `@TEXT` 文案按字面读取。

只有第一个键为已注册的台词参数，才会识别整个尾块。重复键、非法值、重复 ID、已识别块中的未知键报告 `ERA100`。使用可选播放器时，写 `\[PAUSE\]` 或 `\[ID: intro\]` 可原样显示方括号内容。转义符保留在原始台词，播放时去掉。单独的 `@VOICE` 和 `@WAIT` 仍然是舞台命令。行内标记不会调用 Lua。接入过程见 [C# 指南](CSHARP_INTEROP.md)。


#### 演出段落与控制流

`.erk` 由独立前端 **`ErkKojoParser`** 解析为标准 EraScript AST，内置指令与钩子的推荐拼写采用 **`@` 前缀 + 全大写英文**，清晰隔离控制流与任意语种台词，支持 `//` 单行注释与 `/* ... */` 块注释：
- **口上段落头与目录自动绑定**：`@TALK(PRIORITY: 250, ONCE: true)` + `@KOJO first_meet`；位于 `kojo/<chara_key>/*.erk` 时自动将 `self` 与 `<chara_key>` 绑定为该角色的强类型对象（含专属 `expressions` 白名单），并自动派生 `kojo.<chara_key>.*` 本地化键；
- **零引号台词、点号表情与 `${expr}` 插值**：发言块外的纯文本行作为旁白输出（`> 文本` 可显式转义以 `@` 或含冒号开头的纯旁白）；`alice.surprised: 台词` / `rival.smirk：台词`（兼容中英文冒号）、`.smile: 省略角色直呼`、`alice: 默认表情`；可翻译台词推荐 `{placeholder}` 命名占位符。`${expr}` 实时插值可能触发 `ERA301`，使 `ers check --strict` 失败。
- **完整控制流与演出指令**：
  - `@IF` / `@ELSEIF` / `@ELSE` 条件分支；
  - `@MATCH expr` / `@CASE pat` 多路分支；
  - `@RANDOM` 下用 `@CASE [WEIGHT: n]` 定义带权重的分支；
  - `@WHILE cond` / `@BREAK` / `@CONTINUE` 循环控制；
  - `@CALL section(args)`（调用子口上段）与 `@JUMP section(args)`（尾跳转并直接返回）；
  - `@CHOICE ["id"] 选项文本 [WHEN: ..., LOCK: ..., REASON: "..."]`（静态校验重复选项 ID `ERA228` 与元数据布尔/字符串类型 `ERA204`）；
  - `@DO 语句` / `@DO { ... }` 嵌入标准 `.ers` 代码、`@RETURN`、`@IMPORT`；
- **完整静态校验**：写错表情（`alice.smiel: ...`）报 `ERA206`、写错素質（`@IF alice.talents.lovre`）报 `ERA207`、混写静态配置块报 `ERA218`，全部精确指向 `.erk` 真实行号！

```erk
// content/kojo/alice/daily_talk.erk
@TALK(PRIORITY: 250, ONCE: true)
@KOJO first_meet
    @TRANS "fade", { time: 1.5, clear_chars: true, bg: "night_street", fx: "rain" }
    @BGM "night_theme"

    夜色降临，街道外下起了细雨。
    > 时间: 晚上九点，街灯刚刚亮起。
    alice.surprised: 咦？[WAIT 0.25]你这么晚还在这里吗？
    rival.smirk：哼，[shake]别浪费时间了。

    @MATCH world.slot
        @CASE "morning"
            .smile: 早安，{player}！
        @CASE "evening"
            .blush: 晚安，{player}！

    @RANDOM
        @CASE [WEIGHT: 3]
            .happy: 今天天气真不错！
        @CASE [WEIGHT: 1]
            .excited: 难得的稀有台词！

    @CHOICE "solo" 独自迎战
        @DO world.dp += 100
    @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
        alice.happy: 让我们并肩作战吧！
        @DO alice.favor += 15

```

#### 钩子、演出命令与控制流

`[EraKojoHook]` 描述段落特性，`@TALK` 在 AST 中对应 `Talk`，`@KOJO` 声明段落函数。`[EraKojoHookParam]` 可指定位置或命名参数。`@KOJO` 写到段尾时自动完成。`@IF`、`@CHOICE` 等分支走完后继续执行外层剧情。

| 剧本写法 | 行为 |
|---|---|
| 段末不写返回指令 | 自然结束，返回 `true` |
| `@RETURN` | 提前结束当前段落，返回 `true` |
| `@RETURN false` | 提前结束，允许按优先级继续尝试其他钩子 |
| `@RETURN 表达式` | 返回表达式的值，已有的 `@RETURN true` 仍然有效 |
| `@CALL helper` / `@JUMP outro` | 前者在被调用段落结束后继续，后者将目标段落的结果直接返回 |

**旧剧本迁移**。当宿主设置 `stopOnHandled: true` 时，首个返回 `true` 的处理器会结束本轮调度。以前依赖空返回值继续分发的段落请显式写 `@RETURN false`。默认的 `stopOnHandled: false` 仍会执行其余符合条件的钩子。`.ers` 函数、`@DO` 内原生 `return` 和文件级 `@TEXT` 的语义保持不变。

`[EraKojoLibrary]` 汇集命令与元数据。`@BGM "night_theme"` 和 `@DO bgm("night_theme")` 调用同一个宿主函数。`@TRANS`、`@TOAST`、`@BG`、`@BGM`、`@SE`、`@SFX`、`@CAMERA_ZOOM` 的内置声明提供语法与签名信息，具体演出由宿主实现。逻辑分支和循环使用 `[EraKojoControlDirective]` 对应的解析规则。上例还依赖 `alice`、`rival`、`world`、台词与选项处理器。

[内置口上声明](../src/EraScript/Kojo/EraBuiltInKojo.cs) 也定义选项元数据和节奏标签。宿主可为钩子和命令添加多语言别名，通过 `[EraKojoMetaKey]` 扩展选项数据，通过 `[EraKojoPacingTag]` 声明行内标记。参见[自定义配方与演出示例](GENERATORS_AND_LOCALIZATION.md)。

#### 按需接入的舞台指令

以下组件由宿主实现，按需安装。`@TEXT` 声明可供界面读取或剧本引用，`@TITLE` 和 `@CAPTION` 会随演出执行。

```erk
@EVENT("arrival")
@KOJO at_station
    @TITLE 第一幕 归途
    @SHOW mei smile left
    @VOICE arrive_01
    mei.smile: 终于等到你了。
    @WAIT 0.5
    @STOP_VOICE
    @CAPTION 三天后，旧车站。
    @PAUSE
    @CLEAR
    @HIDE mei
```

| 组件 | 写法 | 宿主职责 |
|---|---|---|
| [人物](../src/EraScript/Kojo/Stage/EraCastCommands.cs) | `@SHOW mei smile left`、`@HIDE mei`、`@HIDE_ALL` | 按角色 ID 登场或退场。表情和站位可依次省略 |
| [字幕](../src/EraScript/Kojo/Stage/EraCaptionCommands.cs) | `@TITLE 第一幕`、`@CAPTION 三天后`、`@CLEAR` | 标题和字幕按整行提取翻译。清空当前对话框时保留角色和历史 |
| [节奏](../src/EraScript/Kojo/Stage/EraPacingCommands.cs) | `@WAIT 0.5`、`@PAUSE` | 按秒停顿或等待玩家确认。计时、跳过和取消由宿主控制 |
| [声音](../src/EraScript/Kojo/Stage/EraAudioCommands.cs) | `@VOICE arrive_01`、`@STOP_VOICE`、`@STOP_BGM` | 解析语音资源 ID，控制语音及背景音乐 |

`@SHOW`、`@HIDE` 和 `@VOICE` 的名称用空白分隔。`@TITLE` 和 `@CAPTION` 后的空格引出整行原文，保留标点、引号和占位符。需要传入脚本表达式时，在指令后紧接括号，如 `@SHOW("mei", mood, "left")`。站位与资源 ID 由项目自行定义。未安装组件的宿主无法执行对应命令。详见 [C# 安装与异步等待](CSHARP_INTEROP.md)。

### 2.4 现代 C# + 现代 JavaScript/TS 核心特性融合

下表展示 C# 与 JavaScript 风格的写法。编译器根据 `LuaTarget` 选择对应的 Lua 语法。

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
| **Jai** | **`using` 引入成员** | `using dmg; smile("早安！"); favor += 5` | 在当前作用域内直接访问已知成员，名称冲突报 `ERA209` |
| **YueScript 精华** | **零闭包列表推导 `[expr for x of xs if cond]`** | `let names = [c.call_name for c of party if c.stamina >= 200]` | 编译为单趟原生 Lua `for` 循环，零闭包与中间表分配 |
| **YueScript 精华** | **`if` / `switch` 皆表达式** | `let dp = if (res.player_won) { 300 } else { 100 }` | 分支直接产出值，减少先声明空变量再赋值的样板 |

> **字符串与本地化分工约定**：
> - 面向玩家的台词与配置文本使用双引号 `"..."` + `{player}` 命名占位符（由 AST 自动抽取到 **ParaTranz JSON**）；
> - 反引号模板字符串 `` `turn=${res.turns}` `` 仅用于内部日志、调试信息或非翻译动态 Key 拼装（编译器若在 `dmg.smile(...)` 等演出调用里检测到模板字符串，可给出本地化提示警告！）。

#### 综合语法示例

下例使用游戏目录中的 `Chara` 类型。宿主负责提供角色数据，并安装用于显示调试信息的 `debug_log`。

```ers
// content/scripts/lib/duel_eval.ers
export record DuelResult(player_won: bool, turns: int, surrendered: bool)

export record DuelBonus(dp: int, favor: int, rank: string)

export function evaluate_duel(res: DuelResult, partner: Chara?, is_night: bool): DuelBonus {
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
    return is_night ? result with { dp: result.dp + 50 } : result
}

// 集合链式操作 + 倒数索引
export function pick_ready_partners(all: Chara[]): Chara[] {
    let ready = all
        .filter(c => c.stamina >= 200)
        .sort_by(c => -c.favor)

    let top = ready[0..3]
    let best = top[^1]
    debug_log(`候选人数=${ready.length}, 末位=${best?.call_name ?? "无"}`)
    return top
}
```

### 2.5 类、记录与接口声明（现代 C# 主构造函数风格，零深继承负担）

统一采用 **组合优于继承** 的三件套分工：`record` 管不可变数据、`class` 管可变状态与行为、`interface` 管纯编译期契约（零运行时产物）：

```ers
// content/scripts/lib/tracker.ers
// 纯编译期接口（编译至 Lua 后完全擦除）
export interface ISessionSummary {
    summary(): string
}

// C# 12+ 风格主构造函数类（推荐主写法，同时兼容显式 constructor）
export class DuelTracker(
    public readonly opponent: Chara,
    public turns: int = 0,
) : ISessionSummary {
    private stolen_cards: int[] = []

    // 计算属性，不带参数列表
    public get is_quick_win: bool => this.turns <= 3

    // 实例方法用点号调用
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

export function track_turn(opponent: Chara): string {
    let tracker = new DuelTracker(opponent)
    tracker.turns += 1
    let detached = tracker.record_steal  // 保存方法时绑定接收者
    detached(42)
    return tracker.summary()
}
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
| **C# 宿主类型** | `Chara`、`World`（及宿主外部注册的自定义类型） | 宿主可用 `[EraHostType]` 生成绑定，调用 `RegisterToCatalog` 注册脚本可见类型 |

### 3.2 渐进式推导与零类型体操护栏（动态语言优势 + 静态语言提示）
1. **所有类型标注完全非强制**：
   - 变量 `let x = 10` → `int`；`record Reward(dp = 100, rank = "A")` → 自动从默认值推导字段类型；`class Counter(public count = 0)` → 字段、getter 与方法返回值全部自动推导；
   - **无标注多态函数按调用点特化推导**：写 `function wrap(x) { return { item: x } }` 时，调用 `wrap(dmg)` 自动推导出 `{ item: Chara }`（拼错表情立即报 `ERA206`），调用 `wrap(42)` 自动推导出 `{ item: int }`；
   - **对象字面量结构推导 + 动态扩展**：`let bag = { hp: 100 }; bag.mp = 50` 自动扩展形状为 `{ hp: int, mp: int }`；若读取未声明属性 `bag.hpp`，触发**非阻塞静态提示警告 `ERA214`**（列出已知属性），不阻断动态脚本运行。
2. **内建容器 + 禁止自定义泛型体操（`ERA223`）**：
   - 内建提供零开销容器 `T[]`、`T?`、`Map<K, V>`（整数键不发生 Lua `+1` 偏移）、`StringBuilder` 与零异常 `Result<T, E>`（`Ok(v)` / `Err(e)` / `expr?`）；
   - 为确保游戏与剧情脚本长期高可读性，编译器**明确禁止自定义泛型 `<T>` 函数/类/记录/接口声明以及 `setmetatable`/`getmetatable`/`rawget`/`rawset`/`typeof`/`keyof` 等底层元表反射操作（`ERA223`）**，统一使用具名 `interface`、无标注调用点特化或 `partial class` 源代码生成器替代类型黑魔法。
3. **上下文反向推导与控制流窄化**：
   - 宿主用 `[EraKojoHook("CUSTOM_HOOK", CanonicalName = "CustomHook", DefaultContextTypeName = "CustomContext")]` 描述钩子，并注册 `CustomContext` 类型和钩子描述符。`.erk` 可据此推导隐式 `ctx` 的类型，实参由调用方提供；
   - `if (c is null) return`（含顶层语句与函数体内）自动把后续作用域中的 `c` 窄化为非空类型；
   - 编译结果 `EraCompileResult.TypeInfo` 直接暴露 `TopLevelSymbols`、`Functions`、`ExprTypes` 与 `TypeHints`（`InferredTypeHint`），为 IDE Inlay Hints 与悬停提示提供完整静态元数据。

---

## 4. 编译器与运行时架构

```mermaid
flowchart LR
    ERS[".ers"] --> P["EraLexer + EraParser"]
    ERC[".erc"] --> P
    P -->|.erc| D["ErcXmakeDesugarer"]
    D --> AST["EraScriptFile"]
    P -->|.ers| AST
    ERK[".erk"] --> K["ErkKojoParser"]
    K --> AST
    CAT["HostTypeCatalog"] --> D
    CAT --> K
    CAT --> CHECK["EraTypeChecker"]
    AST --> CHECK
    CHECK --> I18N["ParaTranzExtractor"]
    CHECK --> EMIT["LuaEmitter"]
    EMIT --> OUT["Lua + EraSourceMap"]
```

### 4.1 解析、去糖和类型检查

[EraParser](../src/EraScript/Parsing/EraParser.cs) 在带源码位置的 `EraToken` 上使用 Pidgin 解析表达式和声明。`.erc` 的作用域、字段操作和别名由 [ErcXmakeDesugarer](../src/EraScript/Parsing/ErcXmakeDesugarer.cs) 识别。`.erk` 使用 [ErkKojoParser](../src/EraScript/Parsing/ErkKojoParser.cs) 处理缩进、台词和指令。两条路径都读取编译器目录中的描述符。

新增一种配置或演出动作时，先用 [Roslyn 生成器](GENERATORS_AND_LOCALIZATION.md) 声明其参数和别名，再向每个消费它的 `HostTypeCatalog` 注册。处理新语法结构时才需要扩展解析器。`EraWorkspace` 汇总配置，供类型检查器校验角色、表情和跨文件引用。

### 4.2 宿主运行时与调试

- **选择运行时**。独立脚本可用 `EraRuntime.CreateStandalone()`，它默认启用 C# 的 `CoreStd`。传入 `useCoreStd: false` 可关闭。指定 VM 时使用 `EraEngine` 和 `IEraLuaBackend`，先按[后端支持范围](BACKENDS_AND_TARGETS.md)选择编译目标。
- **提供能力**。`EraRuntimeBootstrap` 提供编译器生成代码使用的内部函数。宿主按需安装模块、全局函数和演出命令。读取 `.luarc.json` 或生成 Lua 注解只影响静态信息。`[EraSerializable]` 单独生成 `IEraFormatter<T>` 及其注册代码。
- **等待玩家输入**。[EraCoroutineScheduler](../src/EraScript/Runtime/EraCoroutineScheduler.cs) 的 `Suspend<T>` 返回一次性续体。`TryResume`、`TryCancel` 和 `TryFault` 中只有首次结算成功。`AwaitAsync<TState, TResult>` 可显式传入回调状态。释放调度器时 `DisposalToken` 触发取消。
- **调试和分发**。宿主为 `EraDebugger` 注册源码映射并调用 `OnLineAsync` 上报执行位置，`EraDapSession` 处理客户端请求。`.erabundle` 打包生成的 Lua 源码和映射，加载时由目标 VM 处理 Lua。详见[调试与打包](LSP_AND_DEBUGGER.md)。

### 4.3 关键编译降级规则（EraScript → 多目标标准 Lua）

下表简化了临时变量名与函数包装。确切输出见 [LuaEmitter 的表达式实现](../src/EraScript/CodeGen/LuaEmitter.Expressions.cs)和[语句实现](../src/EraScript/CodeGen/LuaEmitter.Statements.cs)。

| EraScript 源码 | 编译出的 Lua | 关键语义保障 |
| :--- | :--- | :--- |
| `let x = 10` / `const y = 20` | `local x = 10` / `local y = 20`（Lua 5.4 为 `local y <const> = 20`） | `const` 重赋值在 TypeChecker 期直接报编译错 |
| `a != b` / `a && b` / `!x` | `a ~= b` / `a and b` / `not x` | 完整遵循 C#/JS 运算符优先级 |
| `a += b` | `a = a + b`（Luau 为原生 `a += b`） | 展开时左值可能重复求值，有副作用的下标应先存入局部变量 |
| `a?.b` / `fn?.(x)` | `__era_opt(a, "b")` / `__era_opt_call(fn, x)` | 接收者为空时返回 `nil`，调用实参仍会先求值 |
| `a ?? b` / `a ??= b` | `__era_coalesce(a, b)` / `if a == nil then a = b end` | `false ?? true` 保留 `false`。`??` 的两个参数都会求值，`??=` 仅在左值为空时计算右侧 |
| `x switch { ... }` | `if / elseif / else` 链或常量查表 | 零运行时模式解析开销，编译期检查通配 `_` 或 `#complete` 穷尽 |
| `record R(...)` / `r with { k: v }` | 构造表 / `__era_with(r, { k = v })` | 浅拷贝并覆盖指定字段，嵌套表仍可共享 |
| `class C(...)` / `obj.method(x)` / `let f = obj.method` | 共享元表类 / `obj:method(x)` / `function(...) return obj:method(...) end` | 类实例方法用 `.` 调用，取出方法作为回调时保留接收者 |
| `interface I { ... }` | *(完全擦除，0 字节输出)* | 仅在 `TypeChecker` 阶段做结构化/显式契约校验 |
| `const { a, b } = obj` / `[...xs, y]` | `local a, b = obj.a, obj.b` / `__era_spread_array(...)` | 解构与展开编译为直观局部赋值与轻辅助函数 |
| `arr[i]` / `arr[^1]` / `arr[a..b]` | `arr[(i) + 1]` / `__era_index_end(arr, 1)` / `__era_slice(arr, a, b)` | 统一 0-based 索引与 C# 范围语义，Emitter 自动转换（`Map<K, V>` 整数键不 `+1`） |
| `arr.filter(fn).map(fn)` | `__era_map(__era_filter(arr, fn), fn)` | 数组链式操作依次调用内部辅助函数 |
| `x \|> f(a) \|> g()` | `g(f(x, a))` | 编译期零开销静态展开，不产生任何运行时包装 |
| `50 <= x < 200` | `local _t = x; (50 <= _t and _t < 200)` | 链式比较保证中间表达式仅求值一次 |
| `x in [1, 2, 3]` | `x == 1 or x == 2 or x == 3`（变量集合走 `__era_in`） | 常量列表零临时表分配 |
| `using dmg; favor += 5` | `local _u = dmg; _u.favor = _u.favor + 5` | `using` 绑定一次目标，后续成员访问使用该局部变量 |
| `[c.name for c of xs if c.ok]` | `for _, c in __era_iter(xs) do if c.ok then _r[#_r+1] = c.name end end` | 在立即调用的函数中构建并返回结果数组 |
| `import { f } from "./m.ers"` | `local _m = __era_import("./m.ers"); local f = _m.f` | 隔离模块作用域，编译期检测循环依赖 |
| `cond ? a : b` | `(function() if cond then return a else return b end end)()`（Luau 为 `(if cond then a else b)`） | 同样避免 `a == false` 时 Lua `and/or` 误判 |
| `for (let x of arr)` | `for _, x in __era_iter(arr) do ... end` | 使用内部迭代器遍历 |
| `dmg.smile("你好")` | `__era_say(dmg, "smile", "你好")` | 类型检查器确认角色表情，宿主处理台词，本地化词条由 AST 另行提取 |
| `@Talk(priority: 250) function first_meet() { ... }` | `local function first_meet() ... end; __era_register_hook("Talk", "first_meet", { priority = 250 }, first_meet)` | 对接 宿主的钩子注册与分发，同时保留函数名供 ParaTranz / `once` / 调试器使用 |

### 4.4 SourceMap 与诊断体验

解析器可在声明或语句边界恢复，并在一次编译中返回多条诊断。`EraCompileResult` 保留诊断、AST、类型信息和生成结果。执行前先检查 `Success`。

[EraSourceMap](../src/EraScript/CodeGen/SourceMap.cs) 将 Lua 行号映射到原始 `SourceSpan`。`Resolve` 优先返回精确匹配，否则查找之前最近的映射。`RewriteErrorMessage` 将可识别的 Lua 报错位置改写为源文件、行和列，并还原已记录的 Unicode 标识符。

---

## 5. 上游架构借鉴与解耦边界

| 参考架构 | 解耦与吸收策略 |
| :--- | :--- |
| **下游宿主（如 Godot / Unity / .NET 游戏）** | **100% 零反向耦合**：`EraScript` 核心库绝不引用任何引擎或特定游戏业务命名空间，下游宿主仅单向引用 `EraScript` + `EraScript.Generators`。 |
| **`YueScriptSharp`** | **去前端、留后端思路**：不引入原生 C++ `.yue` 依赖，吸收其可插拔 `IEraLuaBackend` 沙箱契约、优先级事件钩子与 Roslyn 增量源生成器模式。 |

---

## 6. 多格式本地化与 IDE 工具链

1. **多格式本地化一级原生支持**：
   - `ParaTranzExtractor` 直接遍历 `.erc`/`.ers`/`.erk` AST 精准生成词条（含 `key`、`original`、`context`），通过 `LocalizationCodec` 原生读写 ParaTranz JSON、GNU Gettext `.po`、RFC 4180 `.csv`、`.tsv` 与 Godot 4 `.csv`，并静态校验 `{placeholder}` 与 `[tag]`（`ERA302` / `ERA303`）。
2. **单源语法高亮 + 纯 C# LSP + DAP 源码级调试器**：
   - **`EraGrammarSpec` 单点真源生成**：从编译器元数据一键生成 VS Code / Rider TextMate（`.tmLanguage.json`）、CodeMirror 6（`.ts`）与 highlight.js（`.js`）三端语法包；
   - **`EraScript.Lsp` + `EraDebugger`（DAP）**：完整提供实时诊断、智能补全（含 `.erc` Xmake 动词/`mod.erc`/`.erk` 表情/素質/跨模块导入）、跳转定义、查找引用、重命名、`EraFormatter` 统一格式化。宿主向 `EraDebugger` 上报行号和栈帧后可用 DAP 单步调试（详见 [LSP_AND_DEBUGGER.md](LSP_AND_DEBUGGER.md)）。


---

## 7. 借鉴 Jai 语言的核心特性与 Roslyn 源生成器（已实现）

### 7.1 Jai 风格四大核心特性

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

### 7.2 Roslyn 零反射源生成器（`EraScript.Generators`）

[生成器项目](../src/EraScript.Generators/) 以 `netstandard2.0` 运行。消费工程将其作为 Analyzer 引用，在 `partial` 类型上声明特性。

| 生成器 | 输入 | 主要输出 |
| --- | --- | --- |
| `EraRegistryGenerator` | `[EraRegistry]`、`[EraRegistryGroup]` | 生成当前程序集或指定分组的描述符、目录注册及安装入口 |
| `EraDiagnosticsGenerator` | 宿主 C# 声明 | [`ERAGEN001` 至 `ERAGEN008`](GENERATORS_AND_LOCALIZATION.md) |
| `EraBindingGenerator` | `[EraModule]`、`[EraGlobal]`、`[EraHostType]` | 类型目录注册，模块或全局函数的安装方法，宿主对象的表代理 |
| `EraConfigGenerator` | `[EraConfig]` | `ConfigDescriptor`、`RegisterToCatalog`、`ApplyConfigEntries` 和可构造模型的 `FromConfigDecl` |
| `EraKojoGenerator` | `[EraKojoHook]`、`[EraKojoLibrary]` | `HookDescriptor`、`FromAttribute`、`KojoDescriptor`、注册方法和非 `SchemaOnly` 命令库的安装方法 |
| `EraSerializerGenerator` | `[EraSerializable]` | `IEraFormatter<T>` 和自动注册代码 |

脚本 API 的兼容成员默认转为 `snake_case`，`[EraName]` 可改名，`[EraIgnore]` 可排除成员。参见 [C# 互操作](CSHARP_INTEROP.md) 和[生成器指南](GENERATORS_AND_LOCALIZATION.md)。

### 7.3 用 `EraWorkspace` 或 `build.ers` 组织构建

[完整构建脚本](../example/content/build.ers) 用 `set_project` 和 `set_target_lua` 设置项目与目标。`target(...)` 内用 `add_files` 收集源文件，`remove_files` 排除调试内容，`add_i18n` 选择导出格式。`generator(...)` 定义生成器，`includes(...)` 可载入其他文件中的定义。目标用 `add_generators(...)` 启用需要的生成器。

C# 宿主通过 `UseWorkspace(contentRoot)` 和 `RunBuildScriptAsync` 运行脚本，也可以直接创建 [EraWorkspace](../src/EraScript/Workspace/EraWorkspace.cs)，传入自定义目录，调用 `Define`、`AddDataDirectory`、`AddScriptDirectory`、`AddKojoDirectory` 与 `BuildAsync`。`OnMessage` 可订阅构建阶段并用 `AddBuildString` 注入内存源码。两种写法见[工作台示例](GENERATORS_AND_LOCALIZATION.md)。

### 7.4 Jai 风格模式匹配（`enum` + `#complete` + `#through` + 区间/`|` 模式）

- **声明 `enum`**：`enum DuelPhase { Draw, Standby, Main1, Battle, Main2, End }`（支持显式值与 `export enum`）；
- **表达式 & 语句双形态**：同时支持 `phase switch #complete { ... }` 表达式与 `switch #complete (phase) { case ...: ... }` 语句；
- **默认无隐式穿透 + 显式 `#through`**：`switch` 语句分支默认不穿透（无需手写 `break`），需要级联时显式写 `#through`（在 `switch` 外误用报 **`ERA213`**）；
- **`#complete` 枚举穷尽校验**：编译期验证是否覆盖全部枚举成员，遗漏直接报 **`ERA212`** 并列出缺失成员名；
- **丰富模式**：支持区间模式（`0..50` / `80..=100`）、多值或模式（`"B" | "C"`、`DuelPhase.Draw | DuelPhase.Standby`）、关系模式（`>= 500`）、属性模式（`{ dp: >= 200 }`）与 `when` 守卫。


### 7.5 多格式本地化导出/导入（ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot `.csv`）

通过 [LocalizationFormats.cs](../src/EraScript/Localization/LocalizationFormats.cs) 的 `LocalizationCodec` 与 `EraWorkspace` 无缝打通：

- **ParaTranz JSON**（`.paratranz.json`）：原生对接 paratranz.cn 协作翻译平台；
- **GNU Gettext `.po`**（`ToPo` / `FromPo`）：使用 `msgctxt` 承载唯一 key、`#.` 承载语境注释，兼容 Poedit / Weblate / Crowdin 与 Godot 4 原生 PO 导入；
- **RFC 4180 `.csv` & `.tsv`**（`ToCsv` / `FromCsv` / `ToTsv` / `FromTsv`）：完整支持跨行文本、引号、逗号与制表符转义；
- **Godot 4 原生多语言 `.csv`**（`ToGodotCsv` / `FromGodotCsv`，格式 `keys,zh_CN,en`）：可直接拖入 Godot 4.7 生成 `.translation` 资源；
- **译文一致性校验**：`LocalizationCodec.ValidateTranslations` 自动比对原文与译文的 `{placeholder}` 与 `[tag]` 集合（不一致报 `ERA302` / `ERA303`）；
- **工作台与 `build.ers` 联动**：在 `EraWorkspaceOptions.ExportLocalizationFormats` 添加格式，或在 `build.ers` 中调用 `add_i18n(I18n.Po, I18n.Csv, I18n.Tsv, I18n.GodotCsv)` 即可一次构建多格式同步导出。


---

## 8. 主流 Lua 标准目标与可插拔多运行时后端

### 8.1 支持的 Lua 标准目标（[LuaTarget.cs](../src/EraScript/CodeGen/LuaTarget.cs)）

| 目标 (`LuaTarget`) | `const` 局部变量 | `continue` 降级策略 | 特色原生语法优化 | 典型运行时 |
| :--- | :--- | :--- | :--- | :--- |
| **`Lua51`** | `local x = ...` | `repeat ... until true` + `_brk` 标志 | 零 `goto` / 零 5.2+ 语法，100% 兼容 5.1 | Love2D、旧嵌入式引擎、MoonSharp (5.1) |
| **`LuaJIT`** | `local x = ...` | 原生 `goto __era_cont_N` | 5.1 语义 + `goto` 零开销循环跳过 | LuaJIT 2.1 / OpenResty |
| **`Lua52`** | `local x = ...` | 原生 `goto __era_cont_N` | 默认通用标准 | `LuaCSharp`、`MoonSharp` |
| **`Lua53`** | `local x = ...` | 原生 `goto __era_cont_N` | 5.3 语义兼容 | Lua 5.3 VM |
| **`Lua54`** | **`local x <const> = ...`** | 原生 `goto __era_cont_N` | 原生 Lua 5.4 `<const>` 常量槽优化 | **`NLua` (C Lua 5.4)**、KeraLua |
| **`Luau`** | `local x = ...` | **原生 `continue`** | **原生 `+=`/`-=`/`*=`/`/=`** + **原生 `(if c then a else b)`** | Roblox Luau |

在 `build.ers` 中用 `set_target_lua(LuaTarget.Lua54)` 或 `set_target_lua("lua54")` 选择目标。直接使用 `Workspace` 模块时可调用 `Workspace.set_target(ws, "lua54")`。

### 8.2 后端无关运行时契约（`IEraLuaBackend` + `EraEngine`）

核心库提供 [IEraLuaBackend.cs](../src/EraScript/Runtime/IEraLuaBackend.cs)、零 Lua 标准库通用引导 [EraRuntimeBootstrap.cs](../src/EraScript/Runtime/EraRuntimeBootstrap.cs) 与通用引擎 [EraEngine.cs](../src/EraScript/Runtime/EraEngine.cs)，官方内置 **4 套**即插即用沙箱后端：

- **[LuaCSharpBackend.cs](../src/EraScript.Runtime/LuaCSharpBackend.cs)**（`Lua 5.2`，纯 C# 零原生 DLL，原生支持脚本侧零 `await` 异步挂起）
- **[NLuaBackend.cs](../src/EraScript.Runtime.NLua/NLuaBackend.cs)**（`Lua 5.4`，原生 C Lua 5.4，自动剥离全部内置标准库，保留零内置库沙箱）
- **[MoonSharpBackend.cs](../src/EraScript.Runtime.MoonSharp/MoonSharpBackend.cs)**（`Lua 5.2 / 5.1`，纯 C# `CoreModules.None` 裸机沙箱）
- **[NuLuaBackend.cs](../src/EraScript.Runtime.NuLua/NuLuaBackend.cs)**（`Lua 5.4 / Luau`，原生 VM 与异步 C# 绑定）

---

## 9. 核心语言与运行时增强特性（大规模工程底座）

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
5. **`.erc` 零关键字化、目录级自动默认与 Schema 自动导出**（[ErcXmakeDesugarer.cs](../src/EraScript/Parsing/ErcXmakeDesugarer.cs)、[HostTypeCatalog.ConfigSchema.cs](../src/EraScript/Semantics/HostTypeCatalog.ConfigSchema.cs)、[ConfigIndex.cs](../src/EraScript/Workspace/Configuration/ConfigIndex.cs)）：
   - 词法层无 `.erc` 专属关键字（`game`/`chara`/`talent`/`flag`/`item`/`location`/`includes`/`defaults` 均为普通 `Identifier`），零变量名/DSL 冲突；
   - 目录级 `_defaults.erc` / `defaults.erc` 自动按祖先 → 子目录静态合并（支持 `defaults("chara")` 按实体类型限定与 `no_auto_defaults()` 显式阻断）；
   - `HostTypeCatalog.RegisterConfigSchema` 自动合并 `defaults`、`extends("base_key")` 与文件级 `const`，导出强类型全局注册表（`Game` / `Flags` / `Items` / `Locations` / `Charas` / `Talents`）、同步 `flag` 至 `FlagBag`（`world.flags.<key>`）并保留角色专属 `expressions` 白名单；工作区级检查重复实体键/ID（`ERA228`）与断链引用（`ERA229`）。
6. **一等 `Result<T, E>` 类型与零标准库原语**（[EraRuntimeBootstrap.cs](../src/EraScript/Runtime/EraRuntimeBootstrap.cs)）：
   - 内建 `Result<T, E>`（省略 `E` 默认 `string`）与 `Ok(v)` / `Err(e)` 构造器，提供 `.is_ok` / `.is_err` / `.value` / `.error` / `.unwrap()` / `.unwrap_or(fallback)` / `.map(fn)` / `.map_err(fn)` / `.and_then(fn)`，跨全部 VM 后端一致可用。
7. **一等交互挂起与阶段状态机原语（`EraFlowController`）与工作台体检（`EraWorkspace.CheckAsync`）**：
   - `EraRuntime.UseFlow()` / `EraEngine.UseFlow()` 注入强类型 `Flow` 模块（`Flow.suspend` / `Flow.transition` / `Flow.current_stage`），配合 `RunStageLoopAsync(...)` 实现后端无关的异步挂起/恢复与跨栈阶段切换（[EraFlowPrimitives.cs](../src/EraScript/Runtime/EraFlowPrimitives.cs)）。
   - `EraWorkspace.CheckAsync()` 保留内存发射和事件，禁用工作台文件写入，回调期间保持调用方的输出设置不变。检查会消耗本轮待构建输入，产出结构化 `EraWorkspaceCheckReport`（文件通过率、按诊断码统计、导出符号数与配置 Schema 统计）。
8. **单一职责（SRP）编译器与工具链模块化架构**：
   - [FileAnalyzer](../src/EraScript/Compilation/FileAnalyzer.cs) 统一类型检查、文本提取和配置约束校验。[FileAnalysis](../src/EraScript/Compilation/FileAnalysis.cs) 根据诊断决定是否发射 Lua。单文件入口保留语法恢复，工作台额外检查跨文件引用和导入边界。
   - [SourceBatch](../src/EraScript/Workspace/SourceBatch.cs) 合并分部声明并确定模块顺序。[ConfigIndex](../src/EraScript/Workspace/Configuration/ConfigIndex.cs) 汇总文件默认值与实体继承结果。工作台和热重载共用这两步。两者都会对无法解析的相对导入报告 `ERA221`。
   - [增量热重载](MODDING_AND_SECURITY.md)可以批量提交删除和重命名。类型检查记录对配置全局名、标志和素質的读取，配置变更会传递到没有显式 `import` 的读取方。
   - [构建会话](../src/EraScript/Workspace/Build/BuildSession.cs)处理消息、生成源码和分层队列，[WorkspaceOutput](../src/EraScript/Workspace/Build/WorkspaceOutput.cs) 负责文件输出。具体兼容范围见[重构计划](REFACTORING.md)。
