---
name: era-game-architecture
description: >
  Design EraScript game data, character state, talent schemas, turn loops and dialogue hooks.
  Use when splitting a game into .erc, .ers and .erk files or migrating numeric EraBasic tables.
---

# Character-driven games in EraScript

## Plan data and behavior separately

1. Choose stable entity keys. Map old numeric IDs to keys at the migration boundary. Keep one definition per entity and use typed objects for state. Return values directly instead of sharing `RESULT` registers.
2. Split configuration by domain, such as `data/items.erc` and `data/locations.erc`, and by character under `data/chara/`. Share initial values in `_defaults.erc`. Put shared calculations in `scripts/` and dialogue under `kojo/<character-key>/`.
3. Identify which state persists across sessions and which resets per scene. Keep static configuration, mutable character instances and serialized save data distinct. Use `[EraSerializable]` for supported host DTOs. Supply the in-game objects to the runtime before invoking their hooks.
4. Use the built-in `talent` scope for character qualities. Built-in names use English spellings. Display text and registered aliases can use Unicode.

## Lean 6-Kind Object-First `.erc` Core

Built-in `.erc` config blocks are intentionally restricted to **6 orthogonal kinds** (hosts can
register additional domain-specific kinds via `[EraConfig]` and the generated `RegisterToCatalog`):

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
2. **`graded`**: bounded integer spectrum (`set_kind(graded)`, `min`, `max`, `default`, `labels`).
   Example: `bravery` with `set_range(-1, 1)` (`-1`: 怯懦, `0`: 普通, `1`: 坚毅). Out-of-range
   values fail at compile time with `ERA222`.
3. **`enum`**: closed string set (`set_kind("enum")`, `values`, `labels`). Example: `element` with
   `set_values("light", "dark", "earth", "water", "fire", "wind")`. Unknown values fail with `ERA222`.

In `.ers` and `.erk`, `chara.talents.<key>` is statically typed according to its `talent` block
(`bool`, `int`, or `string`).

## Wire a scene

Apply player preferences before loading the session. Use `@FILE_TAGS` and `@TAGS` for script or story content, `set_file_tags` and `set_event_tags` for configuration, and `set_event_tags` on `mod(...)` for a whole package. Give the entry point and any optional resources matching tags. Keep an untagged fallback when a route can disappear. Pass the same `vm.EventFilter` to the Mod loader and static configuration readers.

Keep speaker IDs, scene references and ordering in `.erc`. Put every line of dialogue in `.erk`. Use `@TEXT greeting` for a line a menu reads directly and `@KOJO` for performed dialogue. Resolve static keys within the selected scene, validate required keys at load time and keep UI labels separate from character lines.

Use a speaker block for consecutive lines and dedent to change actors. Preserve one stable `ID` per recorded line and resolve `VOICE` keys in the host. For synchronous VMs, enqueue a detached `EraDialoguePlan` for the UI to play.

Keep shared scene cues in standalone libraries of `@PRESET` and `@FRAGMENT` sections. Use `EraStageTimeline` for reversible presentation state only. The game owns player identity, scene progress, the furthest read line and durable results. Seal history before committing a branch, purchase or reward. Restoring a line must never re-run game logic.

Use `@SCENE` for the background and `@ANIMATE` for transient gestures. Validate keys and presets in the content layer. Persist the route version and reading position separately from world state. Redraw the saved background and actors without replaying gestures or rewards. A mid-line checkpoint must not mark the sentence as read.

Define recurring shots as parameterized `@PRESET` blocks using inline-enabled commands. Compose shots with `@CALL` using literals or the current preset’s parameters. Keep scenes with dialogue in `@FRAGMENT` blocks. For `[@MOVE mei right & @MOVE jo left & @CAMERA right 1.15]`, check final slot occupancy after applying both moves so a swap is valid. Validate actor availability, anchors and zoom limits in the host. Store the final camera and cast, and apply those targets immediately when motion is reduced or reading resumes.

For projects that keep actors in multiple config families, list the additional kinds in `erascript.actorConfigKinds`. Keep names unique across families. The language server prefers `chara` and uses the configured order for other kinds. Put a separate `stage-resources.json` at each content root that needs independent suggestions.

Use `@LET` and `@SET` for block-local story values. Pass explicit arguments into reusable sections. Use `@STATE` for scalar chapter progress shared on a VM. Give unrelated routes distinct keys. Keep relationships and save storage in the host. Save `StoryState.Capture()` alongside the other game data and reset it on a new game. Resolve language variants under the original package owner using `EraResourceResolver` and retain a neutral fallback for essential imagery.

Resolve portraits by actor, appearance and expression in the owning content pack. Preserve the active appearance when falling back to a neutral expression. Check transitions and artwork in the host and the authoring tool using the same rules. On restore, apply the target texture immediately. Track changes to standalone `@LOOK` and `@FACE` directives in the reading revision.

- Define referenced characters, locations and talents in the same workspace. Use `set_relation(leo, 45)` and `set_schedule_slot(morning, counter)` for individual map entries. Check duplicate keys or numeric IDs (`ERA228`) and dangling references (`ERA229`).
- For host-defined IDs, declare `[EraReference("location")]` on a string, list or map value. For a character relationship map, use `[EraReference("chara", MapKey = true)]`. Run workspace checks after collecting the entire content pack. Mark partial catalogs explicitly only where a missing target kind is expected.
- In strict projects, place `@TALK(PRIORITY: 250, ONCE: true)` on the line above `@KOJO opening` in `.erk`. Use `@IF`, `@CHOICE` and `@DO` for local decisions. Keep reusable calculations in `.ers`. Use `@IMPORT` for script dependencies.
- Decide whether the host should invoke every handler or stop at the first `true` return using `stopOnHandled: true`. A natural `@KOJO` ending and a bare `@RETURN` both return `true`. Use `@RETURN false` to let the next handler try. Exercise both an eligible and a locked choice. The host implements `ask`, character dialogue and stage functions.
- Extend the game with `[EraKojoHook]` for new events and `[EraKojoLibrary]` plus `[EraKojoCommand]` for actions. Register descriptors in each consuming catalog and install executable commands on the selected VM.
- Check extracted `ParaTranzEntries` for dialogue, choice labels and translatable config fields. Mark custom text actions with `Localized = true`. Preserve placeholders and pacing tags in translations.

## References

- Load [references/era-system-and-erc-blueprint.md](./references/era-system-and-erc-blueprint.md)
  for legacy-to-modern migration mappings and full `.erc` / `.ers` / `.erk` blueprints.
