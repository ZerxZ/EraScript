# EraScript Syntax, Gradual Inference & Generics Reference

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
- **Object literal shape inference + dynamic extension**:
  ```ers
  let bag = { hp: 100 }
  bag.mp = 50                 // shape extends to { hp: int, mp: int }
  const total = bag.hp + bag.mp // inferred int
  const typo = bag.hpp        // non-blocking Warning ERA214 listing known properties
  ```
- **Compile metadata**: `EraCompileResult.TypeInfo` exposes `TopLevelSymbols`, `Functions`,
  `ExprTypes`, and `TypeHints` (`InferredTypeHint`) for IDE Inlay Hints & hover tooling.

## 2. First-Class Erased Generics

All generic parameters are checked at compile time and completely erased in Lua output (zero runtime overhead):

| Construct | Example | Notes |
| :--- | :--- | :--- |
| Generic function | `function first<T>(items: T[]): T?` | Supports explicit `first<int>(xs)` or inferred `first(xs)` |
| Generic `record` | `record Pair<A, B>(first: A, second: B)` | `Pair("ATK", 2500)` infers `Pair<string, int>` |
| Generic `class` | `class Stack<T>() { ... }` | `new Stack()` without `<T>` works dynamically (`any`) |
| Generic method | `transform<R>(fn: (v: T) => R): R` | Unifies callback parameter `v: T` and return `R` |
| Generic `interface` | `interface IRepository<T> { get(id: int): T? }` | Pure compile-time contract (0 bytes emitted) |
| Interface constraint | `function label<T: INamed>(x: T): string` | Checked at call/instantiation (`ERA216` if unsatisfied); Lua emits `x:method()` dispatch |
| Function type | `(x: T, y: int) => R` | Enables contextual lambda parameter typing |
| Built-in `Map<K, V>` | `let m: Map<int, string> = {}` | Integer keys do NOT undergo Lua `+1` array index shifting |

## 3. C# 12-14, JS/TS & YueScript Idioms

- **Null safety & flow narrowing**: `T?`, `?.`, `?.()`, `??`, `??=`, `if (x is null) return`, `if (x is not null) { ... }` (works inside functions and at top level).
- **Immutable `record` + `with`**: `let next = reward with { dp: reward.dp + 50 }`.
- **Primary-constructor `class`**: `public` / `private` / `readonly` fields, `static` methods, `get`/`set` computed properties, `implements IContract` (no deep `extends` chains). Detached methods (`let f = obj.method`) auto-bind `this`.
- **0-based slicing & from-end indexing**: `arr[0]`, `arr[^1]`, `arr[1..4]`.
- **Collection helpers**: `filter`, `map`, `find`, `some`, `every`, `count`, `sort_by`, `push`, `length`.
- **Destructuring & spread**: `const { dp, rank } = reward`, `const [head, ...tail] = list`, `[...a, ...b]`, `{ ...defaults, lp: 4000 }`.
- **YueScript ergonomics**:
  - Pipe: `hand |> filter(c => c.level == 4) |> take(3)`
  - Chained comparison: `50 <= dmg.favor < 200` (middle expression evaluated once)
  - Membership: `code in [4031928, 45986603]` (constant list expands to `== or ==`, zero table allocation)
  - List comprehension: `[c.call_name for c of party if c.stamina >= 200]`
  - `with (obj) { .smile("Hi"); .favor += 5 }`
  - `if` / `switch` expressions.

## 4. Jai-Inspired Features

- **`defer`**: LIFO cleanup on scope exit, loop `break`/`continue`, or early `return expr` (return value is saved before running deferred statements):
  ```ers
  camera_zoom(1.3)
  defer camera_zoom(1.0)
  ```
- **`using`**: un-indented scoped member import (`using dmg` brings properties & character expressions into scope; ambiguity across multiple `using` targets emits `ERA209`).
- **Enhanced `for`**:
  - Exclusive / inclusive ranges: `for (0..5)`, `for (0..=5)`, `for (i of 0..=5)`
  - Implicit `it` and 0-based `it_index`: `for (cards) { ... }`
  - Reverse iteration: `for (< cards)`, `for (< 0..4)`
- **Comptime `#assert` & `#run`**:
  - `#assert(MASTER_LP == 8000, "LP mismatch")` — checked at compile time (`ERA210` failure, `ERA211` non-constant), 0 bytes in Lua.
  - `#run expr` — folds constant/pure expressions at compile time into Lua literals.
