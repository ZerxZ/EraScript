# EraScript Syntax, Gradual Inference, Built-In Containers & `.erc`/`.erk` Reference

## 1. Gradual Type Inference (Types Are Always Optional)

Every type annotation in EraScript is optional. The compiler infers types across:
- Variables: `let hp = 100` (`int`), `const title = "Hero"` (`string`).
- Untyped `record` & `class` fields/getters/methods:
  ```ers
  record Reward(dp = 100, rank = "A")
  class Counter(public count = 0) {
      public get doubled => this.count * 2
      public add(step = 1) {
          this.count += step
          return this.count
      }
  }
  ```
- **Call-site polymorphic untyped functions**:
  ```ers
  function wrap(x) {
      return { item: x, count: 1 }
  }
  const w1 = wrap(dmg)  // inferred { item: Chara, count: int } -> w1.item.smile(...) checked!
  const w2 = wrap(42)   // inferred { item: int, count: int }
  ```
- **Object literal shape inference, shorthand `{ x, y }`, and dynamic extension**:
  ```ers
  const hp = 100
  let bag = { hp }              // shorthand for { hp: hp }
  bag.mp = 50                   // shape extends to { hp: int, mp: int }
  const total = bag.hp + bag.mp // inferred int
  const typo = bag.hpp          // non-blocking Warning ERA214 listing known properties
  ```
- **Compile metadata**: `EraCompileResult.TypeInfo` exposes `TopLevelSymbols`, `Functions`,
  `ExprTypes`, and `TypeHints` (`InferredTypeHint`) for IDE Inlay Hints & hover tooling.

## 2. Built-In Containers, `Result<T, E>` & Zero-Type-Gymnastics Guardrail (`ERA223`)

To keep narrative & RPG scripts readable for multi-author teams, EraScript provides built-in
containers and **explicitly forbids custom `<T>` generic declarations and low-level metatable
reflection (`ERA223`)**:

| Built-In Construct | Example | Notes |
| :--- | :--- | :--- |
| Array `T[]` | `let cards: int[] = [10, 20]` | 0-based indexing (`cards[0]`, `cards[^1]`, `cards[0..2]`) |
| Nullable `T?` | `function find_guest(id: int): Chara?` | Checked for null access (`ERA203`); supports `?.`, `??`, `??=`, flow narrowing |
| `Map<K, V>` | `let scores: Map<int, string> = {}` | Preserves exact integer keys without Lua `+1` array index shifting |
| `Result<T, E>` | `function parse_qty(n: int): Result<int, string>` | Construct with `Ok(v)` / `Err(e)`; propagate with postfix `expr?` or `.unwrap_or(...)` |
| `StringBuilder` | `const sb = new StringBuilder().append_line("Hi")` | $O(N \log N)$ chunked string builder with `.indent()` / `.dedent()` (zero Lua stdlib) |
| `partial class` + `@AutoSummary` | `@AutoSummary export partial class Order(public id: string)` | Workspace source generators synthesize typed methods (`order.describe()`) with zero reflection |

**Forbidden by `ERA223`**: user-defined `function f<T>(...)`, `class C<T>`, `record R<T>`, `interface I<T>`,
`setmetatable`, `getmetatable`, `rawget`, `rawset`, `rawequal`, `rawlen`, `typeof`, `keyof`.

## 3. C# 12–14, JS/TS & YueScript Idioms

- **Null safety & flow narrowing**: `T?`, `?.`, `?.()`, `??`, `??=`, `if (x is null) return`, `if (x is not null) { ... }` (works inside functions and at top level).
- **Immutable `record` + `with`**: `let next = reward with { dp: reward.dp + 50, rank }` (supports shorthand properties!).
- **Primary-constructor `class` & `partial class`**: `public` / `private` / `readonly` fields, `static` methods, `static let` function-local persistent variables, variadic `...args: T[]`, `get`/`set` computed properties, `: IContract` / `implements IContract` (no deep `extends` class inheritance chains). Detached methods (`let f = obj.method`) auto-bind `this`.
- **Collection helpers**: `filter`, `map`, `find`, `some`, `every`, `count`, `sort_by`, `push`, `length`.
- **Destructuring & spread**: `const { dp, rank } = reward`, `const [head, ...tail] = list`, `[...a, ...b]`, `{ ...defaults, lp: 4000 }`.
- **YueScript ergonomics**:
  - Pipe: `hand |> filter(c => c.level == 4) |> take(3)`
  - Chained comparison: `50 <= dmg.favor < 200` (middle expression evaluated once)
  - Membership: `code in [4031928, 45986603]` (constant list expands to `== or ==`, zero table allocation)
  - List comprehension: `[c.call_name for c of party if c.stamina >= 200]`
  - `with (obj) { .smile("Hi"); .favor += 5 }`
  - `if` / `switch` / `match` expressions (4+ pure constant arms optimize to $O(1)$ Lua jump tables).

