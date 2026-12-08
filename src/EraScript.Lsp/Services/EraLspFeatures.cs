using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

/// <summary>
/// EraScript LSP 核心智能功能引擎：
/// 完整覆盖 <c>.ers</c> / <c>.erc</c> / <c>.erk</c> / <c>.lua</c> 互操作场景的实时诊断、
/// 上下文智能补全（含多行链式调用、<c>this</c> 私有成员、<c>with</c> 字段、类型标注、素質/表情/占位符）、
/// 悬停文档、跨文件跳转定义、参数签名提示、文档大纲、Inlay Hints 与语义着色。
/// </summary>
public sealed partial class EraLspFeatures(EraLspWorkspace workspace)
{
    private readonly EraLspWorkspace _workspace = workspace;

    private static readonly Dictionary<string, string> BuiltInDocs = new(StringComparer.Ordinal)
    {
        // 内置类型与 StringBuilder
        ["Result"] = "内置零异常错误传播容器 `Result<T, E>`，配合 `Ok(value)`、`Err(error)` 与后缀 `?` 运算符使用。",
        ["Ok"] = "构造成功态 `Result<T, E>` 值。",
        ["Err"] = "构造错误态 `Result<T, E>` 值。",
        ["StringBuilder"] = "内置零 Lua 标准库依赖的高性能字符串构建器（分治归并 $O(N \\log N)$ + 结果缓存），专为代码生成与多行文本排版设计。",
        ["StringBuilder.length"] = "当前已写入的 UTF-8 字符（Rune）总数（只读）。",
        ["StringBuilder.is_empty"] = "缓冲区是否为空（只读）。",
        ["StringBuilder.indent_level"] = "当前缩进层级（只读，每级 4 空格）。",
        ["StringBuilder.append"] = "追加任意值并返回 `this`（支持链式调用）。",
        ["StringBuilder.append_line"] = "追加可选内容及换行符 `\\n`，返回 `this`。",
        ["StringBuilder.append_join"] = "使用分隔符 `sep` 连接数组/列表 `items` 并追加，返回 `this`。",
        ["StringBuilder.append_lines"] = "逐行追加数组/列表中的每一项（每项后自动换行），返回 `this`。",
        ["StringBuilder.append_indent"] = "先写入当前缩进空格，再追加可选内容，返回 `this`。",
        ["StringBuilder.append_indent_line"] = "先写入当前缩进空格，再追加可选内容并换行，返回 `this`。",
        ["StringBuilder.indent"] = "增加缩进层级（默认 +1），返回 `this`。",
        ["StringBuilder.dedent"] = "减少缩进层级（默认 -1，不低于 0），返回 `this`。",
        ["StringBuilder.clear"] = "清空缓冲区并重置缩进层级为 0，返回 `this`。",
        ["StringBuilder.to_string"] = "归并输出最终字符串（带内部缓存）。",

        // 领域核心类型与演出函数
        ["Chara"] = "角色实体对象，包含属性（`name`/`call_name`/`favor`/`stamina`/`energy`）、素質袋 `talents`、标志袋 `flags` 与表情对话方法（如 `smile(...)`）。",
        ["World"] = "全局世界状态对象，包含 `day`、`dp`、`slot`、`location` 与全局标志袋 `flags`。",
        ["nar"] = "输出旁白文本（自动纳入本地化词条提取）。",
        ["say"] = "以指定角色与表情输出台词。",
        ["ask"] = "弹出交互选项列表并返回玩家选中的选项 ID。",
        ["trans"] = "执行舞台转场（如 `trans(\"fade\", { time: 1.2, bg: \"...\" })`）。",
        ["toast"] = "弹出轻量提示条（自动纳入本地化提取）。",
        ["debug_log"] = "向宿主输出调试日志。",
        ["bgm"] = "切换或播放背景音乐（BGM）。",
        ["sfx"] = "播放音效（SFX）。",
        ["se"] = "播放音效（SE）。",
        ["bg"] = "切换背景立绘/场景图。",
        ["camera_zoom"] = "调整舞台镜头缩放倍率。",

        // build.ers Xmake DSL
        ["set_project"] = "【build.ers】设置当前工作台项目名，并重置作用域至根描述域。",
        ["set_version"] = "【build.ers / .erc】设置版本号（如 `\"0.2.0\"`）。",
        ["set_target_lua"] = "【build.ers】设置目标 Lua 标准（`lua51` / `luajit` / `lua52` / `lua53` / `lua54` / `luau`）。",
        ["set_outdir"] = "【build.ers】设置构建产物输出目录及是否落盘 `.lua` 文件。",
        ["add_rules"] = "【build.ers】启用内置或自定义编译规则（如 `era.strict_roles`、`era.emit_annotations`、`era.emit_meta`）。",
        ["add_defines"] = "【build.ers】注入编译期常量宏（供 `#assert` / `#run` 使用）。",
        ["add_files"] = "【build.ers】按 Glob 模式添加参与编译的 `.erc` / `.ers` / `.erk` 文件。",
        ["remove_files"] = "【build.ers】从已添加的文件集合中排除匹配 Glob 的文件。",
        ["add_generators"] = "【build.ers】为当前目标启用源代码生成器（如 `era.auto_summary`、`era.erc_catalog` 或自定义生成器）。",
        ["add_i18n"] = "【build.ers】启用多格式本地化导出（`json` / `po` / `csv` / `tsv` / `godot_csv`）。",
        ["includes"] = "引入其他 `build.ers` / 生成器脚本 / 自定义命名 `.erc` 模板文件（同目录或祖先目录中的 `_defaults.erc` / `defaults.erc` 已默认自动继承，无需重复写 `includes`）。",
        ["defaults"] = "【.erc】声明默认属性作用域，可按实体类型限定（如 `defaults(\"chara\")` / `defaults(\"item\")`），配合 `_defaults.erc` 自动继承至同目录与子目录。",
        ["defaults_end"] = "【.erc】显式闭合当前 `defaults(...)` 作用域块。",
        ["no_auto_defaults"] = "【.erc】显式阻断当前文件（及若位于 `_defaults.erc` 时其子目录）从祖先目录 `_defaults.erc` / `defaults.erc` 自动继承默认配置。",
        ["target"] = "【build.ers】开启一个构建目标作用域（与 `target_end()` 配对）。",
        ["target_end"] = "【build.ers】结束当前 `target(...)` 作用域。",
        ["option"] = "【build.ers】声明一个可配置的构建开关选项（与 `option_end()` 配对）。",
        ["option_end"] = "【build.ers】结束当前 `option(...)` 作用域。",
        ["rule"] = "【build.ers】声明一个可复用的构建规则（与 `rule_end()` 配对）。",
        ["rule_end"] = "【build.ers】结束当前 `rule(...)` 作用域。",
        ["generator"] = "【build.ers】声明一个自定义纯 EraScript 源代码生成器（与 `generator_end()` 配对）。",
        ["generator_end"] = "【build.ers】结束当前 `generator(...)` 作用域。",
        ["on_generate"] = "【build.ers】注册源代码生成回调 `ctx => { ... }`，读取项目 AST 并调用 `ctx.add_source(...)` 产出强类型源码。",
        ["has_config"] = "【build.ers】判断某 `option(...)` 开关是否为真。",
        ["get_config"] = "【build.ers】读取某 `option(...)` 的当前配置值。",

        // .erc 配置块与动词文档
        ["game"] = "【.erc】声明游戏全局配置块（名称、版本、初始资金等）。",
        ["game_end"] = "【.erc】显式闭合当前 `game(...)` 作用域块。",
        ["chara"] = "【.erc】声明角色实体配置块（推荐每角色一文件放在 `data/chara/*.erc`）。",
        ["chara_end"] = "【.erc】显式闭合当前 `chara(...)` 作用域块。",
        ["talent"] = "【.erc】声明素質定义块，支持 `bool` / `graded` / `enum` 三种形态。",
        ["talent_end"] = "【.erc】显式闭合当前 `talent(...)` 作用域块。",
        ["flag"] = "【.erc】声明游戏状态标志定义块。",
        ["flag_end"] = "【.erc】显式闭合当前 `flag(...)` 作用域块。",
        ["item"] = "【.erc】声明道具配置块。",
        ["item_end"] = "【.erc】显式闭合当前 `item(...)` 作用域块。",
        ["location"] = "【.erc】声明场景地点配置块。",
        ["location_end"] = "【.erc】显式闭合当前 `location(...)` 作用域块。",
        ["extends"] = "【.erc】继承同类型基类实体的全部字段与集合（如 `extends(\"base_staff\")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。",
        ["inherit"] = "【.erc】`extends(...)` 的等价别名，继承同类型基类实体。",
        ["mod"] = "【mod.erc】声明社区 Mod 包清单块（如 `mod(\"festival_event\")`）。",
        ["mod_end"] = "【mod.erc】显式闭合当前 `mod(...)` 作用域块。",
        ["set_author"] = "【mod.erc】设置 Mod 作者署名。",
        ["set_min_game_version"] = "【mod.erc】设置 Mod 要求的最低宿主游戏版本号。",
        ["set_workshop_id"] = "【mod.erc】设置创意工坊 / 社区仓库条目 ID。",
        ["set_load_order"] = "【mod.erc】设置 Mod 拓扑加载同层排序权重（整数，越小越先加载）。",
        ["set_allow_override_base"] = "【mod.erc】是否允许覆写宿主基础包同名配置项。",
        ["add_dependencies"] = "【mod.erc】追加强依赖的前置 Mod ID（可附带 `@>=1.0.0` 版本约束）。",
        ["add_load_after"] = "【mod.erc】追加软性加载顺序约束：在指定 Mod 之后加载。",
        ["add_load_before"] = "【mod.erc】追加软性加载顺序约束：在指定 Mod 之前加载。",
        ["add_incompatible_with"] = "【mod.erc】声明与当前 Mod 互斥冲突的 Mod ID 列表。",
        ["set_id"] = "【.erc】设置实体唯一数值 ID。",
        ["set_name"] = "【.erc】设置实体或配置项显示名称。",
        ["set_call_name"] = "【.erc chara】设置角色日常称呼。",
        ["set_color"] = "【.erc chara】设置角色主题色（Hex，如 `\"#60a5fa\"`）。",
        ["set_kojo_style"] = "【.erc chara】设置角色口上语气风格标签。",
        ["set_bio"] = "【.erc chara】设置角色简介。",
        ["add_talents"] = "【.erc chara】追加一个或多个布尔素質键（支持静态白名单校验）。",
        ["set_talents"] = "【.erc chara】覆写角色的布尔素質集合（替换通过 `includes` 继承的默认素質）。",
        ["remove_talents"] = "【.erc chara】从通过 `includes` 继承的默认素質中移除指定素質。",
        ["set_talent"] = "【.erc chara】设置分级（`graded`）或枚举（`enum`）素質的初始值。",
        ["set_expressions"] = "【.erc chara】覆写该角色允许使用的立绘表情白名单。",
        ["add_expressions"] = "【.erc chara】追加该角色可用的立绘表情。",
        ["set_min"] = "【.erc talent】设置 `graded` 素質最小值下限。",
        ["set_max"] = "【.erc talent】设置 `graded` 素質最大值上限。",
        ["set_hidden"] = "【.erc talent】是否对玩家界面隐藏该素質。",
        ["set_connections"] = "【.erc location】覆写与当前地点直连的相邻地点键列表。",
        ["add_connections"] = "【.erc location】追加相邻地点键。",
        ["set_tags"] = "【.erc】覆写实体标签列表（如 `indoor`、`public`、`shop`）。",
        ["add_tags"] = "【.erc】追加实体标签。",
        ["set_skills"] = "【.erc chara】设置角色初始技能等级表。",
        ["set_skill"] = "【.erc chara】设置单个技能的初始等级（如 `set_skill(barista, 3)`）。",
        ["set_relations"] = "【.erc chara】设置角色间相性关系表。",
        ["set_relation"] = "【.erc chara】设置与单个角色的关系相性值（如 `set_relation(leo, 45)`）。",
        ["set_favor"] = "【.erc chara】设置角色初始好感度。",
        ["set_stamina"] = "【.erc chara】设置角色初始体力上限。",
        ["set_energy"] = "【.erc chara】设置角色初始精力上限。",
        ["set_schedule"] = "【.erc chara】设置角色不同时段（morning/afternoon/evening）的所在地点。",
        ["set_schedule_slot"] = "【.erc chara】设置单个时段（morning/afternoon/evening/night）的所在地点。",
        ["set_kind"] = "【.erc talent】设置素質形态：`\"bool\"`（布尔）/ `\"graded\"`（分级）/ `\"enum\"`（枚举）。",
        ["set_range"] = "【.erc talent】设置 `graded` 素質的 `(min, max)` 合法取值区间。",
        ["set_values"] = "【.erc talent】设置 `enum` 素質允许的离散字符串值白名单。",
        ["set_labels"] = "【.erc talent】设置分级/枚举取值对应的界面显示文案。",
        ["set_default"] = "【.erc / build.ers】设置素質、标志或构建选项的默认值。",
        ["set_category"] = "【.erc】设置素質或道具的分类标签。",
        ["set_desc"] = "【.erc】设置描述说明文案。",
        ["set_order"] = "【.erc】设置界面展示排序权重。",
        ["set_scope"] = "【.erc flag】设置标志作用域（`global` / `chara` / `session`）。",
        ["set_type"] = "【.erc flag】设置标志数据类型（`bool` / `int` / `string`）。",
        ["set_price"] = "【.erc item】设置道具价格。",
        ["set_consumable"] = "【.erc item】设置道具是否为消耗品。",
        ["set_max_stack"] = "【.erc item】设置道具最大堆叠数量。",
        ["set_starting_coins"] = "【.erc game】设置新游戏初始资金。",
        ["set_min_save_version"] = "【.erc game】设置兼容的最低存档版本号。",

        // .erk 口上指令文档
        ["KOJO"] = "【.erk】声明一个口上演出段落入口：`@KOJO section_name`。",
        ["TALK"] = "【.erk】日常对话口上钩子特性：`@TALK(PRIORITY: 250, ONCE: true)`。",
        ["EVENT"] = "【.erk】剧情事件口上钩子特性：`@EVENT(PRIORITY: 200)`。",
        ["COMMAND"] = "【.erk】指令交互口上钩子特性：`@COMMAND(\"cmd\")`。",
        ["DAILY"] = "【.erk】每日定时触发口上钩子特性：`@DAILY(PRIORITY: 100)`。",
        ["IMPORT"] = "【.erk】导入外部 `.ers` 模块符号：`@IMPORT { sym } FROM \"../../scripts/models.ers\"`。",
        ["IF"] = "【.erk】口上条件分支：`@IF aria.talents.barista_ace`。",
        ["ELSEIF"] = "【.erk】口上否则如果分支：`@ELSEIF aria.favor >= 30`。",
        ["ELSE"] = "【.erk】口上否则分支：`@ELSE`。",
        ["CHOICE"] = "【.erk】交互选项分支：`@CHOICE \"id\" 选项文案 [WHEN: ..., LOCK: ..., REASON: \"...\"]`。",
        ["DO"] = "【.erk】在口上中执行单行 EraScript 语句（`@DO aria.favor += 8`）或多行代码块（`@DO { ... }`）。",
        ["RETURN"] = "【.erk】结束当前口上段落并返回结果（`@RETURN true`）。",
        ["PRIORITY"] = "【.erk 特性参数】口上触发优先级（数值越大越优先匹配）。",
        ["ONCE"] = "【.erk 特性参数】是否仅触发一次（`true` / `false`）。",
        ["WHEN"] = "【.erk @CHOICE】仅当条件表达式为真时才显示该选项。",
        ["LOCK"] = "【.erk @CHOICE】当条件表达式为真时灰显锁定该选项（可配合 `REASON` 显示锁定提示）。",
        ["REASON"] = "【.erk @CHOICE】选项被 `LOCK` 锁定时显示给玩家的提示文案。",
    };

