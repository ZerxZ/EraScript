# EraScript Syntax, Gradual Inference, Built-In Containers & `.erc`/`.erk` Reference

## 1. Gradual type inference

Use inferred local types and annotate public contracts where useful. These examples show what the compiler can infer.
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
| `partial class` + `@AutoSummary` | `@AutoSummary export partial class Order(public id: string) {}` | Enable `AutoSummaryGenerator` or `era.auto_summary` to generate `order.describe()` |

**Forbidden by `ERA223`**: user-defined `function f<T>(...)`, `class C<T>`, `record R<T>`, `interface I<T>`,
`setmetatable`, `getmetatable`, `rawget`, `rawset`, `rawequal`, `rawlen`, `typeof`, `keyof`.

## 3. C# 12–14, JS/TS & YueScript Idioms

- **Null safety & flow narrowing**: `T?`, `?.`, `?.()`, `??`, `??=`, `if (x is null) return`, `if (x is not null) { ... }` (works inside functions and at top level).
- **Immutable `record` + `with`**: `let next = reward with { dp: reward.dp + 50, rank }` (supports shorthand properties!).
- **Primary-constructor `class` & `partial class`**: `public` / `private` / `readonly` fields, `static` methods, `static let` function-local persistent variables, variadic `...args: T[]`, computed getters (`public get doubled: int => this.count * 2`), `: IContract` (no deep `extends` class inheritance chains). Detached methods (`let f = obj.method`) auto-bind `this`.
- **Collection helpers**: `filter`, `map`, `find`, `some`, `every`, `count`, `sort_by`, `push`, `length`.
- **Destructuring & spread**: `const { dp, rank } = reward`, `const [head, ...tail] = list`, `[...a, ...b]`, `{ ...defaults, lp: 4000 }`.
- **YueScript ergonomics**:
  - Pipe: `hand |> filter(c => c.level == 4) |> take(3)`
  - Chained comparison: `50 <= dmg.favor < 200` (middle expression evaluated once)
  - Membership: `code in [4031928, 45986603]` (constant list expands to `== or ==`, zero table allocation)
  - List comprehension: `[c.call_name for c of party if c.stamina >= 200]`
  - `using dmg; smile("Hi"); favor += 5` imports known members into the current scope. Reserve `with { key: value }` for record copies.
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

// data/locations.erc
location("counter")
    set_name("吧台")

// data/talents.erc
talent("cheerful")
    set_name("开朗")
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

// data/chara/leo.erc
chara("leo")
    set_id(1002)
    set_name("雷欧")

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

- **6 built-in kinds**: `game`, `chara`, `talent`, `flag`, `item`, `location` (plus `mod` in `mod.erc`, and custom scopes via `[EraConfig]` and generated `RegisterToCatalog`).
- **Inheritance & composition**: `_defaults.erc` / `defaults.erc` auto-inherit outer-to-inner; `defaults("chara")` scopes defaults by entity kind; `no_auto_defaults()` opts out; `includes("...")` imports custom-named templates; `extends("base_key")` inherits a sibling entity of the same kind.

### `.erk` — Modern EraBasic Text-First Kojo (`EraFileKind.Kojo`)

Use an indented speaker block for repeated lines. The speaker and expression are scoped to that block, including nested choices and conditions.

```erk
@TALK
@KOJO station
    mei.smile:
        终于等到你了。 [ID: station.greet]
        .happy: 看，[WAIT 0.3]车来了！ [VOICE: mei/train, SPEED: 1.3]
        > 汽笛响了。
        走吧。[>] [ID: station.leave]
    雨停了。
    joe: 等等我！
```

An empty header needs an indented body. `mei:` defaults to `normal`. `.happy:` can also have its own indented block. Dedent to restore the previous expression or change speakers. Inside a block a colon in text remains literal. Outside it `.happy:` refers to `self`. Both ASCII and full-width colons work.

Separate one trailing option group from spoken text with whitespace. Use literal `ID`, `VOICE`, positive numeric `SPEED` or boolean `AUTO`. An ID is unique within the file. The optional player uses `VOICE` first, then `ID`. `AUTO: true` skips the default end confirmation. `[PAUSE]` still requests confirmation and `[WAIT 0.3]` delays the next fragment. Check the host before using timing tags. Unprocessed tags remain in the text.

