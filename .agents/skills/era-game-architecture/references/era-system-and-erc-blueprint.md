# Era System Architecture & `.erc` Blueprint

Mapping legacy Era concepts cleanly onto EraScript's object-first architecture (zero NSFW content,
zero legacy EraBasic/ERB ork-tech).

## 1. Legacy EraBasic CSV / ERB → Modern EraScript Mapping

| Legacy EraBasic Pattern (DO NOT IMITATE) | Modern EraScript Replacement |
| :--- | :--- |
| `GameBase.csv` | `game("...")` block in `.erc` (`name`, `version`, `min_save_version`) |
| `CharaXXX.csv` (`番号`/`名前`/`呼び名`/`基礎`/`能力`/`経験`/`素質`/`相性`) | `chara("aria")` block in `.erc` (`id`, `name`, `call_name`, `stamina`, `skills`, `talents`/`add_talents`, `relations`, `schedule`) |
| `Talent.csv` (numeric IDs + mixed flags/levels) | `talent("...")` block in `.erc` with explicit `kind`: `"bool"` \| `"graded"` \| `"enum"` + `ERA222` compile-time checks |
| `Item.csv` (numeric item table) | `item("...")` block in `.erc` with typed fields (`price`, `consumable`, `max_stack`) |
| `Str.csv` / `Place` tables | `location("...")` block in `.erc` |
| `Flag.csv` / `Cflag.csv` / `Tflag.csv` / `Tcvar.csv` | `flag("...")` block in `.erc` with explicit `scope` (`"global"` \| `"session"` \| `"chara"`), `type`, `default` |
| `Base.csv` / `Abl.csv` / `Exp.csv` / `Palam.csv` / `Source.csv` / `Juel.csv` / `Mark.csv` / `Equip.csv` | **Merged into object fields** on `chara` (`stamina`, `energy`, `skills`, `stats`, `equipment`, or host-typed structs) — never 10+ parallel numeric array tables |
| `TRYCALLFORM KOJO_MESSAGE_K{NO}` | `@TALK(chara: "aria", ...)` / `@EVENT(...)` in `.erk` or `@Talk(...)` in `.ers` |
| `RESULT` / `RESULTS` global registers | Normal typed function return values (`return { ok: true, gain: 10 }`) |
| `PRINTBUTTON` + `INPUT` + `SELECTCASE RESULT` | `@CHOICE ["id"] label WHEN: cond` in `.erk` or async host API `Ui.choose(...)` in `.ers` |
| `FULLRESET` + `FILTER_*` global buckets | Typed query parameters / predicate lambdas (`Roster.find(c => c.location == "counter")`) |

## 2. Complete Object-First `.erc` Blueprint (Xmake-Style)

### Shared Character Defaults (`data/chara/_defaults.erc` — Auto-Inherited)
Place `_defaults.erc` (or `defaults.erc`) in a directory and every `.erc` file in that directory and its subdirectories inherits it automatically in outer-to-inner order (no repeated `includes(...)` needed; use `defaults("chara")` in root `data/_defaults.erc` to scope defaults by entity kind, or `no_auto_defaults()` to opt out):

```erc
set_stamina(1000)
set_energy(1000)
add_talents("cheerful")
set_schedule({ morning: "counter", afternoon: "counter", evening: "terrace" })
```

### Split Domain Data Files (Single Responsibility — Avoid Monolithic `world.erc`)
Keep each domain in its own `.erc` file (or subfolder with its own `_defaults.erc` for large games): `data/game.erc`, `data/talents.erc`, `data/flags.erc`, `data/items.erc`, `data/locations.erc`, `data/chara/*.erc`. `EraWorkspace` recursively discovers and cross-validates all of them automatically.

```erc
// data/game.erc
game("starlight_cafe")
    set_name("星光咖啡馆")
    set_version("0.2.0")
    set_min_save_version("0.1.0")
    set_starting_coins(300)

// data/talents.erc
talent("barista_ace")
    set_name("首席咖啡师")
    set_category("skill")
    set_desc("擅长手冲与拉花，冲泡评分获得额外加成。")
    set_order(10)

talent("bravery")
    set_name("胆量")
    set_category("personality")
    set_kind("graded")
    set_range(-1, 1)
    set_default(0)
    set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

talent("element")
    set_name("属性")
    set_category("faction")
    set_kind("enum")
    set_values("light", "dark", "earth", "water", "fire", "wind")
    set_labels({ light: "光", dark: "暗", earth: "地", water: "水", fire: "炎", wind: "风" })

// data/flags.erc
flag("vip_guest")
    set_name("星光贵宾")
    set_scope("global")
    set_type("bool")
    set_default(false)

// data/items.erc
item("star_beans")
    set_name("星尘烘焙豆")
    set_price(120)
    set_consumable(true)
    set_max_stack(99)

// data/locations.erc
location("counter")
    set_name("吧台主位")
    set_desc("能闻到现磨咖啡香气的木质长吧台。")
```

### Character File (`data/chara/aria.erc` — Zero `includes` Boilerplate)
```erc
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_call_name("艾莉娅")
    set_color("#60a5fa")
    set_kojo_style("cheerful")
    set_bio("星光咖啡馆的首席咖啡师，元气又细心。")
    add_talents("barista_ace", "gentle")
    set_talent("bravery", 1)
    set_talent("element", "light")
    set_skills({ speech: 2, cooking: 3 })
    set_relations({ leo: 130 })
    set_favor(45)
```

## 3. Host Extensibility Without Bloating Core `.erc`

If a specific game needs domain-specific config tables (e.g., `card`, `deck`, `recipe`, `quest`),
do **not** hardcode them into EraScript's core lexer. Register them at host startup:

```csharp
compiler.Catalog.RegisterConfigKind("recipe");
compiler.Catalog.RegisterHookAttribute("OnCraft");
```

The new kind immediately works with Xmake-style declarative syntax (`recipe("latte")` +
`set_name("拿铁")`), and optional localized scope aliases can be registered via
`compiler.Catalog.RegisterConfigKindAliases("recipe", "配方")`.
