# 从传统 EraBasic（`.ERB` / `.CSV`）迁移至现代 EraScript（`.erc` / `.erk` / `.ers`）指南

EraScript 旨在用**强可读对象模型、编译期白名单校验与零引号现代口上**彻底取代传统 Emuera / EraBasic 的数值下标数组与宏拼接模式。

---

## 1. 核心概念对照表

| 传统 EraBasic / Emuera | 现代 EraScript 写法 | 优势 |
| :--- | :--- | :--- |
| `GameBase.csv` | `data/game.erc` 中 `game("id")` | 强类型全局 `Game` 对象 |
| `Chara*.csv` + `Base.csv` + `Abl.csv` + `Relation.csv` | `data/chara/*.erc` 中 `chara("aria")` + `data/chara/_defaults.erc` | 目录级自动继承默认属性（零重复 `includes`），对象字段直读 `aria.stamina` / `aria.favor` |
| `Talent.csv`（纯 0/1 数值槽） | `data/talents.erc` 中 `talent("...")`（支持 `bool` / `graded` / `enum` 三形态） | 编译期校验取值区间与枚举合法性（`ERA222`） |
| `Flag.csv` / `Cflag.csv` / `Tflag.csv` | `data/flags.erc` 中 `flag("...")`（显式 `scope` + `type`） | 自动同步至 `FlagBag`，`world.flags.vip_guest` 拼错即报 `ERA206` |
| `Item.csv` / `Str.csv`（地点） | `data/items.erc` / `data/locations.erc` | 跨文件检查 `schedule` / `connections` 悬空引用（`ERA229`） |
| `RESULT` / `RESULTS` 全局寄存器 | 普通多返回值或具名对象 / `Result<T, E>` | 零隐式全局覆盖 Bug |
| `TRYCALLFORM KOJO_K{NO}_...` | `.erk` 中 `@TALK(PRIORITY: 200, ONCE: true)` + `@KOJO name` | 按优先级有序调度、`ONCE` 自动管理、静态可跳转 |
| `PRINTFORMW` + `PRINTDATA` + `PRINTBUTTON` + `INPUT` | `.erk` 纯文本旁白、`aria.smile: 台词`、`@RANDOM`、`@CHOICE` | 零引号噪音，自动提取 ParaTranz / PO / Godot CSV 词条 |

---

## 2. 推荐目录结构（单一职责，拒绝单文件堆砌）

```text
content/
├── build.ers
├── data/
│   ├── game.erc
│   ├── talents.erc
│   ├── flags.erc
│   ├── items.erc
│   ├── locations.erc
│   └── chara/
│       ├── _defaults.erc      # 同目录及子目录自动继承！
│       ├── aria.erc
│       └── leo.erc
├── scripts/
│   ├── models.ers
│   └── turn_loop.ers
└── kojo/
    └── aria/                  # 自动为该目录下 .erk 绑定强类型 self 与 aria！
        ├── opening.erk
        └── evening.erk
```

---

## 3. 分批迁移数据

先建立可引用的实体，再迁移读取它们的脚本。下面三个作用域可放在不同文件中，一起交给工作台检查。

```erc
// data/talents.erc
talent("lover")
    set_kind(bool)
    set_name("恋慕")

// data/chara/_defaults.erc
defaults("chara")
    set_favor(0)
    set_expressions(smile, happy)

// data/chara/aria.erc
chara("aria")
    set_id(1)
    set_name("艾莉娅")
    add_talents(lover)
```

处理旧工程时，把块头改为 `chara("aria")`，字段改为 `set_name("艾莉娅")` 等调用。继承父实体用 `extends("key")`，共享默认值用 `_defaults.erc` 或 `includes("template.erc")`。旧式关键字加花括号的配置块已移除。`set_labels({ light: "光" })` 中的花括号属于对象值。

布尔素質用 `add_talents`，分级和枚举素質用 `set_talent(key, value)`。`ERA207` 优先检查定义是否进入当前工作台，`ERA222` 检查取值，`ERA228` 检查重复键或 ID，`ERA229` 检查引用目标。

## 4. 口上（`.ERB` → `.erk`）改写范式

同一角色连续输出多行时，单独写一行 `aria.smile:`，再把每句台词缩进一级。每行仍是一次独立发言。需要临时切换表情时写 `.happy: 台词`，换人时退回原缩进。见[打烊剧本](../example/content/kojo/aria/evening.erk)。

大厅问候、卡片题词、信件和玩家选择的最后一句可移入对应 `.erk` 的 `@TEXT` 段。保留 `.erc` 的角色和场景引用，由宿主按场景选择文本。多行正文直接换行。多条短文案可在同一 `@TEXT` 下缩进写 `键: 正文`，角色引用界面文案时直接写 `{#键}`。旧配置字段没有自动映射，迁移时同步更新加载器并核对[编译结果](CSHARP_INTEROP.md)。

**旧 `.ERB`**：
```erb
@KOJO_TALK_K1
IF TALENT:1:恋慕
    PRINTFORMW 「欢迎回来，%CALLNAME:MASTER%！」
ELSE
    PRINTFORMW 「今天想喝点什么？」
ENDIF
PRINTBUTTON "[1] 手冲咖啡", 1
PRINTBUTTON "[2] 热红茶", 2
INPUT
SELECTCASE RESULT
    CASE 1
        CFLAG:1:好感度 += 10
ENDSELECT
```

**现代 `.erk`**：
```erk
@TALK(PRIORITY: 200)
@KOJO daily_greet
    @IF self.talents.lover
        .happy: 欢迎回来，{player}！
    @ELSE
        .smile: 今天想喝点什么？

    @CHOICE "pour_over" 手冲咖啡
        @DO self.favor += 10
    @CHOICE "black_tea" 热红茶
        @DO self.favor += 5
```

将口上放在 `kojo/aria/daily_greet.erk`，使目录名与角色键一致。宿主装载配置后提供角色实例、台词及 `ask` 处理器。`{player}` 是留给宿主替换的占位符，`${self.favor}` 才是脚本求值。按规范名 `Talk` 触发钩子。

## 5. 迁移专属指令与验证

- 游戏专属数据表用 `[EraConfig]` 定义字段和动词。专属事件用 `[EraKojoHook]`，演出函数用 `[EraKojoLibrary]` 与 `[EraKojoCommand]`。在工作台与宿主分别注册，见[生成器指南](GENERATORS_AND_LOCALIZATION.md)。
- 先运行 `ers check content/data --strict`。如果内容依赖宿主 API，用同一套目录构建完整工程，再触发口上验证两个选项的好感变化。带构建脚本的示例可运行 `dotnet run --project example/EraScript.Example.csproj`。
- 导出词条后用 `ers i18n validate translated.po source.po` 校验占位符和标签。