For a chorus, use `mei,lin.smile: 欢迎！ [AS: 两人, ID: welcome]` or start an indented block with `mei,lin.smile:`. Commas may be Chinese or ASCII. List each actor once and use an expression shared by all. One spoken line produces one translation. `AS` overrides the display name for that line only. `LOG: false` omits it from the optional player backlog and seals the stage timeline. The VM retains `SayHistory`.

A reader can time the implicit end prompt using `plan.AutoPlaySeconds`. `AUTO: true` or `[>]` removes that prompt. Explicit confirms and waits stay in the plan. `LOG: false` affects the backlog independently of read status. Preview follows `@IF`, `@ELSEIF`, `@ELSE`, visible choices, random pools and scalar arguments to local calls and jumps. An unsupported action such as `@DO` stops the route.

With the optional player, write `\[PAUSE\]` to display the tag literally. Use `[-]` for an explicit confirmation. A final `[>]` before the option group suppresses the default prompt. In `等我[-]一下。[>]` the player clicks once after the first fragment. A mid-line `[>]` has no effect and is hidden. To migrate old scripts and translations, first replace the old `[-]` with `[WAIT 0.25]`, then replace the old `[>]` with `[-]` or `[PAUSE]`.


Use `@TEXT greeting` or `@TEXT letter.note` at column zero with a nonempty indented body. Keys are case-sensitive dotted identifiers, unique per file. Blank lines and comments are skipped. Write a single `>` for a blank line or `> @name` for a literal leading at sign. Colons, `{name}` and `${expr}` stay literal. Speaker cues, expressions, choices and commands belong in playable `@KOJO` sections. Missing text, duplicate keys and nested headers produce `ERA100`.

For a single value write `@TEXT reply: Meet at the pier`. To group short values, write `@TEXT` alone and indent one `key: value` per line at the same depth. Both `:` and `：` work. Dialogue, narration, choice labels and interpolated reasons can reference any key from the same file with `{#reply}`. Forward references work. Use `\{#reply}` to print the reference literally. A declaration's content is inserted once. It is never executed as script or scanned for more references. An unknown key reports `ERA100`.

```erk
// kojo/aria/daily_talk.erk
@TEXT letter.note
    明早九点见。
    我会留一把伞。

@TALK(PRIORITY: 250, ONCE: true)
@KOJO first_meet
    @TRANS "fade", { time: 1.5, bg: "night_street" }
    @BGM "night_theme"

    夜色降临，街道外下起了细雨。
    > 时间: 晚上九点，街灯刚刚亮起。
    aria.surprised: 咦？[WAIT 0.25]你这么晚还在这里吗？
    leo.smirk：哼，[shake]别浪费时间了。
    .smile: 一起加油吧，{player}！

    @IF aria.talents.lover
        .blush: 有你在真好，{player}！

    @CHOICE "solo" 独自迎战
        @DO world.dp += 100
    @CHOICE "coop" 和搭档配合 [LOCK: aria.favor < 50, REASON: "需要好感 >= 50"]
        aria.happy: 交给我吧！

    @DO {
        const bonus = Math.floor(aria.favor / 5)
        world.dp += bonus
    }
```

