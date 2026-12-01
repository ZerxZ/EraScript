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

## 3. 口上（`.ERB` → `.erk`）改写范式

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

改写后可直接运行 `ers check content --strict` 与 `ers studio content` 实时校验并预览舞台效果。