## 4. Jai-Inspired Features

- **`defer`**: LIFO cleanup on scope exit, loop `break`/`continue`, or early `return expr` (return value is saved before running deferred statements).
- **`using`**: un-indented scoped member import (`using dmg` brings properties & character expressions into scope; ambiguity across multiple `using` targets emits `ERA209`).
- **Enhanced `for`**:
  - Exclusive / inclusive ranges: `for (0..5)`, `for (0..=5)`, `for (i of 0..=5)`
  - Implicit `it` and 0-based `it_index`: `for (cards) { ... }`
  - Reverse iteration: `for (< cards)`, `for (< 0..4)`
- **Comptime `#assert` & `#run`**:
  - `#assert(MASTER_LP == 8000, "LP mismatch")` — checked at compile time (`ERA210` failure, `ERA211` non-constant), 0 bytes in Lua.
  - `#run expr` — folds constant/pure expressions at compile time into Lua literals.
- **Exhaustive `switch` / `match` & explicit fallthrough**:
  - `enum E { A, B, C }`
  - `e switch #complete { E.A | E.B => 1, E.C => 2 }` (`ERA212` if any enum member is missing)
  - `switch #complete (e) { case E.A: ... #through; case E.B: ... }` (no implicit fallthrough; `#through` outside `switch` emits `ERA213`).

## 5. Pure Xmake-Style Configs (`.erc`) & Modern EraBasic Text-First Kojo (`.erk`)

### `.erc` — Pure Xmake-Style Declarative Data (`EraFileKind.Config`)
Legacy brace config blocks (`chara "aria" { ... }`, `defaults { ... }`, `include "..."`) are **completely abolished**. `.erc` uses pure Xmake-style declarative scopes with **zero `.erc` lexer keywords**:

```erc
// data/_defaults.erc (auto-inherited by all .erc files in data/ and subdirectories)
defaults("chara")
    set_stamina(1000)
    set_energy(1000)
    add_talents(cheerful)

// data/talents.erc
talent("lover")
    set_name("恋慕")
    set_category(personality)
    set_desc("愿意与你并肩作战的特别存在。")
    set_order(20)

talent("bravery")
    set_name("胆量")
    set_kind(graded)
    set_range(-1, 1)
    set_default(0)
    set_labels({ "-1": "怯懦", "0": "普通", "1": "坚毅" })

// data/chara/aria.erc
chara("aria")
    set_id(1001)
    set_name("艾莉娅")
    set_call_name("艾莉娅")
    set_color("#60a5fa")
    add_talents(lover)
    set_talent(bravery, 1)
    set_relation(leo, 45)
    set_schedule_slot(morning, counter)
```

- **6 built-in kinds**: `game`, `chara`, `talent`, `flag`, `item`, `location` (plus `mod` in `mod.erc`, and host-registered custom kinds via `HostTypeCatalog.RegisterConfigKind(...)` / `RegisterConfigKindAliases(...)`).
- **Inheritance & composition**: `_defaults.erc` / `defaults.erc` auto-inherit outer-to-inner; `defaults("chara")` scopes defaults by entity kind; `no_auto_defaults()` opts out; `includes("...")` imports custom-named templates; `extends("base_key")` inherits a sibling entity of the same kind.

### `.erk` — Modern EraBasic Text-First Kojo (`EraFileKind.Kojo`)
```erk
// kojo/alice/daily_talk.erk
@TALK(PRIORITY: 250, ONCE: true)
@KOJO first_meet
    @DO trans("fade", { time: 1.5, bg: "night_street" })
    @DO bgm("night_theme")

    夜色降临，街道外下起了细雨。
    > 时间: 晚上九点，街灯刚刚亮起。
    alice.surprised: 咦？[-]你这么晚还在这里吗？
    rival.smirk：哼，[shake]别浪费时间了。
    .smile: 一起加油吧，{player}！

    @IF alice.talents.lover
        .blush: 有你在真好！当前好感 ${alice.favor}。

    @CHOICE "solo" 独自迎战
        @DO world.dp += 100
    @CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
        alice.happy: 交给我吧！

    @DO {
        const bonus = Math.floor(alice.favor / 5)
        world.dp += bonus
    }

    @RETURN true
```
- `.erk` uses unified **`@`-prefixed ALL-CAPS English directives** (`@KOJO`, `@TALK`/`@EVENT`/`@COMMAND`/`@DAILY`, `@IMPORT`, `@IF`/`@ELSEIF`/`@ELSE`, `@MATCH`/`@CASE`, `@RANDOM`, `@WHILE`/`@BREAK`/`@CONTINUE`, `@CALL`/`@JUMP`, `@CHOICE`, `@DO`, `@RETURN`), while dialogue text supports any language.
- Files under `kojo/<chara_key>/*.erk` automatically bind `self` and `<chara_key>` to `Chara` (including per-character `expressions` whitelists) and extract `kojo.<chara_key>.*` localization keys.