- Built-in `.erk` directives use **`@` and uppercase names** (`@KOJO`, `@FRAGMENT`, `@PRESET`, `@STATE`, `@LET`, `@SET`, `@LABEL`, `@ALIAS`, `@TALK`/`@EVENT`/`@COMMAND`/`@DAILY`, `@IMPORT`, `@IF`/`@ELSEIF`/`@ELSE`, `@MATCH`/`@CASE`, `@RANDOM`, `@WHILE`/`@BREAK`/`@CONTINUE`, `@CALL`/`@JUMP`, `@CHOICE`, `@DO`, `@RETURN`), while dialogue text supports any language.
- Finish a section after the last line. Both natural completion and `@RETURN` return `true`. Use `@RETURN false` for an unhandled result. An `@IF` or `@CHOICE` branch rejoins the enclosing section unless it exits explicitly.
- Call later sections by name with `@CALL greet` or `@CALL greet("星")`. The caller resumes even if the callee returns false. Use `@JUMP greet` to return its result directly.
- `@CHOICE` evaluates conditions once. `WHEN: false` hides the entry before `ask`. `LOCK: true` leaves it visible with an optional `REASON`. Return the string ID. Invalid or locked answers fall through without entering a branch. With no selectable entry the host prompt is skipped. Use explicit stable IDs when tracking choices.
- Use only the components installed by the host. Cast accepts `@SHOW aria smile left` (expression and position optional), `@HIDE aria` and `@HIDE_ALL`. Captions accept `@TITLE First day`, `@CAPTION The café opens.` and `@CLEAR`. Pacing accepts `@WAIT 0.5` in seconds and `@PAUSE` for confirmation. Audio accepts `@VOICE aria_01`, `@STOP_VOICE` and `@STOP_BGM`.
- `@SHOW`, `@HIDE` and `@VOICE` take whitespace-separated literal names. `@TITLE` and `@CAPTION` take one translatable literal line, including internal spaces. Attach parentheses directly for expressions, as in `@SHOW("aria", mood, "left")`. The space in `@CAPTION (closing)` keeps the parentheses as text. Older script-style commands such as `@BGM "night"` still take expressions.
- Files under `kojo/<chara_key>/*.erk` automatically bind `self` and `<chara_key>` to `Chara` (including per-character `expressions` whitelists) and extract `kojo.<chara_key>.*` localization keys.

- Prefer named placeholders such as `{player}` in translatable lines. Runtime interpolation such as `${aria.favor}` can trigger `ERA301` and fail `ers check --strict`.
- The host binds `aria`, `leo` and `world`, handles speech, narration and choices, and supplies `trans` and `bgm`. `Math.floor` requires `UseCoreStd()`. Preserve indentation under each directive.
- Declare a local with `@LET count = 2` and update it with `@SET count = count - 1`. In dialogue write `{count}`. Local lifetime ends with the enclosing block. Use `@SET` for visible locals or declared story state. See `ERA240` for scope errors.
- Declare `@STATE visits = 0` before the first section in each chapter using it. Share only scalar defaults with the same name and value. Reloading preserves zero, false and empty strings. Avoid collisions with parameters, locals and sections. Check `ERA243` for invalid or conflicting declarations. Standalone libraries receive values as arguments.
- Use boolean tests for `@IF`, `@ELSEIF`, `@WHILE`, `WHEN` and `LOCK`. Use `==` for comparison. Check `ERA241` for condition errors and `ERA204` for incompatible choice field types.
- `@PRESET` requires at least one inline-enabled stage command or a call to another preset. Write one action per line. Use `@MOVE {actor} left` for an action and `@CALL focus(actor)` for forwarding. A hook, recursive call, ordinary fragment, computed argument or spoken line produces `ERA242`.
- `ERA244` warns about unconditional section calls and local label jumps that form cycles. Put an exit condition before recurring calls. `ERA245` marks the first unreachable statement after a transfer. Labels start new entry points.
- `@FRAGMENT appear(actor: string, face: string = "smile")` may use `@SHOW {actor} {face} left`. It shares the file’s section namespace and cannot have a hook. Literal stage arguments substitute parameters and visible `@LET` names.
- `@IMPORT { appear } FROM "./entrance.erk"` imports an explicit fragment name. A library consists of one or more fragments or presets and optional local `@ALIAS` and `@TEXT` declarations. Avoid further imports, top-level actions and hooks in library files. Keep names distinct across imports and local sections.
- Editor actions follow the resolved library path. Use F12 to check the declaration and Quick Fix to add a missing name to an existing import. A preset can only import calls to other presets through its containing scene. Standalone libraries must remain free of imports.
- `[@SHOW mei smile left & @VOICE bell]` starts independent presentation actions together. Preserve the ampersand, both command prefixes and the single bracket pair during localization. Use adjacent brackets to order actions. A conflicting actor, cast reset or audio channel invalidates the group.
- `@SCENE harbor` cuts immediately and retains actors and audio. Other transitions default to 0.35 seconds. `@ANIMATE mei nod` defaults to 0.3 seconds. Use finite nonnegative decimal seconds, with zero for `cut`. Both commands also work inline. A group can change the scene once and animate distinct actors. Confirm supported presets with the host.
- `@MOVE mei right` preserves the visible actor's expression and defaults to 0.3 seconds. `@CAMERA right 1.15` takes a host anchor, a positive zoom (default 1) and a duration (default 0.35 seconds). A group can move distinct actors and change the camera once. `@CAMERA center` resets framing.
- `@FACE mei shy 0.18` changes expression and `@LOOK mei apron 0.3` changes appearance. The shown durations are the defaults. Show the actor first. Change only one property per actor in a parallel group. `[@FACE mei shy & @CAMERA left 1.1]` is valid. Separate a look and a face change on the same actor with adjacent groups.
- `@LOOK mei default` restores the default appearance. `@HIDE` discards the actor state. Transitions such as `@SCENE shop wipe_left 0.4` require a host supporting the named preset.
- To reuse a shot, define a preset in a library, import it with `@IMPORT { focus } FROM "./shots.erk"` and call `@CALL focus("mei", "left")` after showing the actor.