    private static readonly Dictionary<string, FunctionType> ErcVerbSignatures = new(StringComparer.Ordinal)
    {
        ["game"] = new FunctionType([("key", EraType.String, true)], EraType.Void),
        ["game_end"] = new FunctionType([], EraType.Void),
        ["chara"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["chara_end"] = new FunctionType([], EraType.Void),
        ["talent"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["talent_end"] = new FunctionType([], EraType.Void),
        ["flag"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["flag_end"] = new FunctionType([], EraType.Void),
        ["item"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["item_end"] = new FunctionType([], EraType.Void),
        ["location"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["location_end"] = new FunctionType([], EraType.Void),
        ["mod"] = new FunctionType([("mod_id", EraType.String, false)], EraType.Void),
        ["mod_end"] = new FunctionType([], EraType.Void),
        ["defaults"] = new FunctionType([("target_kind", EraType.String, true)], EraType.Void),
        ["defaults_end"] = new FunctionType([], EraType.Void),
        ["no_auto_defaults"] = new FunctionType([], EraType.Void),
        ["includes"] = new FunctionType([("path", EraType.String, false)], EraType.Void),
        ["extends"] = new FunctionType([("base_key", EraType.String, false)], EraType.Void),
        ["inherit"] = new FunctionType([("base_key", EraType.String, false)], EraType.Void),
        ["set_id"] = new FunctionType([("id", EraType.Int, false)], EraType.Void),
        ["set_name"] = new FunctionType([("name", EraType.String, false)], EraType.Void),
        ["set_call_name"] = new FunctionType([("call_name", EraType.String, false)], EraType.Void),
        ["set_color"] = new FunctionType([("hex_color", EraType.String, false)], EraType.Void),
        ["set_kojo_style"] = new FunctionType([("style", EraType.String, false)], EraType.Void),
        ["set_bio"] = new FunctionType([("bio", EraType.String, false)], EraType.Void),
        ["add_talents"] = new FunctionType([("talents", EraType.String, false)], EraType.Void),
        ["set_talents"] = new FunctionType([("talents", EraType.String, false)], EraType.Void),
        ["remove_talents"] = new FunctionType([("talents", EraType.String, false)], EraType.Void),
        ["set_talent"] = new FunctionType([("key", EraType.String, false), ("value", EraType.Any, false)], EraType.Void),
        ["set_expressions"] = new FunctionType([("expressions", EraType.String, false)], EraType.Void),
        ["add_expressions"] = new FunctionType([("expressions", EraType.String, false)], EraType.Void),
        ["set_skills"] = new FunctionType([("skills", EraType.Any, false)], EraType.Void),
        ["set_skill"] = new FunctionType([("skill_key", EraType.String, false), ("level", EraType.Int, false)], EraType.Void),
        ["set_relations"] = new FunctionType([("relations", EraType.Any, false)], EraType.Void),
        ["set_relation"] = new FunctionType([("chara_key", EraType.String, false), ("affinity", EraType.Int, false)], EraType.Void),
        ["set_favor"] = new FunctionType([("favor", EraType.Int, false)], EraType.Void),
        ["set_stamina"] = new FunctionType([("stamina", EraType.Int, false)], EraType.Void),
        ["set_energy"] = new FunctionType([("energy", EraType.Int, false)], EraType.Void),
        ["set_schedule"] = new FunctionType([("schedule", EraType.Any, false)], EraType.Void),
        ["set_schedule_slot"] = new FunctionType([("slot", EraType.String, false), ("location_key", EraType.String, false)], EraType.Void),
        ["set_kind"] = new FunctionType([("kind", EraType.String, false)], EraType.Void),
        ["set_range"] = new FunctionType([("min", EraType.Int, false), ("max", EraType.Int, false)], EraType.Void),
        ["set_min"] = new FunctionType([("min", EraType.Int, false)], EraType.Void),
        ["set_max"] = new FunctionType([("max", EraType.Int, false)], EraType.Void),
        ["set_hidden"] = new FunctionType([("hidden", EraType.Bool, false)], EraType.Void),
        ["set_values"] = new FunctionType([("values", EraType.String, false)], EraType.Void),
        ["set_labels"] = new FunctionType([("labels", EraType.Any, false)], EraType.Void),
        ["set_default"] = new FunctionType([("value", EraType.Any, false)], EraType.Void),
        ["set_category"] = new FunctionType([("category", EraType.String, false)], EraType.Void),
        ["set_desc"] = new FunctionType([("description", EraType.String, false)], EraType.Void),
        ["set_order"] = new FunctionType([("order", EraType.Int, false)], EraType.Void),
        ["set_scope"] = new FunctionType([("scope", EraType.String, false)], EraType.Void),
        ["set_type"] = new FunctionType([("type", EraType.String, false)], EraType.Void),
        ["set_price"] = new FunctionType([("price", EraType.Int, false)], EraType.Void),
        ["set_consumable"] = new FunctionType([("consumable", EraType.Bool, false)], EraType.Void),
        ["set_max_stack"] = new FunctionType([("max_stack", EraType.Int, false)], EraType.Void),
        ["set_connections"] = new FunctionType([("locations", EraType.String, false)], EraType.Void),
        ["add_connections"] = new FunctionType([("locations", EraType.String, false)], EraType.Void),
        ["set_tags"] = new FunctionType([("tags", EraType.String, false)], EraType.Void),
        ["add_tags"] = new FunctionType([("tags", EraType.String, false)], EraType.Void),
        ["set_version"] = new FunctionType([("version", EraType.String, false)], EraType.Void),
        ["set_min_save_version"] = new FunctionType([("min_version", EraType.String, false)], EraType.Void),
        ["set_starting_coins"] = new FunctionType([("coins", EraType.Int, false)], EraType.Void),
        ["set_author"] = new FunctionType([("author", EraType.String, false)], EraType.Void),
        ["set_min_game_version"] = new FunctionType([("min_game_version", EraType.String, false)], EraType.Void),
        ["set_workshop_id"] = new FunctionType([("workshop_id", EraType.String, false)], EraType.Void),
        ["set_load_order"] = new FunctionType([("load_order", EraType.Int, false)], EraType.Void),
        ["set_allow_override_base"] = new FunctionType([("allow", EraType.Bool, false)], EraType.Void),
        ["add_dependencies"] = new FunctionType([("mod_ids", EraType.String, false)], EraType.Void),
        ["add_load_after"] = new FunctionType([("mod_ids", EraType.String, false)], EraType.Void),
        ["add_load_before"] = new FunctionType([("mod_ids", EraType.String, false)], EraType.Void),
        ["add_incompatible_with"] = new FunctionType([("mod_ids", EraType.String, false)], EraType.Void),
    };

    private static readonly (string Name, string Detail, string? Snippet)[] ErsKeywords =
    [
        ("const", "声明不可变常量", "const ${1:name} = $0"),
        ("let", "声明可变变量", "let ${1:name} = $0"),
        ("function", "声明函数", "function ${1:name}(${2:params}) {\n    $0\n}"),
        ("export", "导出模块符号", null),
        ("import", "导入其他模块导出符号", "import { ${1:Symbol} } from \"./${2:module}.ers\""),
        ("from", "指定 import 模块路径", null),
        ("class", "声明类（支持主构造与接口实现）", "class ${1:Name}(${2:public field: string}) {\n    $0\n}"),
        ("partial", "声明可跨文件/生成器合并的分部类型", "partial class ${1:Name} {\n    $0\n}"),
        ("record", "声明不可变记录值类型（支持 with 复制）", "record ${1:Name}(${2:field: string})"),
        ("interface", "声明结构化接口契约", "interface ${1:IName} {\n    ${2:method}(): ${3:void}\n}"),
        ("enum", "声明强类型枚举", "enum ${1:Name} {\n    ${2:Member},\n}"),
        ("new", "构造类或内置对象实例", "new ${1:StringBuilder}($0)"),
        ("this", "当前类实例引用", null),
        ("public", "公开成员访问修饰符", null),
        ("private", "私有成员访问修饰符", null),
        ("readonly", "只读字段修饰符", null),
        ("static", "静态成员修饰符", null),
        ("get", "只读计算属性访问器", "public get ${1:prop}: ${2:bool} => $0"),
        ("if", "条件分支语句", "if (${1:cond}) {\n    $0\n}"),
        ("else", "条件否则分支", null),
        ("switch", "模式匹配分支（支持 #complete / #through）", "switch (${1:value}) {\n    case ${2:_}:\n        $0\n}"),
        ("case", "switch 匹配分支", null),
        ("when", "模式匹配守卫条件", null),
        ("with", "不可变 record 属性覆写拷贝", "with { ${1:field}: ${2:value} }"),
        ("for", "增强迭代循环（隐式 it / it_index，支持 < 逆序）", "for (${1:items}) {\n    $0\n}"),
        ("while", "条件循环语句", "while (${1:cond}) {\n    $0\n}"),
        ("return", "函数返回语句", null),
        ("break", "跳出当前循环", null),
        ("continue", "继续下一轮循环", null),
        ("defer", "作用域退出时逆序执行的延迟清理语句（Jai）", "defer $0"),
        ("using", "将对象成员展开引入当前词法作用域（Jai）", "using $0"),
        ("in", "零分配成员包含检查（`x in arr`）", null),
        ("not", "逻辑取反 / `not in`", null),
        ("is", "空值判断（`is null` / `is not null`）", null),
        ("true", "布尔真字面量", null),
        ("false", "布尔假字面量", null),
        ("null", "空值字面量", null),
    ];

    private static readonly (string Name, string Detail, string Snippet)[] Directives =
    [
        ("#assert", "编译期静态断言（条件为假直接阻断编译）", "#assert(${1:cond}, \"${2:message}\")"),
        ("#run", "编译期常量求值表达式", "#run (${1:expr})"),
        ("#complete", "强制枚举 switch 穷尽检查（漏分支报错）", "#complete"),
        ("#through", "显式级联穿透到下一个 switch case（Jai）", "#through"),
    ];

    private static readonly (string Name, string Detail, string Snippet)[] BuiltInDecorators =
    [
        ("@AutoSummary", "内置源代码生成器：为 partial class 自动生成 `public describe(): string`", "@AutoSummary"),
        ("@AutoSnapshot", "自定义源代码生成器：为 partial class 自动生成 `to_snapshot()` 与 `snapshot_fields()`", "@AutoSnapshot"),
        ("@Talk", "角色日常对话口上钩子", "@Talk(priority: ${1:100}, once: ${2:false})"),
        ("@Event", "剧情事件钩子", "@Event(priority: ${1:100})"),
        ("@Command", "指令交互钩子", "@Command(\"${1:cmd}\")"),
        ("@Daily", "每日定时触发钩子", "@Daily(priority: ${1:100})"),
    ];

    private static readonly (string Label, string Detail, string SnippetWithoutAt)[] KojoDirectives =
    [
        ("@KOJO", "声明口上段落入口", "KOJO ${1:section_name}\n    $0"),
        ("@TALK", "日常对话口上钩子特性", "TALK(PRIORITY: ${1:200}, ONCE: ${2:false})"),
        ("@EVENT", "剧情事件口上钩子特性", "EVENT(PRIORITY: ${1:200})"),
        ("@COMMAND", "指令交互口上钩子特性", "COMMAND(\"${1:cmd}\")"),
        ("@DAILY", "每日事件口上钩子特性", "DAILY(PRIORITY: ${1:100})"),
        ("@IMPORT", "导入外部 .ers 模块符号", "IMPORT { ${1:Symbol} } FROM \"${2:../../scripts/models.ers}\""),
        ("@IF", "口上条件分支", "IF ${1:aria.favor >= 30}\n    $0"),
        ("@ELSEIF", "口上否则如果分支", "ELSEIF ${1:cond}\n    $0"),
        ("@ELSE", "口上否则分支", "ELSE\n    $0"),
        ("@MATCH", "口上模式匹配多分支分发（支持 #complete）", "MATCH ${1:world.slot}\n    @CASE ${2:\"morning\"}\n        $0"),
        ("@CASE", "@MATCH 或 @RANDOM 分支条目", "CASE ${1:_}\n    $0"),
        ("@RANDOM", "随机 / 加权 / 带条件口上台词池", "RANDOM\n    @CASE [WEIGHT: ${1:1}]\n        $0"),
        ("@WHILE", "口上循环块（如反复交互菜单）", "WHILE ${1:cond}\n    $0"),
        ("@BREAK", "跳出当前 @WHILE 循环", "BREAK"),
        ("@CONTINUE", "继续下一次 @WHILE 循环迭代", "CONTINUE"),
        ("@CALL", "调用同文件或导入的口上段落", "CALL ${1:section_name}"),
        ("@JUMP", "跳转到目标口上段落并返回", "JUMP ${1:section_name}"),
        ("@CHOICE", "玩家交互选项（支持 [WHEN/LOCK/REASON] 与 ${expr}）", "CHOICE \"${1:id}\" ${2:选项文本}\n    $0"),
        ("@DO", "执行单行或多行 EraScript 动作语句", "DO ${1:aria.favor += 5}"),
        ("@RETURN", "结束当前口上段落并返回值", "RETURN ${1:true}"),
    ];

    private static readonly (string Label, string Detail, string Snippet)[] ErcTopLevelBlocks =
    [
        ("game", "声明游戏全局配置块", "game(\"${1:game_id}\")\n    set_name(\"${2:游戏名}\")\n    set_version(\"${3:0.1.0}\")"),
        ("chara", "声明角色实体配置块", "chara(\"${1:chara_key}\")\n    set_id(${2:1001})\n    set_name(\"${3:角色名}\")\n    set_call_name(\"${4:称呼}\")\n    set_bio(\"${5:简介}\")"),
        ("talent", "声明素質定义块（bool / graded / enum）", "talent(\"${1:talent_key}\")\n    set_name(\"${2:素質名}\")\n    set_category(\"${3:personality}\")\n    set_desc(\"${4:说明}\")"),
        ("flag", "声明游戏标志定义块", "flag(\"${1:flag_key}\")\n    set_name(\"${2:标志名}\")\n    set_scope(\"${3:global}\")\n    set_type(\"${4:bool}\")\n    set_default(${5:false})"),
        ("item", "声明道具配置块", "item(\"${1:item_key}\")\n    set_name(\"${2:道具名}\")\n    set_category(\"${3:consumable}\")\n    set_price(${4:100})"),
        ("location", "声明地点场景配置块", "location(\"${1:loc_key}\")\n    set_name(\"${2:地点名}\")\n    set_desc(\"${3:地点描述}\")"),
        ("includes", "显式引入自定义命名 .erc 模板文件（_defaults.erc 会自动继承）", "includes(\"${1:../custom_template.erc}\")"),
        ("defaults", "声明默认属性块（可按实体类型限定，如 defaults(\"chara\")）", "defaults(\"${1:chara}\")\n    $0"),
        ("no_auto_defaults", "阻断从祖先目录 _defaults.erc 自动继承默认配置", "no_auto_defaults()"),
        ("const", "声明编译期常量", "const ${1:NAME} = ${2:0}"),
        ("#assert", "编译期静态断言", "#assert(${1:cond}, \"${2:message}\")"),
    ];

    // =========================================================================
    // 1. Diagnostics
    // =========================================================================

    public IReadOnlyList<LspDiagnostic> GetDiagnostics(AnalyzedDocument doc)
    {
        var result = new List<LspDiagnostic>(doc.CompileResult.Diagnostics.Count);
        foreach (var d in doc.CompileResult.Diagnostics)
        {
            if (!string.IsNullOrEmpty(d.Span.FilePath) &&
                !d.Span.FilePath.StartsWith('<') &&
                !PathEquals(d.Span.FilePath, doc.FilePath))
            {
                continue;
            }

            int sev = d.Severity switch
            {
                DiagnosticSeverity.Error => LspDiagnosticSeverity.Error,
                DiagnosticSeverity.Warning => LspDiagnosticSeverity.Warning,
                _ => LspDiagnosticSeverity.Information,
            };

            result.Add(new LspDiagnostic(
                SpanToRange(d.Span, doc.Lines),
                sev,
                d.Code,
                "EraScript",
                d.Message));
        }

        return result;
    }

}
