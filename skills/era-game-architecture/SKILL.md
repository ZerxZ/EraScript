---
name: era-game-architecture
description: >
  Design modern Era / SLG / character-driven game systems in EraScript (.erc / .ers / .erk)
  using object-first typed data models, 3-mode talents (bool / graded / enum), declarative
  6-kind .erc configs, and text-first .erk kojo scripts. Explicitly rejects legacy EraBasic /
  ERB / Emuera ork-tech patterns (numeric CSV arrays, RESULT/RESULTS globals, TRYCALLFORM,
  GOTO). Use when designing game data schemas, character state models, turn/time loops, or
  kojo systems in EraScript.
---

# Modern Era Game Architecture (Anti-Ork-Tech)

Architectural guide for building Era-genre character & simulation games on EraScript without
inheriting legacy EraBasic / Emuera technical debt.

## Non-Negotiable Anti-Ork-Tech Rules

1. **Zero EraBasic/ERB legacy patterns**: never model or imitate `RESULT`/`RESULTS` global return
   registers, `TRYCALLFORM` dynamic string-concatenated function dispatch, `FULLRESET` global
   filter buckets, `GOTO`/`$LABEL` spaghetti jumps, or `#DIM` flat global scratchpads.
2. **Zero parallel multi-dimensional CSV arrays**: legacy Era games had no objects and simulated
   entities with 20 parallel numeric index tables (`Base`/`Abl`/`Exp`/`Palam`/`Source`/`Juel`/
   `Mark`/`Equip`/`Tequip`/`FLAG`/`CFLAG`/`TFLAG`/`TCVAR`/`CSTR`). **Never clone those 20 CSV
   tables as `.erc` keywords.** Use typed objects, structs/records, and nested maps instead.
3. **Strictly English built-in keywords**: `.ers`, `.erc`, and `.erk` keywords and schema field
   keys are strictly English ASCII; display text, names, labels, and dialogue support any Unicode
   language.
4. **Use `talent`, never `trait`**: the Era character quality/素質 concept is named `talent`
   (`talent` block, `talents`, `add_talents`, `remove_talents`) to avoid colliding with the
   programming-language `trait` concept.

## Lean 6-Kind Object-First `.erc` Core

Built-in `.erc` config blocks are intentionally restricted to **6 orthogonal kinds** (hosts can
register additional domain-specific kinds via `HostTypeCatalog.RegisterConfigKind`):

| Kind | Role | Key Modern Fields |
| :--- | :--- | :--- |
| `game` | Global game metadata & starting state | `name`, `version`, `min_save_version`, `starting_coins` |
| `chara` | Character definition (object-first) | `id`, `name`, `call_name`, `color`, `kojo_style`, `bio`, `stamina`, `energy`, `favor`, `talents`/`add_talents`/`remove_talents`, `skills`, `relations`, `schedule` |
| `talent` | 3-mode character quality schema | `name`, `category`, `desc`, `order`, `kind` (`"bool"` \| `"graded"` \| `"enum"`), `min`, `max`, `values`, `default`, `labels` |
| `item` | Consumable / equipment / key item | `name`, `price`, `consumable`, `max_stack`, `desc` |
| `location` | Map node / room / venue | `name`, `desc`, `connections`, `tags` |
| `flag` | Typed save/session flag schema | `name`, `scope` (`"global"` \| `"session"` \| `"chara"`), `type`, `default` |

## 3-Mode `talent` System (Compile-Time Checked via `ERA222`)

1. **`bool` (default)**: presence/absence quality (`"barista_ace"`, `"gentle"`). Declared in
   `chara` via `add_talents("barista_ace")` or `set_talent("barista_ace", true)`.
2. **`graded`**: bounded integer spectrum (`kind: "graded"`, `min`, `max`, `default`, `labels`).
   Example: `bravery` with `set_range(-1, 1)` (`-1`: 怯懦, `0`: 普通, `1`: 坚毅). Out-of-range
   values fail at compile time with `ERA222`.
3. **`enum`**: closed string set (`kind: "enum"`, `values`, `labels`). Example: `element` with
   `set_values("light", "dark", "earth", "water", "fire", "wind")`. Unknown values fail with `ERA222`.

In `.ers` and `.erk`, `chara.talents.<key>` is statically typed according to its `talent` block
(`bool`, `int`, or `string`).

## 6 Modern Era System Pillars

1. **Object-First Entity Graph**: Characters, locations, and items are typed records/host objects,
   not numeric index offsets into global arrays.
2. **Explicit Save-State Lifetimes**: Separate persistent save state (`global` / `chara` flags),
   per-day/session transient state, and per-scene local variables — never dump everything into
   numbered `FLAG[102]` / `CFLAG:50`.
3. **Structured Command & Hook Registry**: Register commands and narrative hooks declaratively
   (`@Talk`, `@Event`, `@Command`, or host-registered hooks) with typed priority/conditions instead
   of `TRYCALLFORM COM_ABLE{X}`.
4. **Text-First `.erk` Kojo Separation**: Keep character dialogue and branching choices in `.erk`
   (`@TALK`, `@KOJO`, `@IF`, `@CHOICE`, `@DO`, `@RETURN`), delegating non-trivial calculations to
   `.ers` system modules.
5. **Typed Schedule & Time-Slot Loop**: Model daily routines with named time slots (`morning`,
   `afternoon`, `evening`) and location keys (`"counter"`, `"terrace"`), not opaque integer ticks.
6. **Built-in Localization & Visual Tooling**: Every player-facing string in `.erc` (`name`, `desc`,
   `bio`) and `.erk` dialogue flows automatically into ParaTranz JSON / PO / Godot CSV and
   `EraScript.Studio`.

## References

- Load [references/era-system-and-erc-blueprint.md](./references/era-system-and-erc-blueprint.md)
  for legacy-to-modern migration mappings and full `.erc` / `.ers` / `.erk` blueprints.