```erk
@PRESET focus(actor: string, side: string)
    @MOVE {actor} {side} 0.3
    @CAMERA {side} 1.12 0.35
```

- `@JUMP #end` targets `@LABEL end` in the same section. Place labels at the section body’s outer indentation, even when jumping from a choice or loop. Put shared locals before the first label and possible jump. Give loops a reachable exit.
- `@ALIAS 店长 = mei.smile` sets an expression for that alias. Explicit cues override it, nested lines inherit their parent and a chorus uses its first actor’s default. Ordinary `mei:` keeps its normal expression.
- `[@SCENE harbor fade 0.4]`, `[@ANIMATE mei nod]`, `[@MOVE mei right]`, `[@CAMERA right 1.15]`, `[@LOOK mei apron]`, `[@FACE mei smile]`, `[@SHOW mei smile left]`, `[@HIDE mei]`, `[@HIDE_ALL]`, `[@VOICE bell]`, `[@STOP_VOICE]`, `[@STOP_BGM]` and `[@CLEAR]` provide inline data. Check host support and keep the cues intact when translating. Script calls inside brackets are invalid.
- `@ALIAS 店长 = mei` applies to dialogue cues in this file, including `店长,lin:`. Do not chain aliases. Keep `AS` for a display override.
- `@CALL greet(guest: "星", count: 2)` binds to `@KOJO greet(guest: string, count: int = 1)`. Write positional arguments first. Use `{guest}` in the section, leaving undeclared placeholders untouched. The callee evaluates defaults. Local sections and imported fragments share these binding rules.
- Start the file with `@FILE_TAGS("romance")` to cover the opening, every section and every fragment. Only blank lines and comments may precede it. Use `@TAGS("daily")` above `@KOJO` for extra requirements on one section. It can appear on either side of `@EVENT("visit")`. The hook form `@EVENT("visit", TAGS: ["daily"])` also works. Tags are trimmed, case-insensitive, nonempty string literals. All listed tags must be enabled. Multiple hooks on the same section share the union of their tags. Player preferences belong to the host. A filtered section returns `false` without consuming `ONCE`.
- Indent single lines inside `@RANDOM` or use `@CASE [TAGS: "daily", WHEN: open, WEIGHT: 3]` blocks throughout the pool. Tags are checked first. Conditions run once. Only eligible weights are evaluated. Empty draws consume no random number. Within `@CHOICE`, quote the ID directly and place metadata after the label. `TAGS` and `WHEN` control visibility and `LOCK` marks a visible option as locked.
- `@TALK` maps to `Talk`. An `[EraKojoHook]` can define a different canonical name, parameters and aliases. Use `[EraKojoLibrary]` to declare commands and metadata. See [C# integration](csharp-interop-and-backends.md).
