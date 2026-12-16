# EraScript 配置参考

由 `ers schema` 从配置描述符生成。`...` 表示可传多个值，`?` 标记可选参数。

`set_file_tags(...tag: string)` 写在文件最前面，标签必须全部开启，才会加载这份配置。

## `chara`

声明角色实体配置块（推荐每角色一文件放在 data/chara/*.erc）。

注册表 `Charas`。键必填。支持继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `bio` | `string` |  | 设置角色人物简介 |  |
| `call_name` | `string` |  | 设置角色日常称呼 |  |
| `color` | `string` |  | 设置角色主题色（Hex） |  |
| `energy` | `int` |  | 设置初始精力上限 |  |
| `expressions` | `string[]` |  | 覆写角色允许的表情白名单（免引号） |  |
| `favor` | `int` |  | 设置初始好感度 |  |
| `id` | `int` |  | 设置角色唯一数值 ID |  |
| `kojo_style` | `string` |  | 设置口上语气风格标签（免引号） |  |
| `name` | `string` |  | 设置角色全名 |  |
| `relations` | `Map<string, int>` |  | 设置与其他角色的关系相性表 | 映射键引用 chara（目标目录为空时跳过） |
| `schedule` | `Map<string, string>` |  | 设置日程地点安排（免引号） | 映射值引用 location（目标目录为空时跳过） |
| `skills` | `Map<string, int>` |  | 设置角色初始技能等级表 |  |
| `stamina` | `int` |  | 设置初始体力上限 |  |
| `talents` | `Map<string, any> / string[]` |  | 覆写角色布尔素質列表（免引号） |  |

| 动词 | 说明 |
|---|---|
| `add_expressions(...expressions: string)` | 【.erc chara】追加 expressions 列表项 |
| `add_talents(...talents: string)` | 【.erc chara】追加 talents 列表项 |
| `chara_end()` | 【.erc】显式闭合当前 `chara(...)` 作用域块。 |
| `extends(base_key: string)` | 【.erc】继承同类型基类实体的全部字段与集合（如 `extends("base_key")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。 |
| `remove_expressions(...expressions: string)` | 【.erc chara】移除继承的 expressions 列表项 |
| `remove_talents(...talents: string)` | 【.erc chara】移除继承的 talents 列表项 |
| `set_bio(bio: string)` | 【.erc chara】设置角色人物简介 |
| `set_call_name(call_name: string)` | 【.erc chara】设置角色日常称呼 |
| `set_color(color: string)` | 【.erc chara】设置角色主题色（Hex） |
| `set_energy(energy: int)` | 【.erc chara】设置初始精力上限 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_expressions(...expressions: string)` | 【.erc chara】覆写角色允许的表情白名单（免引号） |
| `set_favor(favor: int)` | 【.erc chara】设置初始好感度 |
| `set_id(id: int)` | 【.erc chara】设置角色唯一数值 ID |
| `set_kojo_style(kojo_style: string)` | 【.erc chara】设置口上语气风格标签（免引号） |
| `set_name(name: string)` | 【.erc chara】设置角色全名 |
| `set_relation(chara_key: string, affinity: int)` | 【.erc chara】设置与单个角色的关系相性 映射键引用 chara（目标目录为空时跳过） |
| `set_relations(relations: Map<string, int>)` | 【.erc chara】设置与其他角色的关系相性表 映射键引用 chara（目标目录为空时跳过） |
| `set_schedule(schedule: Map<string, string>)` | 【.erc chara】设置日程地点安排（免引号） 映射值引用 location（目标目录为空时跳过） |
| `set_schedule_slot(slot: string, location_key: string)` | 【.erc chara】设置单个时段的所在地点 映射值引用 location（目标目录为空时跳过） |
| `set_skill(skill_key: string, level: int)` | 【.erc chara】设置单个技能初始等级 |
| `set_skills(skills: Map<string, int>)` | 【.erc chara】设置角色初始技能等级表 |
| `set_stamina(stamina: int)` | 【.erc chara】设置初始体力上限 |
| `set_talent(key: string, value?: any)` | 【.erc chara】设置分级或枚举素質值（免引号） |
| `set_talents(...talents: string)` | 【.erc chara】覆写角色布尔素質列表（免引号） |

## `flag`

声明游戏状态标志定义块。

注册表 `Flags`。键必填。支持继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `default` | `any` |  | 设置默认值 |  |
| `desc` | `string` |  | 设置标志说明 |  |
| `name` | `string` |  | 设置标志显示名称 |  |
| `scope` | `string` |  | 设置标志作用域 | 允许 global / chara / session（忽略大小写） |
| `type` | `string` |  | 设置标志类型 | 允许 bool / int / float / string（忽略大小写） |

| 动词 | 说明 |
|---|---|
| `extends(base_key: string)` | 【.erc】继承同类型基类实体的全部字段与集合（如 `extends("base_key")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。 |
| `flag_end()` | 【.erc】显式闭合当前 `flag(...)` 作用域块。 |
| `set_default(default: any)` | 【.erc flag】设置默认值 |
| `set_desc(desc: string)` | 【.erc flag】设置标志说明 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_name(name: string)` | 【.erc flag】设置标志显示名称 |
| `set_scope(scope: string)` | 【.erc flag】设置标志作用域 允许 global / chara / session（忽略大小写） |
| `set_type(type: string)` | 【.erc flag】设置标志类型 允许 bool / int / float / string（忽略大小写） |

## `game`

声明游戏全局配置块（名称、版本、初始资金等）。

注册表 `Game`。键可省略。禁止继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `min_save_version` | `string` |  | 设置兼容的最低存档版本 |  |
| `name` | `string` |  | 设置游戏标题 |  |
| `starting_coins` | `int` |  | 设置新游戏初始资金 |  |
| `version` | `string` |  | 设置游戏版本号 |  |

| 动词 | 说明 |
|---|---|
| `game_end()` | 【.erc】显式闭合当前 `game(...)` 作用域块。 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_min_save_version(min_save_version: string)` | 【.erc game】设置兼容的最低存档版本 |
| `set_name(name: string)` | 【.erc game】设置游戏标题 |
| `set_starting_coins(starting_coins: int)` | 【.erc game】设置新游戏初始资金 |
| `set_version(version: string)` | 【.erc game】设置游戏版本号 |

## `item`

声明道具配置块。

注册表 `Items`。键必填。支持继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `category` | `string` |  | 设置道具分类（免引号） |  |
| `consumable` | `bool` |  | 是否为消耗品 |  |
| `desc` | `string` |  | 设置道具说明 |  |
| `max_stack` | `int` |  | 最大堆叠上限 | 范围 [1, 2147483647] |
| `name` | `string` |  | 设置道具名称 |  |
| `price` | `int` |  | 设置价格 | 范围 [0, 2147483647] |
| `tags` | `string[]` |  | 设置道具标签（免引号） |  |

| 动词 | 说明 |
|---|---|
| `add_tags(...tags: string)` | 【.erc item】追加 tags 列表项 |
| `extends(base_key: string)` | 【.erc】继承同类型基类实体的全部字段与集合（如 `extends("base_key")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。 |
| `item_end()` | 【.erc】显式闭合当前 `item(...)` 作用域块。 |
| `remove_tags(...tags: string)` | 【.erc item】移除继承的 tags 列表项 |
| `set_category(category: string)` | 【.erc item】设置道具分类（免引号） |
| `set_consumable(consumable: bool)` | 【.erc item】是否为消耗品 |
| `set_desc(desc: string)` | 【.erc item】设置道具说明 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_max_stack(max_stack: int)` | 【.erc item】最大堆叠上限 范围 [1, 2147483647] |
| `set_name(name: string)` | 【.erc item】设置道具名称 |
| `set_price(price: int)` | 【.erc item】设置价格 范围 [0, 2147483647] |
| `set_tags(...tags: string)` | 【.erc item】设置道具标签（免引号） |

## `location`

声明场景地点配置块。

注册表 `Locations`。键必填。支持继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `connections` | `string[]` |  | 覆写相邻可通行地点列表（免引号） | 列表元素引用 location（目标目录为空时跳过） |
| `desc` | `string` |  | 设置地点说明 |  |
| `name` | `string` |  | 设置地点名称 |  |
| `tags` | `string[]` |  | 设置地点场景标签（免引号） |  |

| 动词 | 说明 |
|---|---|
| `add_connections(...connections: string)` | 【.erc location】追加 connections 列表项 列表元素引用 location（目标目录为空时跳过） |
| `add_tags(...tags: string)` | 【.erc location】追加 tags 列表项 |
| `extends(base_key: string)` | 【.erc】继承同类型基类实体的全部字段与集合（如 `extends("base_key")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。 |
| `location_end()` | 【.erc】显式闭合当前 `location(...)` 作用域块。 |
| `remove_connections(...connections: string)` | 【.erc location】移除继承的 connections 列表项 列表元素引用 location（目标目录为空时跳过） |
| `remove_tags(...tags: string)` | 【.erc location】移除继承的 tags 列表项 |
| `set_connections(...connections: string)` | 【.erc location】覆写相邻可通行地点列表（免引号） 列表元素引用 location（目标目录为空时跳过） |
| `set_desc(desc: string)` | 【.erc location】设置地点说明 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_name(name: string)` | 【.erc location】设置地点名称 |
| `set_tags(...tags: string)` | 【.erc location】设置地点场景标签（免引号） |

## `mod`

声明社区 Mod 包清单配置块。

键必填。禁止继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `allow_override_base` | `bool` | allow_override_base_files | 是否允许覆写宿主基础包同名文件 |  |
| `author` | `string` |  | 设置 Mod 作者署名 |  |
| `dependencies` | `string[]` |  | 声明强依赖的前置 Mod ID 列表 |  |
| `desc` | `string` | description | 设置 Mod 简介说明 |  |
| `incompatible_with` | `string[]` |  | 声明互斥冲突的 Mod ID 列表 |  |
| `load_after` | `string[]` |  | 声明软性后置加载约束 |  |
| `load_before` | `string[]` |  | 声明软性前置加载约束 |  |
| `load_order` | `int` |  | 设置同层拓扑加载权重（越小越先加载） |  |
| `min_game_version` | `string` |  | 设置兼容的最低宿主游戏版本号 |  |
| `name` | `string` |  | 设置 Mod 显示名称 |  |
| `tags` | `string[]` |  | 设置 Mod 分类标签 |  |
| `version` | `string` |  | 设置 Mod 版本号（SemVer） |  |
| `workshop_id` | `int` |  | 设置创意工坊条目 ID |  |

| 动词 | 说明 |
|---|---|
| `add_dependencies(...dependencies: string)` | 【.erc mod】追加 dependencies 列表项 |
| `add_incompatible_with(...incompatible_with: string)` | 【.erc mod】追加 incompatible_with 列表项 |
| `add_load_after(...load_after: string)` | 【.erc mod】追加 load_after 列表项 |
| `add_load_before(...load_before: string)` | 【.erc mod】追加 load_before 列表项 |
| `add_tags(...tags: string)` | 【.erc mod】追加 tags 列表项 |
| `mod_end()` | 【.erc】显式闭合当前 `mod(...)` 作用域块。 |
| `set_allow_override_base(allow_override_base: bool)` | 【.erc mod】是否允许覆写宿主基础包同名文件 |
| `set_allow_override_base_files(allow_override_base: bool)` | 【.erc mod】是否允许覆写宿主基础包同名文件 |
| `set_author(author: string)` | 【.erc mod】设置 Mod 作者署名 |
| `set_dependencies(...dependencies: string)` | 【.erc mod】声明强依赖的前置 Mod ID 列表 |
| `set_desc(desc: string)` | 【.erc mod】设置 Mod 简介说明 |
| `set_description(desc: string)` | 【.erc mod】设置 Mod 简介说明 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_incompatible_with(...incompatible_with: string)` | 【.erc mod】声明互斥冲突的 Mod ID 列表 |
| `set_load_after(...load_after: string)` | 【.erc mod】声明软性后置加载约束 |
| `set_load_before(...load_before: string)` | 【.erc mod】声明软性前置加载约束 |
| `set_load_order(load_order: int)` | 【.erc mod】设置同层拓扑加载权重（越小越先加载） |
| `set_min_game_version(min_game_version: string)` | 【.erc mod】设置兼容的最低宿主游戏版本号 |
| `set_name(name: string)` | 【.erc mod】设置 Mod 显示名称 |
| `set_tags(...tags: string)` | 【.erc mod】设置 Mod 分类标签 |
| `set_version(version: string)` | 【.erc mod】设置 Mod 版本号（SemVer） |
| `set_workshop_id(workshop_id: int)` | 【.erc mod】设置创意工坊条目 ID |

## `talent`

声明素質定义块（支持 bool / graded / enum 三种形态）。

注册表 `Talents`。键必填。支持继承。

| 字段 | 类型 | 别名 | 说明 | 约束 |
|---|---|---|---|---|
| `category` | `string` |  | 设置素質分类（免引号） |  |
| `default` | `any` |  | 设置默认值 |  |
| `desc` | `string` |  | 设置素質描述 |  |
| `hidden` | `bool` |  | 是否对玩家界面隐藏 |  |
| `kind` | `string` |  | 设置素質形态（int 兼容 graded） | 允许 bool / graded / enum / int（忽略大小写） |
| `labels` | `Map<string, string>` |  | 设置分级/枚举值对应的显示文案映射 |  |
| `max` | `int` |  | 设置 graded 素質最大值上限 |  |
| `min` | `int` |  | 设置 graded 素質最小值下限 |  |
| `name` | `string` |  | 设置素質显示名称 |  |
| `order` | `int` |  | 设置显示排序权重 |  |
| `values` | `string[]` |  | 设置 enum 素質允许的离散值列表（免引号） |  |

| 动词 | 说明 |
|---|---|
| `add_values(...values: string)` | 【.erc talent】追加 values 列表项 |
| `extends(base_key: string)` | 【.erc】继承同类型基类实体的全部字段与集合（如 `extends("base_key")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。 |
| `set_category(category: string)` | 【.erc talent】设置素質分类（免引号） |
| `set_default(default: any)` | 【.erc talent】设置默认值 |
| `set_desc(desc: string)` | 【.erc talent】设置素質描述 |
| `set_event_tags(...tag: string)` | 每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。 |
| `set_hidden(hidden: bool)` | 【.erc talent】是否对玩家界面隐藏 |
| `set_kind(kind: string)` | 【.erc talent】设置素質形态（int 兼容 graded） 允许 bool / graded / enum / int（忽略大小写） |
| `set_labels(labels: Map<string, string>)` | 【.erc talent】设置分级/枚举值对应的显示文案映射 |
| `set_max(max: int)` | 【.erc talent】设置 graded 素質最大值上限 |
| `set_min(min: int)` | 【.erc talent】设置 graded 素質最小值下限 |
| `set_name(name: string)` | 【.erc talent】设置素質显示名称 |
| `set_order(order: int)` | 【.erc talent】设置显示排序权重 |
| `set_range(min: int, max: int)` | 【.erc talent】设置 graded 素質取值区间 (min, max) |
| `set_values(...values: string)` | 【.erc talent】设置 enum 素質允许的离散值列表（免引号） |
| `talent_end()` | 【.erc】显式闭合当前 `talent(...)` 作用域块。 |