- **Exhaustive `switch` & explicit fallthrough**:
  - `enum E { A, B, C }`
  - `e switch #complete { E.A | E.B => 1, E.C => 2 }` (`ERA212` if any enum member is missing)
  - `switch #complete (e) { case E.A: ... #through; case E.B: ... }` (no implicit fallthrough; `#through` outside `switch` emits `ERA213`).
  - Patterns: literal, `a | b`, ranges `0..50` / `80..=100`, relational `>= 500`, property `{ player_won: true, turns: <= 3 }`, `when` guards, `_` wildcard.

## 5. Declarative Config Blocks (`.erc`) & Modern EraBasic Text-First Kojo (`.erk`)

### `.erc` — Character & Static Config (`EraFileKind.Config`)
```ers
defaults { category: "relationship" }

trait lover {
    name: "恋慕"
    desc: "愿意与你并肩作战的特别存在。"
    order: 20
    requires: ["affection"]
}
```
Supported built-in config block kinds include `chara`, `trait`, `item`, `flag`, `location`, `base_stat`, `command`, `game`, and `defaults`. Game-specific config block kinds (e.g., `card_pack`, `duel_ruleset`) can be registered externally by the host via `HostTypeCatalog.RegisterConfigKind(...)`. Context keywords (`item`, `flag`, `location`, and any registered custom config kind) remain usable as normal variable/parameter identifiers inside `.ers` code.

### `.erk` — Modern EraBasic Text-First Kojo (`EraFileKind.Kojo`)
```erk
// Original Modern EraBasic text-first kojo (sigil-free ALL-CAPS keywords; replaces PRINTFORMW / PRINTBUTTON / INPUT)
[TALK(PRIORITY: 250, ONCE: true)]
KOJO first_meet
    DO trans("fade", { time: 1.5, bg: "night_street" })
    DO bgm("night_theme")

    夜色降临，街道外下起了细雨。
    alice(surprised): 咦？[-]你这么晚还在这里吗？
    rival(smirk)：哼，[shake]别浪费时间了。
    (smile): 一起加油吧，{player}！

    IF alice.traits.lover
        (blush): 有你在真好！

    CHOICE "solo" 独自迎战
        DO world.dp += 100
    CHOICE "coop" 和搭档配合 [LOCK: alice.favor < 50, REASON: "需要好感 >= 50"]
        alice(happy): 交给我吧！

    DO {
        const bonus = Math.floor(alice.favor / 5)
        world.dp += bonus
    }

    RETURN true
```
- `.erk` compiles directly into standard EraScript AST via `ErkKojoParser`, preserving exact `.erk` line numbers for `ERA206` (expression typos), `ERA207` (trait typos), `ERA218` (config blocks disallowed), and `ParaTranzExtractor`.
- `.erk` uses sigil-free ALL-CAPS English keywords (`KOJO`, `IF`, `ELSEIF`, `ELSE`, `CHOICE` / `?`, `[WHEN:/LOCK:/REASON:]`, `DO stmt`, `DO { ... }`, `RETURN`, `IMPORT`), while dialogue text can be in any language. `.erc` domain config blocks & field keys still accept Chinese and Japanese keywords (syntax separators require ASCII halfwidth `:` / `,`; fullwidth punctuation reports `ERA002` error) and **always compile to canonical English** config kinds (`chara`, `trait`, ...) and field keys (`name`, `call_name`, `bio`, `desc`, ...), while general programming keywords (`defaults`, `include`, `import`, `from`, `enum`, `const`, `true`, `false`, `null`, `#assert`, `#run`) stay English-only. Custom host config blocks, hook attributes, and localizable text globals can be registered externally via `HostTypeCatalog.RegisterConfigKindAliases(...)`, `RegisterHookAttribute(...)`, and `RegisterLocalizationFunction(...)`.
- `.ers` works completely standalone as a typed Lua superset via `EraRuntime.CreateStandalone()` / `HostTypeCatalog.CreateStandalone()` with zero Era globals. Standard Lua syntax (`local`, `then...end`, `for ... do ... end`, `repeat...until`, `obj:method()`, `..`, `#`, `--`, `~=`, `nil`, `and`/`or`/`not`) is **valid/legal** for migration compatibility but **not recommended** — the compiler emits non-blocking `ERA401` (`Info`) hints recommending idiomatic EraScript syntax.
