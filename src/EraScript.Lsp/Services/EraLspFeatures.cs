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
public sealed class EraLspFeatures(EraLspWorkspace workspace)
{
    private readonly EraLspWorkspace _workspace = workspace;

    private static readonly Dictionary<string, string> BuiltInDocs = new(StringComparer.Ordinal)
    {
        // 内置类型与 StringBuilder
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
        ["includes"] = "引入其他 `build.ers` / 生成器脚本 / `.erc` 公共默认模板文件。",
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
        ["chara"] = "【.erc】声明角色实体配置块（推荐每角色一文件放在 `data/chara/*.erc`）。",
        ["talent"] = "【.erc】声明素質定义块，支持 `bool` / `graded` / `enum` 三种形态。",
        ["flag"] = "【.erc】声明游戏状态标志定义块。",
        ["item"] = "【.erc】声明道具配置块。",
        ["location"] = "【.erc】声明场景地点配置块。",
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
        ["set_relations"] = "【.erc chara】设置角色间相性关系表。",
        ["set_favor"] = "【.erc chara】设置角色初始好感度。",
        ["set_stamina"] = "【.erc chara】设置角色初始体力上限。",
        ["set_energy"] = "【.erc chara】设置角色初始精力上限。",
        ["set_schedule"] = "【.erc chara】设置角色不同时段（morning/afternoon/evening）的所在地点。",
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
        ["game"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["chara"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["talent"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["flag"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["item"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["location"] = new FunctionType([("key", EraType.String, false)], EraType.Void),
        ["includes"] = new FunctionType([("path", EraType.String, false)], EraType.Void),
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
        ["set_relations"] = new FunctionType([("relations", EraType.Any, false)], EraType.Void),
        ["set_favor"] = new FunctionType([("favor", EraType.Int, false)], EraType.Void),
        ["set_stamina"] = new FunctionType([("stamina", EraType.Int, false)], EraType.Void),
        ["set_energy"] = new FunctionType([("energy", EraType.Int, false)], EraType.Void),
        ["set_schedule"] = new FunctionType([("schedule", EraType.Any, false)], EraType.Void),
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
        ("@CHOICE", "玩家交互选项（支持 [WHEN/LOCK/REASON]）", "CHOICE \"${1:id}\" ${2:选项文本}\n    $0"),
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
        ("includes", "继承公共默认 .erc 模板文件", "includes(\"${1:../base_defaults.erc}\")"),
        ("defaults", "声明文件级默认属性块", "defaults {\n    $0\n}"),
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

    // =========================================================================
    // 2. Completion
    // =========================================================================

    public LspCompletionList GetCompletions(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        int col = Math.Clamp(pos.Character, 0, line.Length);
        string prefix = line[..col];

        // A. 字符串路径补全：import ... from "./|" 或 includes("./|")
        if (TryGetPathCompletionContext(prefix, out string partialPath))
        {
            return new LspCompletionList(false, CompleteRelativePaths(doc, partialPath));
        }

        // B. import { | } from "./models.ers" 或 "../lua/plain_utils.lua" 导出符号补全
        if (TryGetImportSymbolsContext(line, col, out string? importModulePath) && importModulePath is not null)
        {
            return new LspCompletionList(false, CompleteImportSymbols(doc, importModulePath));
        }

        // C. .erk 口上文件专属补全
        if (doc.FileKind == EraFileKind.Kojo)
        {
            return CompleteInKojo(doc, pos, line, prefix);
        }

        // D. .erc 静态配置文件专属补全
        if (doc.FileKind == EraFileKind.Config)
        {
            var ercItems = TryCompleteInConfig(doc, pos, line, prefix);
            if (ercItems is not null)
            {
                return new LspCompletionList(false, ercItems);
            }
        }

        // E. 通用 EraScript 表达式与作用域补全
        return CompleteInScript(doc, pos, line, prefix);
    }

    private LspCompletionList CompleteInScript(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        // 0. 已知字符串实参白名单补全（build.ers / 生成器 / 舞台函数，防止手填字符串拼错）
        var scriptStrItems = TryCompleteKnownScriptStringArg(doc, prefix);
        if (scriptStrItems is not null)
        {
            return new LspCompletionList(false, scriptStrItems);
        }

        // 1. 成员访问补全（支持单行 `sb.` 与多行链式 `sb.append_line("x")\n  .indent()\n  .`）
        if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, prefix, out string receiverExpr))
        {
            var receiverType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr);
            if (receiverType is not null)
            {
                bool allowPrivate = string.Equals(receiverExpr.Trim(), "this", StringComparison.Ordinal);
                return new LspCompletionList(false, BuildMemberCompletions(receiverType, doc, allowPrivate));
            }
        }

        // 2. Record `expr with { | }` 字段补全
        var withMatch = Regex.Match(prefix, @"([A-Za-z_][A-Za-z0-9_.\(\)]*)\s+with\s*\{[^}]*$");
        if (withMatch.Success)
        {
            var targetType = ResolveExpressionTypeForCursor(doc, pos.Line, withMatch.Groups[1].Value);
            if (targetType?.UnwrapNullable() is RecordType rec)
            {
                var fields = rec.Fields.Select(kv => new LspCompletionItem(
                    kv.Key,
                    LspCompletionItemKind.Field,
                    kv.Value.ToString(),
                    MakeDoc($"覆写 `{rec.Name}.{kv.Key}` 字段。"),
                    $"{kv.Key}: ${{1}}",
                    LspInsertTextFormat.Snippet,
                    SortText: "0_" + kv.Key)).ToList();
                return new LspCompletionList(false, fields);
            }
        }

        // 3. 编译期指令 #...
        if (Regex.IsMatch(prefix, @"#[A-Za-z_]*$"))
        {
            var items = Directives.Select(d => new LspCompletionItem(
                d.Name,
                LspCompletionItemKind.Keyword,
                d.Detail,
                null,
                d.Snippet.TrimStart('#'),
                LspInsertTextFormat.Snippet,
                FilterText: d.Name)).ToList();
            return new LspCompletionList(false, items);
        }

        // 4. 装饰器 @...
        if (Regex.IsMatch(prefix, @"@[A-Za-z_]*$"))
        {
            var items = BuiltInDecorators.Select(d => new LspCompletionItem(
                d.Name,
                LspCompletionItemKind.Event,
                d.Detail,
                null,
                d.Snippet.TrimStart('@'),
                LspInsertTextFormat.Snippet,
                FilterText: d.Name)).ToList();
            return new LspCompletionList(false, items);
        }

        // 5. `new |` 优先补全可实例化类（StringBuilder + 当前与导入的类）
        if (Regex.IsMatch(prefix, @"\bnew\s+[A-Za-z_0-9]*$"))
        {
            var ctorItems = new List<LspCompletionItem>();
            foreach (var (name, t) in CollectAllKnownTypes(doc))
            {
                if (t is ClassType)
                {
                    ctorItems.Add(new LspCompletionItem(
                        name,
                        LspCompletionItemKind.Class,
                        $"class {name}",
                        MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                        $"{name}($0)",
                        LspInsertTextFormat.Snippet,
                        SortText: "0_" + name));
                }
            }

            return new LspCompletionList(false, ctorItems);
        }

        // 6. 类型标注位置（如 `x: |` / `): |` / `let a: |`）：置顶全部已知类型
        if (IsTypeAnnotationPosition(prefix))
        {
            var typeItems = new List<LspCompletionItem>();
            var seenTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, t) in CollectAllKnownTypes(doc))
            {
                if (!seenTypes.Add(name)) continue;
                int kind = t switch
                {
                    ClassType => LspCompletionItemKind.Class,
                    InterfaceType => LspCompletionItemKind.Interface,
                    EnumType => LspCompletionItemKind.Enum,
                    RecordType => LspCompletionItemKind.Struct,
                    _ => LspCompletionItemKind.Keyword,
                };
                typeItems.Add(new LspCompletionItem(
                    name,
                    kind,
                    t.ToString(),
                    MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                    SortText: (t is PrimitiveType ? "0_" : "1_") + name));
            }

            if (seenTypes.Add("Map"))
            {
                typeItems.Add(new LspCompletionItem("Map", LspCompletionItemKind.Class, "Map<K, V>", MakeDoc("内置泛型键值映射容器 `Map<K, V>`。"), "Map<${1:string}, ${2:any}>", LspInsertTextFormat.Snippet, SortText: "1_Map"));
            }

            return new LspCompletionList(false, typeItems);
        }

        // 7. 常规标识符 / 类型 / 全局 / 关键字补全
        var result = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddItem(LspCompletionItem item)
        {
            if (seen.Add(item.Label)) result.Add(item);
        }

        // 7a. 当前作用域局部变量、参数、it/it_index、this、using 展开成员
        var scopeSymbols = CollectScopeSymbols(doc, pos.Line);
        foreach (var (name, info) in scopeSymbols)
        {
            AddItem(new LspCompletionItem(
                name,
                info.Kind,
                info.Type.ToString(),
                info.Doc is not null ? MakeDoc(info.Doc) : null,
                SortText: "0_" + name));
        }

        // 7b. 顶层声明与导入符号（含从 .ers 与 .lua 导入的强类型函数/常量/类型）
        if (doc.CompileResult.TypeInfo is { } typeInfo)
        {
            foreach (var (name, fnType) in typeInfo.Functions)
            {
                AddItem(new LspCompletionItem(
                    name,
                    LspCompletionItemKind.Function,
                    fnType.ToString(),
                    SortText: "1_" + name));
            }

            foreach (var (name, symType) in typeInfo.TopLevelSymbols)
            {
                AddItem(new LspCompletionItem(
                    name,
                    TypeToCompletionKind(symType),
                    symType.ToString(),
                    SortText: "1_" + name));
            }
        }

        // 7c. 类型目录（StringBuilder, Map, int, string, 用户/导入 class/record/enum/interface）
        foreach (var (name, t) in CollectAllKnownTypes(doc))
        {
            int kind = t switch
            {
                ClassType => LspCompletionItemKind.Class,
                InterfaceType => LspCompletionItemKind.Interface,
                EnumType => LspCompletionItemKind.Enum,
                RecordType => LspCompletionItemKind.Struct,
                _ => LspCompletionItemKind.Keyword,
            };
            AddItem(new LspCompletionItem(
                name,
                kind,
                t.ToString(),
                MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                SortText: "2_" + name));
        }

        AddItem(new LspCompletionItem("Map", LspCompletionItemKind.Class, "Map<K, V>", MakeDoc("内置泛型键值映射容器 `Map<K, V>`。"), "Map<${1:string}, ${2:any}>", LspInsertTextFormat.Snippet, SortText: "2_Map"));

        // 7d. 宿主全局符号（Math, Str, Rng, CafeApi, guest, world, aria, leo, build.ers DSL, .meta.lua 模块等）
        foreach (var (name, gType) in doc.Catalog.Globals)
        {
            string? docText = BuiltInDocs.GetValueOrDefault(name);
            if (docText is null && _workspace.Characters.TryGetValue(name, out var charaInfo))
            {
                docText = FormatErcEntityDoc(charaInfo);
            }

            AddItem(new LspCompletionItem(
                name,
                TypeToCompletionKind(gType),
                gType.ToString(),
                MakeDoc(docText),
                SortText: "3_" + name));
        }

        // 7e. 关键字与代码片段
        foreach (var (kw, detail, snippet) in ErsKeywords)
        {
            AddItem(new LspCompletionItem(
                kw,
                LspCompletionItemKind.Keyword,
                detail,
                null,
                snippet,
                snippet is not null ? LspInsertTextFormat.Snippet : LspInsertTextFormat.PlainText,
                SortText: "4_" + kw));
        }

        return new LspCompletionList(false, result);
    }

    private LspCompletionList CompleteInKojo(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        string trimmedPrefix = prefix.TrimStart();

        // 1. 行首 @ 指令补全（例如 `@` / `@C` / `@IF`）
        if (Regex.IsMatch(trimmedPrefix, @"^@[A-Za-z_]*$"))
        {
            return new LspCompletionList(false, KojoDirectives.Select((d, idx) => new LspCompletionItem(
                d.Label,
                LspCompletionItemKind.Keyword,
                d.Detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(d.Label.TrimStart('@'))),
                d.SnippetWithoutAt,
                LspInsertTextFormat.Snippet,
                SortText: $"0_{idx:D2}_{d.Label}",
                FilterText: d.Label)).ToList());
        }

        // 2. 角色表情括号补全：aria(| / aria(sm| / (| / (sm|
        var exprMatch = Regex.Match(trimmedPrefix, @"^(?:([A-Za-z_][A-Za-z0-9_]*))?\(([A-Za-z_]*)$");
        if (exprMatch.Success)
        {
            var expressions = doc.Catalog.DefaultExpressions;
            var items = expressions.OrderBy(e => e, StringComparer.Ordinal).Select(expr => new LspCompletionItem(
                expr,
                LspCompletionItemKind.EnumMember,
                "角色表情",
                MakeDoc($"使用表情 `{expr}` 发言。"),
                SortText: "0_" + expr)).ToList();
            return new LspCompletionList(false, items);
        }

        // 3. @DO / @IF / @ELSEIF / @RETURN / [WHEN: ...] / [LOCK: ...] / 多行 @DO { ... } 内部：完整 EraScript 补全！
        if (TryStripKojoScriptPrefix(trimmedPrefix, out string scriptPrefix))
        {
            return CompleteInScript(doc, pos, line, scriptPrefix);
        }

        if (Regex.IsMatch(prefix, @"\[(WHEN|LOCK)\s*:[^\]]*$"))
        {
            int colonIdx = prefix.LastIndexOf(':');
            string exprPrefix = colonIdx >= 0 ? prefix[(colonIdx + 1)..] : prefix;
            return CompleteInScript(doc, pos, line, exprPrefix);
        }

        if (IsInsideMultilineDoBlock(doc.Lines, pos.Line))
        {
            return CompleteInScript(doc, pos, line, prefix);
        }

        // 4. @CHOICE 尾随元数据键补全：[WHEN / LOCK / REASON]
        if (trimmedPrefix.StartsWith("@CHOICE", StringComparison.Ordinal) && prefix.Contains('['))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("WHEN", LspCompletionItemKind.Property, "仅当条件为真时显示选项", MakeDoc(BuiltInDocs["WHEN"]), "WHEN: ${1:cond}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("LOCK", LspCompletionItemKind.Property, "条件为真时灰显锁定选项", MakeDoc(BuiltInDocs["LOCK"]), "LOCK: ${1:cond}, REASON: \"${2:锁定原因}\"", LspInsertTextFormat.Snippet),
                new LspCompletionItem("REASON", LspCompletionItemKind.Property, "选项锁定提示文案", MakeDoc(BuiltInDocs["REASON"]), "REASON: \"${1:说明}\"", LspInsertTextFormat.Snippet),
            ]);
        }

        // 5. @TALK(...) / @EVENT(...) 特性参数键补全
        if (Regex.IsMatch(trimmedPrefix, @"^@(?:TALK|EVENT|COMMAND|DAILY)\s*\([^)]*$"))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("PRIORITY", LspCompletionItemKind.Property, "口上优先级（整数）", MakeDoc(BuiltInDocs["PRIORITY"]), "PRIORITY: ${1:200}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("ONCE", LspCompletionItemKind.Property, "是否仅触发一次", MakeDoc(BuiltInDocs["ONCE"]), "ONCE: ${1|true,false|}", LspInsertTextFormat.Snippet),
            ]);
        }

        // 6. 对话/旁白内的 {placeholder} 插值补全
        if (Regex.IsMatch(prefix, @"\{[A-Za-z0-9_.]*$"))
        {
            var phItems = new List<LspCompletionItem>
            {
                new("player", LspCompletionItemKind.Variable, "玩家称呼", MakeDoc("当前玩家角色显示名。"), SortText: "0_player"),
                new("self", LspCompletionItemKind.Variable, "当前口上角色", MakeDoc("当前口上绑定角色。"), SortText: "0_self"),
                new("target", LspCompletionItemKind.Variable, "当前交互目标", MakeDoc("当前交互目标角色。"), SortText: "0_target"),
                new("world.day", LspCompletionItemKind.Property, "当前天数", SortText: "1_world.day"),
                new("world.dp", LspCompletionItemKind.Property, "当前世界点数", SortText: "1_world.dp"),
                new("world.location", LspCompletionItemKind.Property, "当前地点", SortText: "1_world.location"),
            };
            foreach (var (key, info) in _workspace.Characters)
            {
                phItems.Add(new LspCompletionItem(key, LspCompletionItemKind.Variable, info.DisplayName ?? key, MakeDoc(FormatErcEntityDoc(info)), SortText: "0_" + key));
            }

            return new LspCompletionList(false, phItems);
        }

        // 7. 对话/旁白内的 [-] / [>] / [wait] 节奏标签补全
        if (Regex.IsMatch(prefix, @"\[[A-Za-z0-9_=\->]*$"))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("[-]", LspCompletionItemKind.Keyword, "句内短停顿", null, "-]", LspInsertTextFormat.PlainText, FilterText: "[-]"),
                new LspCompletionItem("[>]", LspCompletionItemKind.Keyword, "等待点击继续", null, ">]", LspInsertTextFormat.PlainText, FilterText: "[>]"),
                new LspCompletionItem("[wait]", LspCompletionItemKind.Keyword, "等待输入继续", null, "wait]", LspInsertTextFormat.PlainText, FilterText: "[wait]"),
                new LspCompletionItem("[clear]", LspCompletionItemKind.Keyword, "清空对话框", null, "clear]", LspInsertTextFormat.PlainText, FilterText: "[clear]"),
                new LspCompletionItem("[br]", LspCompletionItemKind.Keyword, "强制换行", null, "br]", LspInsertTextFormat.PlainText, FilterText: "[br]"),
                new LspCompletionItem("[shake]", LspCompletionItemKind.Keyword, "抖动演出特效", null, "shake]", LspInsertTextFormat.PlainText, FilterText: "[shake]"),
                new LspCompletionItem("[flash]", LspCompletionItemKind.Keyword, "闪白演出特效", null, "flash]", LspInsertTextFormat.PlainText, FilterText: "[flash]"),
            ]);
        }

        // 8. 对话行起始：补全全部角色发言模板 + 省略角色名表情模板 + 全部 @ 口上指令
        var list = new List<LspCompletionItem>();
        foreach (var (key, info) in _workspace.Characters)
        {
            list.Add(new LspCompletionItem(
                key,
                LspCompletionItemKind.Variable,
                info.DisplayName is not null ? $"角色：{info.DisplayName}" : "角色",
                MakeDoc(FormatErcEntityDoc(info)),
                $"{key}(${{1:smile}}): $0",
                LspInsertTextFormat.Snippet,
                SortText: "0_" + key));
        }

        list.Add(new LspCompletionItem(
            "(smile): ...",
            LspCompletionItemKind.Snippet,
            "使用当前绑定角色表情发言",
            MakeDoc("省略角色名时自动绑定为当前目录角色（`self`）。"),
            "(${1|smile,normal,happy,surprised,blush,excited,smirk,angry|}): $0",
            LspInsertTextFormat.Snippet,
            SortText: "0__expr"));

        foreach (var (d, idx) in KojoDirectives.Select((v, i) => (v, i)))
        {
            list.Add(new LspCompletionItem(
                d.Label,
                LspCompletionItemKind.Keyword,
                d.Detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(d.Label.TrimStart('@'))),
                "@" + d.SnippetWithoutAt,
                LspInsertTextFormat.Snippet,
                SortText: $"1_{idx:D2}_{d.Label}"));
        }

        return new LspCompletionList(false, list);
    }

    private List<LspCompletionItem>? TryCompleteInConfig(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        // 1. add_talents(|) / set_talents(|) / remove_talents(|) / set_talent(|) -> 裸标识符或字符串素質键补全
        if (Regex.IsMatch(prefix, @"\b(add_talents|set_talents|remove_talents)\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$") ||
            Regex.IsMatch(prefix, @"\bset_talent\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var items = new List<LspCompletionItem>();
            foreach (var (key, info) in _workspace.Talents)
            {
                items.Add(new LspCompletionItem(
                    key,
                    LspCompletionItemKind.Value,
                    info.DisplayName ?? key,
                    MakeDoc(FormatErcEntityDoc(info)),
                    SortText: "0_" + key));
            }

            foreach (string key in doc.Catalog.TalentKeys)
            {
                if (_workspace.Talents.ContainsKey(key)) continue;
                items.Add(new LspCompletionItem(key, LspCompletionItemKind.Value, "内置素質", SortText: "1_" + key));
            }

            return items;
        }

        // 2. set_talent(element, |) / set_talent("element", "|") / set_talent(bravery, |) -> 枚举与分级挡位补全（支持裸标识符与引号）
        var talentValMatch = Regex.Match(prefix, @"\bset_talent\s*\(\s*(?:""([^""]+)""|([A-Za-z_][A-Za-z0-9_]*))\s*,\s*(?:""[^""]*|[-A-Za-z_0-9]*)$");
        if (talentValMatch.Success)
        {
            string talentKey = talentValMatch.Groups[1].Success ? talentValMatch.Groups[1].Value : talentValMatch.Groups[2].Value;
            if (doc.Catalog.TryGetTalentDefinition(talentKey, out var def))
            {
                if (def.Kind == EraTalentKind.Enum && def.AllowedValues is { Count: > 0 })
                {
                    return def.AllowedValues.Select(v => new LspCompletionItem(
                        v,
                        LspCompletionItemKind.EnumMember,
                        def.Labels is not null && def.Labels.TryGetValue(v, out var lbl) ? $"{talentKey}: {lbl}" : $"{talentKey} 枚举值")).ToList();
                }

                if (def.Kind == EraTalentKind.Graded && def.Min.HasValue && def.Max.HasValue)
                {
                    var gradedItems = new List<LspCompletionItem>();
                    for (int v = def.Min.Value; v <= def.Max.Value && gradedItems.Count < 32; v++)
                    {
                        string keyStr = v.ToString();
                        string detail = def.Labels is not null && def.Labels.TryGetValue(keyStr, out var lbl)
                            ? $"{talentKey} 挡位：{lbl}（区间 {def.Min}..{def.Max}）"
                            : $"{talentKey} 分级值（区间 {def.Min}..{def.Max}）";
                        gradedItems.Add(new LspCompletionItem(keyStr, LspCompletionItemKind.Value, detail, SortText: $"{v + 1000:D4}"));
                    }

                    return gradedItems;
                }

                if (def.Kind == EraTalentKind.Bool)
                {
                    return
                    [
                        new LspCompletionItem("true", LspCompletionItemKind.Value, $"启用布尔素質 {talentKey}"),
                        new LspCompletionItem("false", LspCompletionItemKind.Value, $"关闭布尔素質 {talentKey}"),
                    ];
                }
            }
        }

        string? activeKind = DetectActiveConfigBlockKind(doc.Lines, pos.Line);

        // 3. set_kind(|) / set_scope(|) / set_type(|) 固定枚举值补全（支持裸标识符，无需引号，同时兼容引号）
        if (Regex.IsMatch(prefix, @"\bset_kind\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("bool", LspCompletionItemKind.EnumMember, "布尔标签型素質（默认）"),
                new LspCompletionItem("graded", LspCompletionItemKind.EnumMember, "分级/双向极性整数素質（配合 set_range）"),
                new LspCompletionItem("enum", LspCompletionItemKind.EnumMember, "离散枚举字符串素質（配合 set_values）"),
            ];
        }

        if (Regex.IsMatch(prefix, @"\bset_scope\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("global", LspCompletionItemKind.EnumMember, "全局存档作用域"),
                new LspCompletionItem("chara", LspCompletionItemKind.EnumMember, "单角色作用域"),
                new LspCompletionItem("session", LspCompletionItemKind.EnumMember, "当前会话/当日临时作用域"),
            ];
        }

        if (Regex.IsMatch(prefix, @"\bset_type\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("bool", LspCompletionItemKind.EnumMember, "布尔标志"),
                new LspCompletionItem("int", LspCompletionItemKind.EnumMember, "整数计数器标志"),
                new LspCompletionItem("float", LspCompletionItemKind.EnumMember, "浮点数值标志"),
                new LspCompletionItem("string", LspCompletionItemKind.EnumMember, "字符串状态标志"),
            ];
        }

        // 3b. set_category(|) -> 按当前块（talent / item）推荐分类 + 工作区已用分类（支持裸标识符）
        if (Regex.IsMatch(prefix, @"\bset_category\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var presets = activeKind == "item"
                ? new (string Val, string Detail)[]
                {
                    ("consumable", "消耗品"),
                    ("ingredient", "原料/素材"),
                    ("equipment", "装备"),
                    ("gift", "礼物"),
                    ("key_item", "关键剧情道具"),
                    ("book", "书籍/秘籍"),
                }
                : new (string Val, string Detail)[]
                {
                    ("personality", "性格与气质"),
                    ("skill", "技能与特长"),
                    ("faction", "阵营与属性"),
                    ("physical", "体质与外貌"),
                    ("status", "状态与经历"),
                    ("background", "背景与出身"),
                };
            return MergeStringPresetsWithWorkspaceValues(
                presets,
                activeKind == "item" ? _workspace.Items.Values : _workspace.Talents.Values,
                "category");
        }

        // 3c. set_kojo_style(|) -> 常用口上风格 + 工作区已有风格（支持裸标识符）
        if (Regex.IsMatch(prefix, @"\bset_kojo_style\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var presets = new (string Val, string Detail)[]
            {
                ("cheerful", "元气开朗"),
                ("cool", "冷静毒舌"),
                ("gentle", "温柔体贴"),
                ("shy", "害羞内向"),
                ("energetic", "活泼元气"),
                ("polite", "礼貌端庄"),
                ("mysterious", "神秘莫测"),
                ("tsundere", "口嫌体正直"),
            };
            return MergeStringPresetsWithWorkspaceValues(presets, _workspace.Characters.Values, "kojo_style");
        }

        // 3d. set_expressions(|) / add_expressions(|) -> 角色表情白名单（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_expressions\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return doc.Catalog.DefaultExpressions
                .OrderBy(e => e, StringComparer.Ordinal)
                .Select(e => new LspCompletionItem(e, LspCompletionItemKind.EnumMember, "已注册角色立绘表情"))
                .ToList();
        }

        // 3e. set_color("|") -> 常用高对比度角色主题色预设
        if (Regex.IsMatch(prefix, @"\bset_color\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("#60a5fa", LspCompletionItemKind.Value, "天空蓝"),
                new LspCompletionItem("#f59e0b", LspCompletionItemKind.Value, "琥珀金"),
                new LspCompletionItem("#f472b6", LspCompletionItemKind.Value, "樱花粉"),
                new LspCompletionItem("#34d399", LspCompletionItemKind.Value, "翡翠绿"),
                new LspCompletionItem("#a78bfa", LspCompletionItemKind.Value, "星尘紫"),
                new LspCompletionItem("#fb7185", LspCompletionItemKind.Value, "珊瑚红"),
                new LspCompletionItem("#38bdf8", LspCompletionItemKind.Value, "晴空青"),
                new LspCompletionItem("#fbbf24", LspCompletionItemKind.Value, "暖阳黄"),
            ];
        }

        // 3f. set_connections(|) / add_connections(|) -> 工作区全部 location 键（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_connections\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Locations.Values.Select(loc => new LspCompletionItem(
                loc.Key,
                LspCompletionItemKind.Value,
                loc.DisplayName ?? loc.Key,
                MakeDoc(FormatErcEntityDoc(loc)))).ToList();
        }

        // 3g. set_tags(|) / add_tags(|) -> 常用场景/道具标签（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_tags\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("indoor", LspCompletionItemKind.Value, "室内场景"),
                new LspCompletionItem("outdoor", LspCompletionItemKind.Value, "室外场景"),
                new LspCompletionItem("public", LspCompletionItemKind.Value, "公共区域"),
                new LspCompletionItem("private", LspCompletionItemKind.Value, "私密区域"),
                new LspCompletionItem("shop", LspCompletionItemKind.Value, "商店/交易点"),
                new LspCompletionItem("rest", LspCompletionItemKind.Value, "休息点"),
                new LspCompletionItem("event", LspCompletionItemKind.Value, "剧情触发点"),
            ];
        }

        // 4. set_schedule({ morning: | }) / set_schedule({ morning: "|" }) -> 补全工作区 location 键
        if (Regex.IsMatch(prefix, @"\b(morning|afternoon|evening|night)\s*:\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Locations.Values.Select(loc => new LspCompletionItem(
                loc.Key,
                LspCompletionItemKind.Value,
                loc.DisplayName ?? loc.Key,
                MakeDoc(FormatErcEntityDoc(loc)))).ToList();
        }

        // 5. set_relations({ | }) -> 补全工作区角色键；set_schedule({ | }) -> 时段键
        if (Regex.IsMatch(prefix, @"\bset_relations\s*\(\s*\{[^}]*$"))
        {
            return _workspace.Characters.Values.Select(ch => new LspCompletionItem(
                ch.Key,
                LspCompletionItemKind.Property,
                ch.DisplayName ?? ch.Key,
                MakeDoc(FormatErcEntityDoc(ch)),
                $"{ch.Key}: ${{1:100}}",
                LspInsertTextFormat.Snippet)).ToList();
        }

        if (Regex.IsMatch(prefix, @"\bset_schedule\s*\(\s*\{[^}]*$"))
        {
            return
            [
                new LspCompletionItem("morning", LspCompletionItemKind.Property, "早间时段", null, "morning: ${1:counter}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("afternoon", LspCompletionItemKind.Property, "午后时段", null, "afternoon: ${1:counter}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("evening", LspCompletionItemKind.Property, "夜间时段", null, "evening: ${1:terrace}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("night", LspCompletionItemKind.Property, "深夜时段", null, "night: ${1:terrace}", LspInsertTextFormat.Snippet),
            ];
        }

        // 6. 检测当前所处的 .erc 配置块类型与缩进层级
        bool isIndented = prefix.Length > 0 && char.IsWhiteSpace(prefix[0]);
        var itemsOut = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddVerb(string label, int kind, string detail, string snippet, string sortPrefix)
        {
            if (!seen.Add(label)) return;
            itemsOut.Add(new LspCompletionItem(
                label,
                kind,
                detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(label)),
                snippet,
                LspInsertTextFormat.Snippet,
                SortText: sortPrefix + label));
        }

        // 非缩进行（第 0 列）优先展示所有顶层配置块声明；缩进行内优先展示当前块动词，同时仍保留顶层块声明以免被卡住
        if (!isIndented || activeKind is null)
        {
            for (int i = 0; i < ErcTopLevelBlocks.Length; i++)
            {
                var b = ErcTopLevelBlocks[i];
                AddVerb(b.Label, LspCompletionItemKind.Keyword, b.Detail, b.Snippet, $"0_{i:D2}_");
            }
        }

        var blockVerbs = GetErcVerbsForKind(activeKind);
        string verbPriority = isIndented && activeKind is not null ? "0_" : "1_";
        for (int i = 0; i < blockVerbs.Length; i++)
        {
            var v = blockVerbs[i];
            AddVerb(v.Label, LspCompletionItemKind.Method, v.Detail, v.Snippet, $"{verbPriority}{i:D2}_");
        }

        if (isIndented && activeKind is not null)
        {
            for (int i = 0; i < ErcTopLevelBlocks.Length; i++)
            {
                var b = ErcTopLevelBlocks[i];
                AddVerb(b.Label, LspCompletionItemKind.Keyword, b.Detail, b.Snippet, $"2_{i:D2}_");
            }
        }

        if (!TryExtractMemberAccessReceiver(prefix, out _))
        {
            return itemsOut;
        }

        return null;
    }

    private static (string Label, string Detail, string Snippet)[] GetErcVerbsForKind(string? activeKind) => activeKind switch
    {
        "chara" =>
        [
            ("set_id", "设置角色唯一数值 ID", "set_id(${1:1001})"),
            ("set_name", "设置角色全名", "set_name(\"${1:名字}\")"),
            ("set_call_name", "设置角色日常称呼", "set_call_name(\"${1:称呼}\")"),
            ("set_color", "设置角色主题色（Hex）", "set_color(\"${1:#60a5fa}\")"),
            ("set_kojo_style", "设置口上语气风格标签（免引号）", "set_kojo_style(${1|cheerful,cool,gentle,shy,energetic,polite|})"),
            ("set_bio", "设置角色人物简介", "set_bio(\"${1:简介}\")"),
            ("add_talents", "追加布尔素質列表（免引号）", "add_talents(${1:barista_ace})"),
            ("set_talents", "覆写角色布尔素質列表（免引号）", "set_talents(${1:barista_ace})"),
            ("remove_talents", "移除从默认模板继承的素質（免引号）", "remove_talents(${1:cheerful})"),
            ("set_talent", "设置分级或枚举素質值（免引号）", "set_talent(${1:bravery}, ${2:1})"),
            ("set_expressions", "覆写角色允许的表情白名单（免引号）", "set_expressions(${1:normal}, ${2:smile})"),
            ("add_expressions", "追加角色可用的立绘表情（免引号）", "add_expressions(${1:smile})"),
            ("set_skills", "设置技能等级表", "set_skills({ ${1:cooking}: ${2:1} })"),
            ("set_relations", "设置与其他角色的关系相性", "set_relations({ ${1:aria}: ${2:100} })"),
            ("set_favor", "设置初始好感度", "set_favor(${1:0})"),
            ("set_stamina", "设置初始体力", "set_stamina(${1:1000})"),
            ("set_energy", "设置初始精力", "set_energy(${1:1000})"),
            ("set_schedule", "设置日程地点安排（免引号）", "set_schedule({ morning: ${1:counter}, afternoon: ${2:counter}, evening: ${3:terrace} })"),
            ("chara_end", "显式结束当前 chara 作用域", "chara_end()"),
        ],
        "talent" =>
        [
            ("set_name", "设置素質显示名称", "set_name(\"${1:名称}\")"),
            ("set_category", "设置素質分类（免引号）", "set_category(${1|personality,skill,faction,physical,status,background|})"),
            ("set_desc", "设置素質描述", "set_desc(\"${1:描述}\")"),
            ("set_order", "设置显示排序权重", "set_order(${1:10})"),
            ("set_kind", "设置素質形态：bool / graded / enum（免引号）", "set_kind(${1|bool,graded,enum|})"),
            ("set_range", "设置 graded 素質取值区间 (min, max)", "set_range(${1:-1}, ${2:1})"),
            ("set_min", "设置 graded 素質最小值下限", "set_min(${1:-1})"),
            ("set_max", "设置 graded 素質最大值上限", "set_max(${1:1})"),
            ("set_default", "设置默认值", "set_default(${1:0})"),
            ("set_values", "设置 enum 素質允许的离散值列表（免引号）", "set_values(${1:light}, ${2:dark})"),
            ("set_labels", "设置分级/枚举值对应的显示文案映射", "set_labels({ ${1:key}: \"${2:显示名}\" })"),
            ("set_hidden", "是否对玩家界面隐藏", "set_hidden(${1:false})"),
            ("talent_end", "显式结束当前 talent 作用域", "talent_end()"),
        ],
        "flag" =>
        [
            ("set_name", "设置标志显示名称", "set_name(\"${1:名称}\")"),
            ("set_scope", "设置作用域（global / chara / session，免引号）", "set_scope(${1|global,chara,session|})"),
            ("set_type", "设置标志类型（bool / int / float / string，免引号）", "set_type(${1|bool,int,float,string|})"),
            ("set_default", "设置默认值", "set_default(${1:false})"),
            ("set_desc", "设置标志说明", "set_desc(\"${1:说明}\")"),
            ("flag_end", "显式结束当前 flag 作用域", "flag_end()"),
        ],
        "item" =>
        [
            ("set_name", "设置道具名称", "set_name(\"${1:名称}\")"),
            ("set_category", "设置道具分类（免引号）", "set_category(${1|consumable,ingredient,equipment,gift,key_item,book|})"),
            ("set_consumable", "是否为消耗品", "set_consumable(${1:true})"),
            ("set_max_stack", "最大堆叠上限", "set_max_stack(${1:99})"),
            ("set_desc", "设置道具说明", "set_desc(\"${1:说明}\")"),
            ("set_price", "设置价格", "set_price(${1:100})"),
            ("set_tags", "设置道具标签（免引号）", "set_tags(${1:shop})"),
            ("item_end", "显式结束当前 item 作用域", "item_end()"),
        ],
        "location" =>
        [
            ("set_name", "设置地点名称", "set_name(\"${1:名称}\")"),
            ("set_desc", "设置地点说明", "set_desc(\"${1:说明}\")"),
            ("set_connections", "覆写相邻可通行地点列表（免引号）", "set_connections(${1:counter})"),
            ("add_connections", "追加相邻可通行地点（免引号）", "add_connections(${1:terrace})"),
            ("set_tags", "设置地点场景标签（免引号）", "set_tags(${1:indoor}, ${2:public})"),
            ("add_tags", "追加地点场景标签（免引号）", "add_tags(${1:event})"),
            ("location_end", "显式结束当前 location 作用域", "location_end()"),
        ],
        "game" =>
        [
            ("set_name", "设置游戏标题", "set_name(\"${1:标题}\")"),
            ("set_version", "设置游戏版本号", "set_version(\"${1:0.1.0}\")"),
            ("set_min_save_version", "设置兼容的最低存档版本", "set_min_save_version(\"${1:0.1.0}\")"),
            ("set_starting_coins", "设置初始资金", "set_starting_coins(${1:300})"),
            ("game_end", "显式结束当前 game 作用域", "game_end()"),
        ],
        _ =>
        [
            ("set_stamina", "默认体力", "set_stamina(${1:1000})"),
            ("set_energy", "默认精力", "set_energy(${1:1000})"),
            ("add_talents", "追加默认素質", "add_talents(\"${1:cheerful}\")"),
            ("set_schedule", "默认日程安排", "set_schedule({ morning: \"${1:counter}\" })"),
        ],
    };

    private static bool IsInsideUnclosedDoubleQuote(string text)
    {
        bool inStr = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && inStr)
            {
                i++;
                continue;
            }
            if (text[i] == '"') inStr = !inStr;
        }

        return inStr;
    }

    private List<LspCompletionItem>? TryCompleteKnownScriptStringArg(AnalyzedDocument doc, string prefix)
    {
        // 0. build.ers / generator 脚本强类型常量枚举免引号补全
        // （在 `set_target_lua(|)` / `add_rules(|)` / `add_i18n(|)` / `add_generators("custom", |)` / `ctx.configs(|)` 直接推荐 Enum.Member）
        if (!IsInsideUnclosedDoubleQuote(prefix))
        {
            if (Regex.IsMatch(prefix, @"\bset_target_lua\s*\(\s*[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("LuaTarget", "推荐免引号 Lua 目标常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_rules\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("EraRule", "推荐免引号编译规则常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_i18n\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("I18n", "推荐免引号本地化格式常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_generators\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("EraGenerator", "推荐免引号内置生成器常量");
            }

            if (Regex.IsMatch(prefix, @"\.configs\s*\(\s*[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("ConfigKind", "推荐免引号 .erc 配置块常量");
            }
        }

        // 1. set_target_lua("|")
        if (Regex.IsMatch(prefix, @"\bset_target_lua\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("lua54", LspCompletionItemKind.EnumMember, "Lua 5.4（支持 <const>、原生整数除法 //）", SortText: "0_lua54"),
                new LspCompletionItem("lua52", LspCompletionItemKind.EnumMember, "Lua 5.2（LuaCSharp 默认纯 C# 沙箱目标）", SortText: "1_lua52"),
                new LspCompletionItem("luau", LspCompletionItemKind.EnumMember, "Luau（原生 continue / 复合赋值 / 内联三元）", SortText: "2_luau"),
                new LspCompletionItem("lua53", LspCompletionItemKind.EnumMember, "Lua 5.3（原生 // 与位运算）", SortText: "3_lua53"),
                new LspCompletionItem("luajit", LspCompletionItemKind.EnumMember, "LuaJIT（兼容 5.1 + goto）", SortText: "4_luajit"),
                new LspCompletionItem("lua51", LspCompletionItemKind.EnumMember, "Lua 5.1（MoonSharp 兼容目标）", SortText: "5_lua51"),
            ];
        }

        // 2. add_rules("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_rules\s*\([^)]*""[^""]*$"))
        {
            var items = new List<LspCompletionItem>
            {
                new("era.strict_roles", LspCompletionItemKind.EnumMember, "严格校验 .erc / .ers / .erk 三文件职责分层（ERA217–ERA219）"),
                new("era.strict_warnings", LspCompletionItemKind.EnumMember, "将所有编译警告视为错误"),
                new("era.emit_annotations", LspCompletionItemKind.EnumMember, "在输出的 .lua 中内联 EmmyLua / LuaLS 类型注解"),
                new("era.emit_meta", LspCompletionItemKind.EnumMember, "生成 meta/*.meta.lua 与 .luarc.json 声明文件"),
                new("era.emit_lua", LspCompletionItemKind.EnumMember, "将编译后的 .lua 产物落盘到输出目录"),
                new("era.no_emit_lua", LspCompletionItemKind.EnumMember, "仅静态检查与生成，不写出 .lua 文件"),
                new("era.no_emit_generated", LspCompletionItemKind.EnumMember, "不写出源代码生成器产出的 .g.ers 调试副本"),
                new("era.no_hints", LspCompletionItemKind.EnumMember, "静默所有非阻塞 Info 提示（含 ERA401）"),
                new("mode.debug", LspCompletionItemKind.EnumMember, "注入 DEBUG=true, RELEASE=false"),
                new("mode.release", LspCompletionItemKind.EnumMember, "注入 RELEASE=true, DEBUG=false 并关闭 Info 提示"),
            };
            var seen = new HashSet<string>(items.Select(i => i.Label), StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\brule\s*\(\s*""([^""]+)"""))
            {
                string custom = m.Groups[1].Value;
                if (seen.Add(custom))
                {
                    items.Add(new LspCompletionItem(custom, LspCompletionItemKind.Value, "当前 build.ers 自定义规则", SortText: "0_" + custom));
                }
            }

            return items;
        }

        // 3. add_generators("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_generators\s*\([^)]*""[^""]*$"))
        {
            var items = new List<LspCompletionItem>
            {
                new("era.auto_summary", LspCompletionItemKind.EnumMember, "内置生成器：为 @AutoSummary partial class 自动生成 describe(): string"),
                new("era.erc_catalog", LspCompletionItemKind.EnumMember, "内置生成器：汇总全部 .erc 实体常量目录（CHARA_KEYS 等）"),
            };
            var seen = new HashSet<string>(items.Select(i => i.Label), StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\bgenerator\s*\(\s*""([^""]+)"""))
            {
                string gen = m.Groups[1].Value;
                if (seen.Add(gen))
                {
                    items.Add(new LspCompletionItem(gen, LspCompletionItemKind.Value, "当前文件声明的自定义生成器", SortText: "0_" + gen));
                }
            }

            // 扫描通过 includes("generators/...") 引入的生成器脚本
            string? baseDir = Path.GetDirectoryName(doc.FilePath);
            if (!string.IsNullOrEmpty(baseDir))
            {
                foreach (Match inc in Regex.Matches(doc.Text, @"\bincludes\s*\(\s*""([^""]+)"""))
                {
                    string? p = EraLspWorkspace.ResolveRelativeModulePath(baseDir, inc.Groups[1].Value);
                    string? src = p is not null ? _workspace.GetDocumentText(p) : null;
                    if (src is null) continue;
                    foreach (Match gm in Regex.Matches(src, @"\bgenerator\s*\(\s*""([^""]+)"""))
                    {
                        string gen = gm.Groups[1].Value;
                        if (seen.Add(gen))
                        {
                            items.Add(new LspCompletionItem(gen, LspCompletionItemKind.Value, $"来自 {inc.Groups[1].Value} 的自定义生成器", SortText: "0_" + gen));
                        }
                    }
                }
            }

            return items;
        }

        // 4. add_i18n("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_i18n\s*\([^)]*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("json", LspCompletionItemKind.EnumMember, "ParaTranz JSON 众包翻译格式"),
                new LspCompletionItem("po", LspCompletionItemKind.EnumMember, "GNU Gettext .po 标准本地化格式"),
                new LspCompletionItem("godot_csv", LspCompletionItemKind.EnumMember, "Godot Engine 多语言 CSV 翻译表"),
                new LspCompletionItem("csv", LspCompletionItemKind.EnumMember, "通用逗号分隔 CSV 翻译表"),
                new LspCompletionItem("tsv", LspCompletionItemKind.EnumMember, "通用制表符分隔 TSV 翻译表"),
            ];
        }

        // 5. suppress_diagnostic("...", "|")
        if (Regex.IsMatch(prefix, @"\bsuppress_diagnostic\s*\([^)]*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("ERA214", LspCompletionItemKind.EnumMember, "对象未声明属性拼写警告"),
                new LspCompletionItem("ERA301", LspCompletionItemKind.EnumMember, "本地化台词风格提示"),
                new LspCompletionItem("ERA302", LspCompletionItemKind.EnumMember, "译文占位符缺失警告"),
                new LspCompletionItem("ERA303", LspCompletionItemKind.EnumMember, "译文演出标签不匹配警告"),
                new LspCompletionItem("ERA401", LspCompletionItemKind.EnumMember, "原生 Lua 语法兼容迁移提示"),
            ];
        }

        // 6. has_config("|") / get_config("|") / set_config("|")
        if (Regex.IsMatch(prefix, @"\b(?:has|get|set)_config\s*\(\s*""[^""]*$"))
        {
            var opts = new List<LspCompletionItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\boption\s*\(\s*""([^""]+)"""))
            {
                string opt = m.Groups[1].Value;
                if (seen.Add(opt))
                {
                    opts.Add(new LspCompletionItem(opt, LspCompletionItemKind.Value, "当前 build.ers 声明的构建开关 option"));
                }
            }

            if (opts.Count > 0) return opts;
        }

        // 7. ctx.configs("|") -> 6 大内置 .erc 配置块类型
        if (Regex.IsMatch(prefix, @"\.configs\s*\(\s*""[^""]*$"))
        {
            return EraLexer.BuiltInConfigKinds.Select(k => new LspCompletionItem(
                k,
                LspCompletionItemKind.EnumMember,
                BuiltInDocs.GetValueOrDefault(k, $".erc 配置块类型 `{k}`"))).ToList();
        }

        // 8. ctx.classes("|") / ctx.functions("|") -> 常用特性名
        if (Regex.IsMatch(prefix, @"\.(?:classes|functions)\s*\(\s*""[^""]*$"))
        {
            return BuiltInDecorators.Select(d => new LspCompletionItem(
                d.Name.TrimStart('@'),
                LspCompletionItemKind.Event,
                d.Detail)).ToList();
        }

        // 9. trans("|", ...) -> 常用舞台转场效果名
        if (Regex.IsMatch(prefix, @"\btrans\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("fade", LspCompletionItemKind.EnumMember, "黑场/淡入淡出转场"),
                new LspCompletionItem("dissolve", LspCompletionItemKind.EnumMember, "交叉溶解转场"),
                new LspCompletionItem("slide_left", LspCompletionItemKind.EnumMember, "向左滑动转场"),
                new LspCompletionItem("slide_right", LspCompletionItemKind.EnumMember, "向右滑动转场"),
                new LspCompletionItem("wipe", LspCompletionItemKind.EnumMember, "擦除转场"),
                new LspCompletionItem("flash", LspCompletionItemKind.EnumMember, "闪白转场"),
                new LspCompletionItem("none", LspCompletionItemKind.EnumMember, "无动画直接切换"),
            ];
        }

        return null;
    }

    private static List<LspCompletionItem> BuildConstantEnumItems(string groupName, string categoryDesc)
    {
        if (!EraScript.Runtime.Workspace.EraBuildDslGlobals.BuiltInConstantGroups.TryGetValue(groupName, out var members))
        {
            return [];
        }

        return members.Select(kv => new LspCompletionItem(
            $"{groupName}.{kv.Key}",
            LspCompletionItemKind.EnumMember,
            $"\"{kv.Value}\" — {categoryDesc}",
            SortText: $"0_{kv.Key}")).ToList();
    }

    private static List<LspCompletionItem> MergeStringPresetsWithWorkspaceValues(
        (string Val, string Detail)[] presets,
        IEnumerable<ErcEntityInfo> entities,
        string metadataKey)
    {
        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (val, detail) in presets)
        {
            if (seen.Add(val))
            {
                items.Add(new LspCompletionItem(val, LspCompletionItemKind.EnumMember, detail, SortText: "0_" + val));
            }
        }

        foreach (var e in entities)
        {
            if (e.Metadata.TryGetValue(metadataKey, out var used) && !string.IsNullOrWhiteSpace(used) && seen.Add(used))
            {
                items.Add(new LspCompletionItem(used, LspCompletionItemKind.Value, $"工作区已有值（来自 {Path.GetFileName(e.FilePath)}）", SortText: "1_" + used));
            }
        }

        return items;
    }

    private List<LspCompletionItem> BuildMemberCompletions(EraType rawType, AnalyzedDocument doc, bool allowPrivate = false)
    {
        var type = rawType.UnwrapNullable();
        if (type is TypeParamType { Constraint: not null } tp) type = tp.Constraint.UnwrapNullable();

        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string name, int kind, string detail, string? docText = null, string? insert = null, bool isSnippet = false)
        {
            if (!seen.Add(name)) return;
            items.Add(new LspCompletionItem(
                name,
                kind,
                detail,
                MakeDoc(docText),
                insert,
                isSnippet ? LspInsertTextFormat.Snippet : LspInsertTextFormat.PlainText,
                SortText: (kind == LspCompletionItemKind.Property || kind == LspCompletionItemKind.Field ? "0_" : "1_") + name));
        }

        switch (type)
        {
            case ClassType cls:
                foreach (var (mName, mInfo) in cls.Members)
                {
                    if (mInfo.IsPrivate && !allowPrivate) continue;
                    string docKey = $"{cls.Name}.{mName}";
                    string? docText = BuiltInDocs.GetValueOrDefault(docKey);
                    int kind = mInfo.IsMethod
                        ? LspCompletionItemKind.Method
                        : (mInfo.IsPropertyGetter ? LspCompletionItemKind.Property : LspCompletionItemKind.Field);
                    string? snippet = mInfo.IsMethod && mInfo.Type is FunctionType fn
                        ? BuildCallSnippet(mName, fn)
                        : null;
                    Add(mName, kind, mInfo.Type.ToString(), docText, snippet, snippet is not null);
                }

                break;

            case RecordType rec:
                foreach (var (fName, fType) in rec.Fields)
                {
                    Add(fName, LspCompletionItemKind.Field, fType.ToString());
                }

                break;

            case InterfaceType iface:
                foreach (var (mName, fn) in iface.Methods)
                {
                    Add(mName, LspCompletionItemKind.Method, fn.ToString(), null, BuildCallSnippet(mName, fn), true);
                }

                break;

            case EnumType en:
                foreach (var (mName, val) in en.Members)
                {
                    Add(mName, LspCompletionItemKind.EnumMember, $"{en.Name}.{mName} = {val}");
                }

                break;

            case ObjectShapeType shape:
                foreach (var (fName, fType) in shape.Fields)
                {
                    Add(fName, LspCompletionItemKind.Property, fType.ToString());
                }

                break;

            case ArrayType arr:
                Add("length", LspCompletionItemKind.Property, "int", "数组元素数量。");
                Add("push", LspCompletionItemKind.Method, $"(item: {arr.Element}) => void", "向数组末尾追加元素。", "push(${1:item})", true);
                Add("map", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => R) => R[]", "映射转换数组元素。", "map(x => $0)", true);
                Add("filter", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => {arr}", "按条件过滤数组元素。", "filter(x => $0)", true);
                Add("find", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => {arr.Element}?", "查找首个满足条件的元素。", "find(x => $0)", true);
                Add("some", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => bool", "是否存在任意满足条件的元素。", "some(x => $0)", true);
                Add("every", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => bool", "是否全部元素都满足条件。", "every(x => $0)", true);
                Add("count", LspCompletionItemKind.Method, $"(fn?: (it: {arr.Element}) => bool) => int", "统计满足条件的元素数量。", "count($0)", true);
                Add("sort_by", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => any) => {arr}", "按键函数返回排序后的新数组。", "sort_by(x => $0)", true);
                break;

            case MapType:
                Add("length", LspCompletionItemKind.Property, "int", "映射键值对数量。");
                break;

            case PrimitiveType { Name: "string" }:
                Add("length", LspCompletionItemKind.Property, "int", "字符串的 UTF-8 字符长度。");
                break;

            case HostObjectType host:
                foreach (var (mName, mType) in host.Members)
                {
                    int kind = mType is FunctionType ? LspCompletionItemKind.Method : LspCompletionItemKind.Property;
                    string? snippet = mType is FunctionType fn ? BuildCallSnippet(mName, fn) : null;
                    Add(mName, kind, mType.ToString(), BuiltInDocs.GetValueOrDefault($"{host.Name}.{mName}"), snippet, snippet is not null);
                }

                if (host.Name == "TalentBag")
                {
                    foreach (var (key, info) in _workspace.Talents)
                    {
                        var valType = info.TalentDefinition?.ValueType ?? EraType.Bool;
                        Add(key, LspCompletionItemKind.Property, valType.ToString(), FormatErcEntityDoc(info));
                    }

                    foreach (string key in doc.Catalog.TalentKeys)
                    {
                        Add(key, LspCompletionItemKind.Property, "bool", $"素質 `{key}`");
                    }
                }
                else if (host.Name == "FlagBag")
                {
                    foreach (var (key, info) in _workspace.Flags)
                    {
                        Add(key, LspCompletionItemKind.Property, info.Metadata.GetValueOrDefault("type", "bool"), FormatErcEntityDoc(info));
                    }
                }

                if (host.IsCharacter && host.AllowedExpressions is not null)
                {
                    foreach (string expr in host.AllowedExpressions.OrderBy(e => e, StringComparer.Ordinal))
                    {
                        Add(expr, LspCompletionItemKind.Method, "(text: string, opts?: any) => void", $"以 `{expr}` 表情输出角色台词。", $"{expr}(\"${{1:台词}}\")", true);
                    }
                }

                break;
        }

        return items;
    }

    // =========================================================================
    // 3. Hover
    // =========================================================================

    public LspHover? GetHover(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return null;

        // 字符串内若命中 .erc 实体键（如 add_talents("barista_ace")）直接展示实体卡片
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal) &&
            TryFindErcEntity(strVal, out var ercFromStr) && ercFromStr is not null)
        {
            string md = $"```eraconfig\n{ercFromStr.Kind}(\"{ercFromStr.Key}\")\n```\n\n{FormatErcEntityDoc(ercFromStr)}";
            return new LspHover(new LspMarkupContent("markdown", md));
        }

        if (!TryGetWordRangeAt(line, pos.Character, out string word, out int startCol, out int endCol))
        {
            return null;
        }

        var hoverRange = new LspRange(new LspPosition(pos.Line, startCol), new LspPosition(pos.Line, endCol));

        // 0. .erk 角色表情悬停：aria(surprised): 或 (smile):
        if (doc.FileKind == EraFileKind.Kojo &&
            startCol > 0 && line[startCol - 1] == '(' &&
            doc.Catalog.DefaultExpressions.Contains(word))
        {
            return new LspHover(
                new LspMarkupContent("markdown", $"```erakojo\n(expression) {word}\n```\n\n已注册的角色立绘表情。"),
                hoverRange);
        }

        // 1. 成员访问悬停（支持多行链式调用）
        string beforeWord = line[..startCol].TrimEnd();
        if (beforeWord.EndsWith('.') || beforeWord.EndsWith("?.", StringComparison.Ordinal))
        {
            if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, beforeWord, out string receiverExpr))
            {
                var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr);
                if (recvType is not null)
                {
                    var unwrapped = recvType.UnwrapNullable();
                    var memberType = ResolveMemberType(unwrapped, word, doc);
                    if (memberType is not null)
                    {
                        string ownerName = unwrapped switch
                        {
                            ClassType c => c.Name,
                            RecordType r => r.Name,
                            InterfaceType i => i.Name,
                            EnumType e => e.Name,
                            HostObjectType h => h.Name,
                            _ => unwrapped.ToString(),
                        };
                        string? extraDoc = BuiltInDocs.GetValueOrDefault($"{ownerName}.{word}");
                        if (extraDoc is null && ownerName == "TalentBag" && _workspace.Talents.TryGetValue(word, out var tInfo))
                        {
                            extraDoc = FormatErcEntityDoc(tInfo);
                        }
                        else if (extraDoc is null && ownerName == "FlagBag" && _workspace.Flags.TryGetValue(word, out var fInfo))
                        {
                            extraDoc = FormatErcEntityDoc(fInfo);
                        }

                        string md = $"```erascript\n({ownerName}) {word}: {memberType}\n```";
                        if (!string.IsNullOrWhiteSpace(extraDoc)) md += $"\n\n{extraDoc}";
                        return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
                    }
                }
            }
        }

        // 2. .erc 动词签名与文档悬停（内置 + 任意自定义 set_<key>/add_<key>/remove_<key>）
        if (doc.FileKind == EraFileKind.Config)
        {
            if (ErcVerbSignatures.TryGetValue(word, out var ercSig))
            {
                string md = $"```eraconfig\n{word}{ercSig}\n```";
                if (BuiltInDocs.TryGetValue(word, out var eDoc)) md += $"\n\n{eDoc}";
                return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
            }

            if (word.StartsWith("set_", StringComparison.Ordinal) && word.Length > 4)
            {
                string field = word[4..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(value: any) => void\n```\n\n【.erc Xmake 动词】设置当前配置块字段 `{field}`（覆写语义）。"), hoverRange);
            }

            if (word.StartsWith("add_", StringComparison.Ordinal) && word.Length > 4)
            {
                string field = word[4..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(...items: any) => void\n```\n\n【.erc Xmake 动词】向当前配置块集合字段 `{field}` 追加元素。"), hoverRange);
            }

            if (word.StartsWith("remove_", StringComparison.Ordinal) && word.Length > 7)
            {
                string field = word[7..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(...items: any) => void\n```\n\n【.erc Xmake 动词】从继承的集合字段 `{field}` 中移除指定元素。"), hoverRange);
            }
        }

        // 3. 作用域变量 / 参数 / it / this
        var scopeSymbols = CollectScopeSymbols(doc, pos.Line);
        if (scopeSymbols.TryGetValue(word, out var sym))
        {
            string md = $"```erascript\n{word}: {sym.Type}\n```";
            if (!string.IsNullOrWhiteSpace(sym.Doc)) md += $"\n\n{sym.Doc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        // 4. 文件级函数 / 类型 / 顶层符号（含导入自 .ers 与 .lua 的符号）
        if (doc.CompileResult.TypeInfo is { } typeInfo)
        {
            if (typeInfo.Functions.TryGetValue(word, out var fnType))
            {
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\nfunction {word}{fnType}\n```"), hoverRange);
            }

            if (typeInfo.Classes.TryGetValue(word, out var clsType))
            {
                string md = $"```erascript\nclass {clsType}\n```";
                if (BuiltInDocs.TryGetValue(word, out var cDoc)) md += $"\n\n{cDoc}";
                return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
            }

            if (typeInfo.Records.TryGetValue(word, out var recType))
            {
                string fields = string.Join(", ", recType.Fields.Select(kv => $"{kv.Key}: {kv.Value}"));
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\nrecord {recType}({fields})\n```"), hoverRange);
            }

            if (typeInfo.TopLevelSymbols.TryGetValue(word, out var topType))
            {
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\n{word}: {topType}\n```"), hoverRange);
            }
        }

        // 5. .erc 实体（角色 / 素質 / 标志 / 道具 / 地点）
        if (TryFindErcEntity(word, out var ercInfo) && ercInfo is not null)
        {
            string md = $"```eraconfig\n{ercInfo.Kind}(\"{ercInfo.Key}\")\n```\n\n{FormatErcEntityDoc(ercInfo)}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        // 6. HostTypeCatalog 全局符号与命名类型
        if (doc.Catalog.Globals.TryGetValue(word, out var gType))
        {
            string md = $"```erascript\n(global) {word}: {gType}\n```";
            if (BuiltInDocs.TryGetValue(word, out var gDoc)) md += $"\n\n{gDoc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        if (doc.Catalog.NamedTypes.TryGetValue(word, out var nType))
        {
            string md = $"```erascript\n(type) {nType}\n```";
            if (BuiltInDocs.TryGetValue(word, out var nDoc)) md += $"\n\n{nDoc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        if (BuiltInDocs.TryGetValue(word, out var fallbackDoc))
        {
            return new LspHover(new LspMarkupContent("markdown", $"**`{word}`**\n\n{fallbackDoc}"), hoverRange);
        }

        return null;
    }

    // =========================================================================
    // 4. Go to Definition
    // =========================================================================

    public LspLocation? GetDefinition(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return null;

        // 1. 字符串路径跳转：import ... from "./models.ers" / "../lua/plain_utils.lua" / includes("../base_defaults.erc")
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal))
        {
            string? resolved = EraLspWorkspace.ResolveRelativeModulePath(Path.GetDirectoryName(doc.FilePath), strVal);
            if (resolved is not null)
            {
                return new LspLocation(
                    EraLspWorkspace.FilePathToUri(resolved),
                    new LspRange(new LspPosition(0, 0), new LspPosition(0, 0)));
            }

            if (TryFindErcEntity(strVal, out var ercByStr) && ercByStr is not null)
            {
                return ToLocation(ercByStr.FilePath, ercByStr.Span);
            }
        }

        if (!TryGetWordRangeAt(line, pos.Character, out string word, out int startCol, out _))
        {
            return null;
        }

        // 2. 成员跳转
        string beforeWord = line[..startCol].TrimEnd();
        if (beforeWord.EndsWith('.') || beforeWord.EndsWith("?.", StringComparison.Ordinal))
        {
            if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, beforeWord, out string receiverExpr))
            {
                var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr)?.UnwrapNullable();
                if (recvType is HostObjectType { Name: "TalentBag" } && _workspace.Talents.TryGetValue(word, out var tInfo))
                {
                    return ToLocation(tInfo.FilePath, tInfo.Span);
                }

                if (recvType is HostObjectType { Name: "FlagBag" } && _workspace.Flags.TryGetValue(word, out var fInfo))
                {
                    return ToLocation(fInfo.FilePath, fInfo.Span);
                }

                if (recvType is ClassType cls)
                {
                    var memLoc = FindClassMemberDefinition(doc, cls.Name, word);
                    if (memLoc is not null) return memLoc;
                }
                else if (recvType is EnumType en)
                {
                    var enLoc = FindTopLevelDeclarationLocation(doc, en.Name);
                    if (enLoc is not null) return enLoc;
                }
            }
        }

        // 3. 当前文件内局部变量/参数定义
        if (doc.CompileResult.Ast is { } ast)
        {
            var localSpan = FindLocalDeclarationSpan(ast, pos.Line + 1, word);
            if (localSpan is not null)
            {
                return ToLocation(doc.FilePath, localSpan.Value);
            }
        }

        // 4. 当前文件及导入模块（含 .ers 与 .lua）的顶层声明
        var declLoc = FindTopLevelDeclarationLocation(doc, word);
        if (declLoc is not null) return declLoc;

        // 5. 工作区 .erc 实体定义（角色/素質/标志/道具/地点）
        if (TryFindErcEntity(word, out var erc) && erc is not null)
        {
            return ToLocation(erc.FilePath, erc.Span);
        }

        // 6. 工作区 C# [EraModule] / [EraHostType] 定义
        if (_workspace.TryGetCSharpHostLocation(word, out var csLoc))
        {
            int line0 = Math.Max(0, csLoc.Line - 1);
            return new LspLocation(
                EraLspWorkspace.FilePathToUri(csLoc.FilePath),
                new LspRange(new LspPosition(line0, 0), new LspPosition(line0, 0)));
        }

        return null;
    }

    // =========================================================================
    // 5. Signature Help
    // =========================================================================

    public LspSignatureHelp? GetSignatureHelp(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        int col = Math.Clamp(pos.Character, 0, line.Length);
        string prefix = line[..col];

        if (!TryExtractCallContext(prefix, out string calleeExpr, out int activeParam))
        {
            return null;
        }

        FunctionType? fnType = null;
        string displayName = calleeExpr;

        // .erc 动词签名提示
        if (doc.FileKind == EraFileKind.Config && ErcVerbSignatures.TryGetValue(calleeExpr, out var ercFn))
        {
            fnType = ercFn;
        }
        else if (Regex.Match(calleeExpr, @"^new\s+([A-Za-z_][A-Za-z0-9_]*)$") is { Success: true } newMatch)
        {
            string clsName = newMatch.Groups[1].Value;
            if (clsName == "StringBuilder")
            {
                fnType = new FunctionType([("initial", EraType.Any, true)], doc.Catalog.NamedTypes["StringBuilder"]);
                displayName = "new StringBuilder";
            }
            else if (FindClassDeclInDocOrImports(doc, clsName) is { } clsDecl)
            {
                var ps = clsDecl.PrimaryCtorParams.Select(p => (p.Name, p.Type is not null ? (EraType)new PrimitiveType(FormatTypeRef(p.Type)) : EraType.Any, p.DefaultValue is not null)).ToArray();
                fnType = new FunctionType(ps, new PrimitiveType(clsName));
                displayName = $"new {clsName}";
            }
        }
        else if (calleeExpr.Contains('.'))
        {
            int lastDot = calleeExpr.LastIndexOf('.');
            string recv = calleeExpr[..lastDot].TrimEnd('?');
            string mem = calleeExpr[(lastDot + 1)..].Trim();
            if (string.IsNullOrEmpty(recv) &&
                TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, prefix[..prefix.LastIndexOf('.')] + ".", out string multiRecv))
            {
                recv = multiRecv;
            }

            var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, recv);
            if (recvType is not null && ResolveMemberType(recvType.UnwrapNullable(), mem, doc) is FunctionType mf)
            {
                fnType = mf;
                displayName = mem;
            }
        }
        else
        {
            var resolved = ResolveExpressionTypeForCursor(doc, pos.Line, calleeExpr);
            if (resolved is FunctionType f)
            {
                fnType = f;
            }
            else if (resolved is RecordType rec)
            {
                fnType = new FunctionType(rec.Fields.Select(kv => (kv.Key, kv.Value, false)).ToArray(), rec);
            }
        }

        if (fnType is null) return null;

        var paramInfos = fnType.Parameters
            .Select(p => new LspParameterInformation($"{p.Name}{(p.Optional ? "?" : "")}: {p.Type}"))
            .ToArray();
        string sigLabel = $"{displayName}({string.Join(", ", paramInfos.Select(p => p.Label))}): {fnType.ReturnType}";
        string? docText = BuiltInDocs.GetValueOrDefault(calleeExpr) ?? BuiltInDocs.GetValueOrDefault(displayName);

        var sig = new LspSignatureInformation(sigLabel, MakeDoc(docText), paramInfos);
        int clampedParam = paramInfos.Length == 0 ? 0 : Math.Min(activeParam, paramInfos.Length - 1);
        return new LspSignatureHelp([sig], 0, clampedParam);
    }

    // =========================================================================
    // 6. Document Symbols (Outline)
    // =========================================================================

    public IReadOnlyList<LspDocumentSymbol> GetDocumentSymbols(AnalyzedDocument doc)
    {
        var ast = doc.CompileResult.Ast;
        if (ast is null) return [];

        var symbols = new List<LspDocumentSymbol>();
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn:
                    var fnRange = SpanToRange(fn.Span, doc.Lines);
                    string detail = doc.CompileResult.TypeInfo?.Functions.TryGetValue(fn.Name, out var ft) == true
                        ? ft.ToString()
                        : $"({string.Join(", ", fn.Parameters.Select(p => p.Name))})";
                    symbols.Add(new LspDocumentSymbol(
                        fn.Name,
                        detail,
                        doc.FileKind == EraFileKind.Kojo ? LspSymbolKind.Event : LspSymbolKind.Function,
                        fnRange,
                        fnRange));
                    break;

                case ClassDecl cls:
                    var clsRange = SpanToRange(cls.Span, doc.Lines);
                    var children = new List<LspDocumentSymbol>();
                    foreach (var cp in cls.PrimaryCtorParams)
                    {
                        if (cp.AccessModifier is null) continue;
                        var r = SpanToRange(cp.Span, doc.Lines);
                        children.Add(new LspDocumentSymbol(cp.Name, cp.Type is not null ? FormatTypeRef(cp.Type) : null, LspSymbolKind.Field, r, r));
                    }

                    foreach (var m in cls.Members)
                    {
                        var mr = SpanToRange(m.Span, doc.Lines);
                        switch (m)
                        {
                            case ClassFieldMember f:
                                children.Add(new LspDocumentSymbol(f.Name, f.Type is not null ? FormatTypeRef(f.Type) : null, LspSymbolKind.Field, mr, mr));
                                break;
                            case ClassPropertyMember p:
                                children.Add(new LspDocumentSymbol(p.Name, p.Type is not null ? FormatTypeRef(p.Type) : null, LspSymbolKind.Property, mr, mr));
                                break;
                            case ClassMethodMember mm:
                                children.Add(new LspDocumentSymbol(mm.Name, $"({string.Join(", ", mm.Parameters.Select(p => p.Name))})", LspSymbolKind.Method, mr, mr));
                                break;
                        }
                    }

                    symbols.Add(new LspDocumentSymbol(
                        cls.Name,
                        cls.IsPartial ? "partial class" : "class",
                        LspSymbolKind.Class,
                        clsRange,
                        clsRange,
                        children));
                    break;

                case RecordDecl rec:
                    var recRange = SpanToRange(rec.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol(rec.Name, "record", LspSymbolKind.Struct, recRange, recRange));
                    break;

                case InterfaceDecl iface:
                    var ifRange = SpanToRange(iface.Span, doc.Lines);
                    var ifChildren = iface.Methods
                        .Select(m =>
                        {
                            var r = SpanToRange(m.Span, doc.Lines);
                            return new LspDocumentSymbol(m.Name, null, LspSymbolKind.Method, r, r);
                        }).ToList();
                    symbols.Add(new LspDocumentSymbol(iface.Name, "interface", LspSymbolKind.Interface, ifRange, ifRange, ifChildren));
                    break;

                case EnumDecl en:
                    var enRange = SpanToRange(en.Span, doc.Lines);
                    var enChildren = en.Members
                        .Select(m =>
                        {
                            var r = SpanToRange(m.Span, doc.Lines);
                            return new LspDocumentSymbol(m.Name, null, LspSymbolKind.EnumMember, r, r);
                        }).ToList();
                    symbols.Add(new LspDocumentSymbol(en.Name, "enum", LspSymbolKind.Enum, enRange, enRange, enChildren));
                    break;

                case ConfigDecl cfg:
                    var cfgSelRange = SpanToRange(cfg.Span, doc.Lines);
                    int endLine0 = cfgSelRange.Start.Line;
                    for (int li = cfgSelRange.Start.Line + 1; li < doc.Lines.Length; li++)
                    {
                        string t = doc.Lines[li].Trim();
                        if (string.IsNullOrEmpty(t) || t.StartsWith("//", StringComparison.Ordinal)) continue;
                        if (doc.Lines[li].Length > 0 && !char.IsWhiteSpace(doc.Lines[li][0]) &&
                            Regex.IsMatch(t, @"^(?:game|chara|talent|flag|item|location|const|#|includes|defaults)\b"))
                        {
                            break;
                        }

                        endLine0 = li;
                    }

                    var cfgFullRange = new LspRange(
                        cfgSelRange.Start,
                        new LspPosition(endLine0, doc.Lines.Length > endLine0 ? doc.Lines[endLine0].Length : cfgSelRange.End.Character));
                    string label = string.IsNullOrEmpty(cfg.Key) ? cfg.Kind : $"{cfg.Kind}(\"{cfg.Key}\")";
                    symbols.Add(new LspDocumentSymbol(label, cfg.Kind, LspSymbolKind.Object, cfgFullRange, cfgSelRange));
                    break;

                case TopLevelStmtDecl { Statement: VarDeclStmt v }:
                    var vRange = SpanToRange(v.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol(v.Name, v.IsConst ? "const" : "let", v.IsConst ? LspSymbolKind.Constant : LspSymbolKind.Variable, vRange, vRange));
                    break;
            }
        }

        return symbols;
    }

    // =========================================================================
    // 7. Inlay Hints
    // =========================================================================

    public IReadOnlyList<LspInlayHint> GetInlayHints(AnalyzedDocument doc, LspRange? requestedRange)
    {
        if (!_workspace.EnableInlayHints || doc.FileKind != EraFileKind.Script) return [];
        var typeInfo = doc.CompileResult.TypeInfo;
        if (typeInfo is null || typeInfo.TypeHints.Count == 0) return [];

        var hints = new List<LspInlayHint>();
        var usedPositions = new HashSet<(int Line, int Col)>();

        foreach (var h in typeInfo.TypeHints)
        {
            if (h.Kind != TypeHintKind.Variable) continue;
            if (h.InferredType == EraType.Any || h.InferredType == EraType.Void) continue;
            if (h.Name.StartsWith("__", StringComparison.Ordinal)) continue;

            int lineIdx = h.Span.Line - 1;
            if (lineIdx < 0 || lineIdx >= doc.Lines.Length) continue;
            if (requestedRange is not null &&
                (lineIdx < requestedRange.Start.Line || lineIdx > requestedRange.End.Line))
            {
                continue;
            }

            string lineText = doc.Lines[lineIdx];
            var m = Regex.Match(lineText, $@"\b(?:const|let|local)\s+({Regex.Escape(h.Name)})\b(?!\s*:)");
            if (!m.Success) continue;

            int insertCol = m.Groups[1].Index + m.Groups[1].Length;
            if (!usedPositions.Add((lineIdx, insertCol))) continue;

            string typeStr = h.InferredType.ToString();
            if (typeStr.Length > 40) typeStr = typeStr[..37] + "...";

            hints.Add(new LspInlayHint(
                new LspPosition(lineIdx, insertCol),
                $": {typeStr}",
                LspInlayHintKind.Type,
                PaddingLeft: false,
                PaddingRight: true));
        }

        return hints;
    }

    // =========================================================================
    // 8. Semantic Tokens (full)
    // =========================================================================

    public LspSemanticTokens GetSemanticTokens(AnalyzedDocument doc)
    {
        if (doc.FileKind == EraFileKind.Kojo)
        {
            return new LspSemanticTokens([]);
        }

        var (tokens, _) = EraLexer.Tokenize(doc.Text, doc.FilePath, customConfigKinds: doc.Catalog.CustomConfigKinds);
        if (tokens.Count == 0) return new LspSemanticTokens([]);

        var knownTypes = CollectAllKnownTypes(doc);
        var typeInfo = doc.CompileResult.TypeInfo;
        var ast = doc.CompileResult.Ast;

        var funcNames = new HashSet<string>(StringComparer.Ordinal);
        var constNames = new HashSet<string>(StringComparer.Ordinal);
        var paramNames = new HashSet<string>(StringComparer.Ordinal);

        if (typeInfo is not null)
        {
            foreach (string fn in typeInfo.Functions.Keys) funcNames.Add(fn);
        }

        if (ast is not null)
        {
            CollectSemanticNameHints(ast, funcNames, constNames, paramNames);
        }

        var rawTokens = new List<(int Line, int Col, int Len, int Type, int Mods)>(tokens.Count / 2);

        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Span.Line < 1 || tok.Span.Column < 1 || tok.Span.Length <= 0) continue;

            int line = tok.Span.Line - 1;
            int col = tok.Span.Column - 1;
            int len = tok.Span.Length;
            EraTokenKind? prev = i > 0 ? tokens[i - 1].Kind : null;
            EraTokenKind? next = i + 1 < tokens.Count ? tokens[i + 1].Kind : null;

            if (tok.Kind is EraTokenKind.HashAssert or EraTokenKind.HashRun or EraTokenKind.HashComplete or EraTokenKind.HashThrough)
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeMacro, 0));
                continue;
            }

            if (tok.Kind != EraTokenKind.Identifier) continue;

            if (prev == EraTokenKind.At)
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeDecorator, 0));
                continue;
            }

            if (prev is EraTokenKind.Dot or EraTokenKind.QuestionDot)
            {
                int mType = next == EraTokenKind.LParen
                    ? LspSemanticTokenLegend.TypeMethod
                    : LspSemanticTokenLegend.TypeProperty;
                rawTokens.Add((line, col, len, mType, 0));
                continue;
            }

            if (knownTypes.TryGetValue(tok.Text, out var kt))
            {
                int semType = kt switch
                {
                    ClassType => LspSemanticTokenLegend.TypeClass,
                    EnumType => LspSemanticTokenLegend.TypeEnum,
                    InterfaceType => LspSemanticTokenLegend.TypeInterface,
                    RecordType => LspSemanticTokenLegend.TypeStruct,
                    _ => LspSemanticTokenLegend.TypeType,
                };
                int mods = tok.Text is "StringBuilder" or "Chara" or "World" ? LspSemanticTokenLegend.ModDefaultLibrary : 0;
                rawTokens.Add((line, col, len, semType, mods));
                continue;
            }

            if (next == EraTokenKind.LParen || funcNames.Contains(tok.Text))
            {
                int mods = prev == EraTokenKind.Function ? LspSemanticTokenLegend.ModDeclaration : 0;
                if (doc.Catalog.Globals.ContainsKey(tok.Text)) mods |= LspSemanticTokenLegend.ModDefaultLibrary;
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeFunction, mods));
                continue;
            }

            if (doc.Catalog.Globals.TryGetValue(tok.Text, out var gt))
            {
                int st = gt is HostObjectType { IsCharacter: false }
                    ? LspSemanticTokenLegend.TypeNamespace
                    : LspSemanticTokenLegend.TypeVariable;
                rawTokens.Add((line, col, len, st, LspSemanticTokenLegend.ModReadonly | LspSemanticTokenLegend.ModDefaultLibrary));
                continue;
            }

            if (paramNames.Contains(tok.Text))
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeParameter, 0));
                continue;
            }

            if (constNames.Contains(tok.Text))
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeVariable, LspSemanticTokenLegend.ModReadonly));
            }
        }

        rawTokens.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Col.CompareTo(b.Col));

        var data = new int[rawTokens.Count * 5];
        int prevLine = 0;
        int prevCol = 0;
        for (int i = 0; i < rawTokens.Count; i++)
        {
            var t = rawTokens[i];
            int dLine = t.Line - prevLine;
            int dCol = dLine == 0 ? t.Col - prevCol : t.Col;
            data[i * 5 + 0] = dLine;
            data[i * 5 + 1] = dCol;
            data[i * 5 + 2] = t.Len;
            data[i * 5 + 3] = t.Type;
            data[i * 5 + 4] = t.Mods;
            prevLine = t.Line;
            prevCol = t.Col;
        }

        return new LspSemanticTokens(data);
    }

    // =========================================================================
    // Internal Helpers: Type & Scope Resolution
    // =========================================================================

    private sealed record ScopeSymbol(EraType Type, int Kind, string? Doc = null);

    private Dictionary<string, ScopeSymbol> CollectScopeSymbols(AnalyzedDocument doc, int cursorLineZeroBased)
    {
        var result = new Dictionary<string, ScopeSymbol>(StringComparer.Ordinal);
        int cursorLine1 = cursorLineZeroBased + 1;

        var ast = doc.CompileResult.Ast;
        var typeInfo = doc.CompileResult.TypeInfo;

        var fallback = TryCompileSanitizedForCursor(doc, cursorLineZeroBased);
        if (fallback is not null && fallback.Ast is not null)
        {
            if (ast is null || doc.CompileResult.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                ast = fallback.Ast;
                typeInfo = fallback.TypeInfo;
            }
        }

        var hintsByName = new Dictionary<string, EraType>(StringComparer.Ordinal);
        if (typeInfo is not null)
        {
            foreach (var h in typeInfo.TypeHints)
            {
                if (h.Span.Line <= cursorLine1)
                {
                    hintsByName[h.Name] = h.InferredType;
                }
            }
        }

        if (ast is not null)
        {
            WalkDeclsForScope(ast.Declarations, cursorLine1, doc, typeInfo, hintsByName, result);
        }

        return result;
    }

    private EraCompileResult? TryCompileSanitizedForCursor(AnalyzedDocument doc, int cursorLineZeroBased)
    {
        if (cursorLineZeroBased < 0 || cursorLineZeroBased >= doc.Lines.Length) return null;

        bool changed = false;
        var copy = (string[])doc.Lines.Clone();
        for (int i = 0; i < copy.Length; i++)
        {
            string trimmed = copy[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            bool isIncompleteCursorLine = i == cursorLineZeroBased &&
                (trimmed.EndsWith('.') || trimmed.EndsWith("?.", StringComparison.Ordinal) ||
                 trimmed.EndsWith('=') || trimmed.EndsWith('(') || trimmed.EndsWith(':'));
            bool isTrailingDot = trimmed.EndsWith('.') || trimmed.EndsWith("?.", StringComparison.Ordinal);

            if (isTrailingDot || isIncompleteCursorLine)
            {
                copy[i] = "";
                changed = true;
            }
        }

        if (!changed) return null;

        string sanitized = string.Join('\n', copy);
        var compiler = new EraCompiler(doc.Catalog);
        return compiler.Compile(
            sanitized,
            doc.FilePath,
            useCache: false,
            importedModules: doc.ImportedModules.Count > 0 ? doc.ImportedModules : null);
    }

    private void WalkDeclsForScope(
        IReadOnlyList<EraDecl> decls,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        foreach (var decl in decls)
        {
            switch (decl)
            {
                case TopLevelStmtDecl top:
                    CollectStmtScope(top.Statement, cursorLine1, doc, typeInfo, hintsByName, result);
                    break;

                case FunctionDecl fn:
                    if (IsCursorInsideBlock(doc.Lines, fn.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                    {
                        foreach (var p in fn.Parameters)
                        {
                            var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                     ?? hintsByName.GetValueOrDefault(p.Name)
                                     ?? EraType.Any;
                            result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "函数参数");
                        }

                        CollectBlockScope(fn.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                    }

                    break;

                case ClassDecl cls:
                    if (IsCursorInsideBlock(doc.Lines, cls.Span.Line, cursorLine1, isIndentBased: false))
                    {
                        if (typeInfo is not null && typeInfo.Classes.TryGetValue(cls.Name, out var clsType))
                        {
                            result["this"] = new ScopeSymbol(clsType, LspCompletionItemKind.Keyword, $"当前类 `{cls.Name}` 实例");
                        }

                        foreach (var m in cls.Members)
                        {
                            if (m is ClassMethodMember mm && IsCursorInsideBlock(doc.Lines, mm.Span.Line, cursorLine1, isIndentBased: false))
                            {
                                foreach (var p in mm.Parameters)
                                {
                                    var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                             ?? hintsByName.GetValueOrDefault(p.Name)
                                             ?? EraType.Any;
                                    result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "方法参数");
                                }

                                CollectBlockScope(mm.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                            }
                        }
                    }

                    break;
            }
        }
    }

    private void CollectBlockScope(
        BlockStmt block,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        foreach (var stmt in block.Statements)
        {
            if (stmt.Span.Line > cursorLine1) break;
            CollectStmtScope(stmt, cursorLine1, doc, typeInfo, hintsByName, result);
        }
    }

    private void CollectStmtScope(
        EraStmt stmt,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        switch (stmt)
        {
            case VarDeclStmt v:
                var vt = ResolveTypeRefSafe(v.Type, doc, typeInfo)
                         ?? (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(v.Initializer, out var initT) ? initT : null)
                         ?? hintsByName.GetValueOrDefault(v.Name)
                         ?? InferSimpleExprType(v.Initializer, doc, result)
                         ?? EraType.Any;
                result[v.Name] = new ScopeSymbol(vt, v.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                CollectArrowScopesInExpr(v.Initializer, cursorLine1, doc, typeInfo, hintsByName, result);
                break;

            case DestructureObjectStmt dobj:
                var srcObjT = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(dobj.Initializer, out var sot) ? sot : EraType.Any;
                foreach (string n in dobj.Names)
                {
                    var ft = ResolveMemberType(srcObjT.UnwrapNullable(), n, doc) ?? EraType.Any;
                    result[n] = new ScopeSymbol(ft, dobj.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                break;

            case DestructureArrayStmt darr:
                var srcArrT = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(darr.Initializer, out var sat) ? sat : EraType.Any;
                var elemT = srcArrT is ArrayType at ? at.Element : EraType.Any;
                foreach (string n in darr.Names)
                {
                    result[n] = new ScopeSymbol(elemT, darr.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                if (darr.RestName is not null)
                {
                    result[darr.RestName] = new ScopeSymbol(new ArrayType(elemT), darr.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                break;

            case UsingStmt u:
                var targetT = (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(u.Target, out var ut) ? ut : null)
                              ?? InferSimpleExprType(u.Target, doc, result);
                if (targetT is not null)
                {
                    foreach (var item in BuildMemberCompletions(targetT, doc))
                    {
                        var mt = ResolveMemberType(targetT.UnwrapNullable(), item.Label, doc) ?? EraType.Any;
                        result.TryAdd(item.Label, new ScopeSymbol(mt, item.Kind, $"通过 `using` 引入自 `{targetT}`"));
                    }
                }

                break;

            case ForOfStmt fof:
                if (IsCursorInsideBlock(doc.Lines, fof.Span.Line, cursorLine1, isIndentBased: false))
                {
                    var iterT = (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(fof.Iterable, out var itT) ? itT : null)
                                ?? InferSimpleExprType(fof.Iterable, doc, result);
                    var elT = iterT is ArrayType arrT ? arrT.Element : EraType.Any;
                    result[fof.VarName] = new ScopeSymbol(elT, LspCompletionItemKind.Variable, "循环当前迭代元素");
                    result[fof.IndexVarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "循环当前索引（0-based）");
                    CollectBlockScope(fof.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case ForRangeStmt fr:
                if (IsCursorInsideBlock(doc.Lines, fr.Span.Line, cursorLine1, isIndentBased: false))
                {
                    result[fr.VarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "范围循环当前值");
                    result[fr.IndexVarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "循环索引");
                    CollectBlockScope(fr.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case IfStmt ifs:
                if (ifs.ThenBranch is BlockStmt tb && IsCursorInsideBlock(doc.Lines, ifs.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                {
                    CollectBlockScope(tb, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                if (ifs.ElseBranch is BlockStmt eb && IsCursorInsideBlock(doc.Lines, eb.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                {
                    CollectBlockScope(eb, cursorLine1, doc, typeInfo, hintsByName, result);
                }
                else if (ifs.ElseBranch is IfStmt nestedIf)
                {
                    CollectStmtScope(nestedIf, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case WhileStmt ws:
                if (IsCursorInsideBlock(doc.Lines, ws.Span.Line, cursorLine1, isIndentBased: false))
                {
                    CollectBlockScope(ws.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case BlockStmt blk:
                if (IsCursorInsideBlock(doc.Lines, blk.Span.Line, cursorLine1, isIndentBased: false))
                {
                    CollectBlockScope(blk, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case ExprStmt es:
                CollectArrowScopesInExpr(es.Expression, cursorLine1, doc, typeInfo, hintsByName, result);
                break;

            case ReturnStmt { Value: not null } rs:
                CollectArrowScopesInExpr(rs.Value, cursorLine1, doc, typeInfo, hintsByName, result);
                break;
        }
    }

    private void CollectArrowScopesInExpr(
        EraExpr expr,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        switch (expr)
        {
            case CallExpr call:
                EraType? calleeType = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(call.Callee, out var ct)
                    ? ct
                    : InferSimpleExprType(call.Callee, doc, result);
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    var argExpr = call.Arguments[i].Value;
                    if (argExpr is ArrowFnExpr arrow && arrow.BlockBody is not null &&
                        IsCursorInsideBlock(doc.Lines, arrow.Span.Line, cursorLine1, isIndentBased: false))
                    {
                        FunctionType? expectedFn = calleeType is FunctionType fn && i < fn.Parameters.Count
                            ? fn.Parameters[i].Type as FunctionType
                            : null;
                        for (int pi = 0; pi < arrow.Parameters.Count; pi++)
                        {
                            var p = arrow.Parameters[pi];
                            var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                     ?? (expectedFn is not null && pi < expectedFn.Parameters.Count ? expectedFn.Parameters[pi].Type : null)
                                     ?? hintsByName.GetValueOrDefault(p.Name)
                                     ?? EraType.Any;
                            result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "Lambda 参数");
                        }

                        CollectBlockScope(arrow.BlockBody, cursorLine1, doc, typeInfo, hintsByName, result);
                    }
                    else
                    {
                        CollectArrowScopesInExpr(argExpr, cursorLine1, doc, typeInfo, hintsByName, result);
                    }
                }

                break;

            case ArrowFnExpr arrow when arrow.BlockBody is not null && IsCursorInsideBlock(doc.Lines, arrow.Span.Line, cursorLine1, isIndentBased: false):
                foreach (var p in arrow.Parameters)
                {
                    var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo) ?? hintsByName.GetValueOrDefault(p.Name) ?? EraType.Any;
                    result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "Lambda 参数");
                }

                CollectBlockScope(arrow.BlockBody, cursorLine1, doc, typeInfo, hintsByName, result);
                break;
        }
    }

    private EraType? ResolveExpressionTypeForCursor(AnalyzedDocument doc, int cursorLineZeroBased, string exprText)
    {
        exprText = exprText.Trim();
        if (string.IsNullOrEmpty(exprText)) return null;

        var scopeSymbols = CollectScopeSymbols(doc, cursorLineZeroBased);

        var newMatch = Regex.Match(exprText, @"^new\s+([A-Za-z_][A-Za-z0-9_]*)\s*\([^)]*\)(.*)$");
        if (newMatch.Success)
        {
            string typeName = newMatch.Groups[1].Value;
            EraType? current = LookupNamedType(doc, typeName);
            string rest = newMatch.Groups[2].Value.Trim();
            return rest.StartsWith('.') || rest.StartsWith("?.", StringComparison.Ordinal)
                ? WalkMemberChain(current, rest.TrimStart('?', '.'), doc)
                : current;
        }

        var segments = SplitMemberChain(exprText);
        if (segments.Count == 0) return null;

        string rootSeg = segments[0];
        EraType? type = ResolveRootSegmentType(rootSeg, doc, scopeSymbols);
        for (int i = 1; i < segments.Count && type is not null; i++)
        {
            type = ApplyMemberSegment(type, segments[i], doc);
        }

        return type;
    }

    private EraType? WalkMemberChain(EraType? start, string chain, AnalyzedDocument doc)
    {
        if (start is null) return null;
        var cur = start;
        foreach (string seg in SplitMemberChain(chain))
        {
            cur = ApplyMemberSegment(cur, seg, doc);
            if (cur is null) break;
        }

        return cur;
    }

    private EraType? ResolveRootSegmentType(
        string segment,
        AnalyzedDocument doc,
        Dictionary<string, ScopeSymbol> scopeSymbols)
    {
        bool hasCall = segment.Contains('(');
        bool hasIndex = segment.Contains('[');
        string ident = ExtractLeadingIdent(segment);
        if (string.IsNullOrEmpty(ident)) return null;

        EraType? baseType = null;

        if (scopeSymbols.TryGetValue(ident, out var sym))
        {
            baseType = sym.Type;
        }
        else if (doc.CompileResult.TypeInfo is { } ti)
        {
            if (ti.Functions.TryGetValue(ident, out var fnT)) baseType = fnT;
            else if (ti.TopLevelSymbols.TryGetValue(ident, out var topT)) baseType = topT;
            else if (ti.Classes.TryGetValue(ident, out var clsT)) baseType = clsT;
            else if (ti.Records.TryGetValue(ident, out var recT)) baseType = recT;
        }

        baseType ??= LookupEnumOrInterfaceType(doc, ident);
        if (baseType is null && doc.Catalog.Globals.TryGetValue(ident, out var gType))
        {
            baseType = gType;
        }

        if (baseType is null && doc.Catalog.NamedTypes.TryGetValue(ident, out var nType))
        {
            baseType = nType;
        }

        if (baseType is null) return null;

        if (hasCall && baseType is FunctionType fn)
        {
            baseType = fn.ReturnType;
        }

        if (hasIndex)
        {
            baseType = baseType.UnwrapNullable() switch
            {
                ArrayType arr => arr.Element,
                MapType map => map.ValueType,
                _ => EraType.Any,
            };
        }

        return baseType;
    }

    private EraType? ApplyMemberSegment(EraType targetType, string segment, AnalyzedDocument doc)
    {
        bool hasCall = segment.Contains('(');
        bool hasIndex = segment.Contains('[');
        string name = ExtractLeadingIdent(segment);
        if (string.IsNullOrEmpty(name)) return null;

        var memberType = ResolveMemberType(targetType.UnwrapNullable(), name, doc);
        if (memberType is null) return null;

        if (hasCall && memberType is FunctionType fn)
        {
            memberType = fn.ReturnType;
        }

        if (hasIndex)
        {
            memberType = memberType.UnwrapNullable() switch
            {
                ArrayType arr => arr.Element,
                MapType map => map.ValueType,
                _ => EraType.Any,
            };
        }

        return memberType;
    }

    private EraType? ResolveMemberType(EraType targetType, string memberName, AnalyzedDocument doc)
    {
        if (targetType is TypeParamType { Constraint: not null } tp)
        {
            return ResolveMemberType(tp.Constraint.UnwrapNullable(), memberName, doc);
        }

        switch (targetType)
        {
            case ClassType cls:
                return cls.Members.TryGetValue(memberName, out var cm) ? cm.Type : null;
            case RecordType rec:
                return rec.Fields.TryGetValue(memberName, out var rf) ? rf : null;
            case InterfaceType iface:
                return iface.Methods.TryGetValue(memberName, out var im) ? im : null;
            case EnumType en:
                return en.Members.ContainsKey(memberName) ? en : null;
            case ObjectShapeType shape:
                return shape.Fields.TryGetValue(memberName, out var sf) ? sf : null;
            case ArrayType arr:
                return memberName switch
                {
                    "length" => EraType.Int,
                    "push" => new FunctionType([("item", arr.Element, false)], EraType.Void),
                    "filter" or "sort_by" => new FunctionType([("fn", EraType.Any, false)], arr),
                    "map" => new FunctionType([("fn", EraType.Any, false)], new ArrayType(EraType.Any)),
                    "find" => new FunctionType([("fn", EraType.Any, false)], arr.Element.MakeNullable()),
                    "some" or "every" => new FunctionType([("fn", EraType.Any, false)], EraType.Bool),
                    "count" => new FunctionType([("fn", EraType.Any, true)], EraType.Int),
                    _ => null,
                };
            case MapType:
                return memberName == "length" ? EraType.Int : null;
            case PrimitiveType { Name: "string" }:
                return memberName == "length" ? EraType.Int : null;
            case HostObjectType host:
                if (host.Members.TryGetValue(memberName, out var hm)) return hm;
                if (host.Name == "TalentBag")
                {
                    if (doc.Catalog.TryGetTalentDefinition(memberName, out var td)) return td.ValueType;
                    if (doc.Catalog.TalentKeys.Contains(memberName)) return EraType.Bool;
                }

                if (host.Name == "FlagBag" && _workspace.Flags.ContainsKey(memberName))
                {
                    return EraType.Bool;
                }

                if (host.IsCharacter && host.AllowedExpressions is not null && host.AllowedExpressions.Contains(memberName))
                {
                    return new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void);
                }

                return null;
            default:
                return null;
        }
    }

    private EraType? InferSimpleExprType(EraExpr expr, AnalyzedDocument doc, Dictionary<string, ScopeSymbol> scopeSymbols) => expr switch
    {
        NewExpr ne => LookupNamedType(doc, ne.TypeName),
        StringLiteralExpr or TemplateStringExpr => EraType.String,
        IntLiteralExpr => EraType.Int,
        FloatLiteralExpr => EraType.Float,
        BoolLiteralExpr => EraType.Bool,
        IdentExpr id => ResolveRootSegmentType(id.Name, doc, scopeSymbols),
        MemberExpr mem => InferSimpleExprType(mem.Target, doc, scopeSymbols) is { } rt
            ? ResolveMemberType(rt.UnwrapNullable(), mem.MemberName, doc)
            : null,
        CallExpr call => InferSimpleExprType(call.Callee, doc, scopeSymbols) is FunctionType ft
            ? ft.ReturnType
            : null,
        _ => null,
    };

    private Dictionary<string, EraType> CollectAllKnownTypes(AnalyzedDocument doc)
    {
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var (k, v) in doc.Catalog.NamedTypes) map[k] = v;

        if (doc.CompileResult.TypeInfo is { } ti)
        {
            foreach (var (k, v) in ti.Classes) map[k] = v;
            foreach (var (k, v) in ti.Records) map[k] = v;
        }

        if (doc.CompileResult.Ast is { } ast)
        {
            foreach (var d in ast.Declarations)
            {
                if (d is EnumDecl en && !map.ContainsKey(en.Name))
                {
                    map[en.Name] = new EnumType(en.Name, en.Members.ToDictionary(m => m.Name, _ => (object)0, StringComparer.Ordinal));
                }
                else if (d is InterfaceDecl iface && !map.ContainsKey(iface.Name))
                {
                    map[iface.Name] = new InterfaceType(iface.Name, new Dictionary<string, FunctionType>());
                }
            }
        }

        foreach (var exp in doc.ImportedModules.Values)
        {
            foreach (var (k, v) in exp.NamedTypes) map.TryAdd(k, v);
        }

        return map;
    }

    private EraType? LookupNamedType(AnalyzedDocument doc, string name) =>
        CollectAllKnownTypes(doc).TryGetValue(name, out var t) ? t : null;

    private EraType? LookupEnumOrInterfaceType(AnalyzedDocument doc, string name)
    {
        if (CollectAllKnownTypes(doc).TryGetValue(name, out var t) && t is EnumType or InterfaceType)
        {
            return t;
        }

        return null;
    }

    private EraType? ResolveTypeRefSafe(EraTypeRef? typeRef, AnalyzedDocument doc, TypeCheckResult? typeInfo)
    {
        if (typeRef is null) return null;
        return typeRef switch
        {
            SimpleTypeRef s => LookupNamedType(doc, s.Name) ?? (typeInfo?.Classes.TryGetValue(s.Name, out var c) == true ? c : null),
            NullableTypeRef n => ResolveTypeRefSafe(n.Inner, doc, typeInfo)?.MakeNullable(),
            ArrayTypeRef a => new ArrayType(ResolveTypeRefSafe(a.Element, doc, typeInfo) ?? EraType.Any),
            GenericTypeRef g when g.Name == "Map" && g.TypeArguments.Count == 2 =>
                new MapType(
                    ResolveTypeRefSafe(g.TypeArguments[0], doc, typeInfo) ?? EraType.Any,
                    ResolveTypeRefSafe(g.TypeArguments[1], doc, typeInfo) ?? EraType.Any),
            GenericTypeRef g => LookupNamedType(doc, g.Name),
            _ => null,
        };
    }

    // =========================================================================
    // Definition Lookup Helpers
    // =========================================================================

    private LspLocation? FindTopLevelDeclarationLocation(AnalyzedDocument doc, string name)
    {
        if (doc.CompileResult.Ast is { } ast)
        {
            var localDecl = FindDeclSpanInAst(ast, name);
            if (localDecl is not null) return ToLocation(doc.FilePath, localDecl.Value);
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            if (targetPath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            {
                var luaLoc = FindSymbolInLuaFile(targetPath, name);
                if (luaLoc is not null) return luaLoc;
                continue;
            }

            var targetAst = _workspace.GetParsedAst(targetPath);
            if (targetAst is null) continue;
            var span = FindDeclSpanInAst(targetAst, name);
            if (span is not null) return ToLocation(targetPath, span.Value);
        }

        return null;
    }

    private LspLocation? FindSymbolInLuaFile(string luaFilePath, string symbolName)
    {
        string? src = _workspace.GetDocumentText(luaFilePath);
        if (string.IsNullOrEmpty(src)) return null;

        string[] lines = EraLspWorkspace.SplitLines(src);
        string escaped = Regex.Escape(symbolName);
        var pattern = new Regex($@"(?:\bfunction\s+(?:[A-Za-z_][A-Za-z0-9_]*[.:])?{escaped}\b|\b[A-Za-z_][A-Za-z0-9_]*\.{escaped}\s*=|\blocal\s+{escaped}\s*=)");
        for (int i = 0; i < lines.Length; i++)
        {
            var m = pattern.Match(lines[i]);
            if (m.Success)
            {
                return new LspLocation(
                    EraLspWorkspace.FilePathToUri(luaFilePath),
                    new LspRange(new LspPosition(i, m.Index), new LspPosition(i, m.Index + m.Length)));
            }
        }

        return null;
    }

    private LspLocation? FindClassMemberDefinition(AnalyzedDocument doc, string className, string memberName)
    {
        static SourceSpan? SearchAst(EraScriptFile ast, string clsName, string memName)
        {
            foreach (var d in ast.Declarations)
            {
                if (d is not ClassDecl cls || cls.Name != clsName) continue;
                foreach (var cp in cls.PrimaryCtorParams)
                {
                    if (cp.Name == memName) return cp.Span;
                }

                foreach (var m in cls.Members)
                {
                    switch (m)
                    {
                        case ClassFieldMember f when f.Name == memName: return f.Span;
                        case ClassPropertyMember p when p.Name == memName: return p.Span;
                        case ClassMethodMember mm when mm.Name == memName: return mm.Span;
                    }
                }
            }

            return null;
        }

        if (doc.CompileResult.Ast is { } ast)
        {
            var s = SearchAst(ast, className, memberName);
            if (s is not null) return ToLocation(doc.FilePath, s.Value);
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            var tAst = _workspace.GetParsedAst(targetPath);
            if (tAst is null) continue;
            var s = SearchAst(tAst, className, memberName);
            if (s is not null) return ToLocation(targetPath, s.Value);
        }

        return null;
    }

    private ClassDecl? FindClassDeclInDocOrImports(AnalyzedDocument doc, string className)
    {
        if (doc.CompileResult.Ast is { } ast)
        {
            var found = ast.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            var tAst = _workspace.GetParsedAst(targetPath);
            var found = tAst?.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        return null;
    }

    private static SourceSpan? FindDeclSpanInAst(EraScriptFile ast, string name)
    {
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn when fn.Name == name: return fn.Span;
                case ClassDecl cls when cls.Name == name: return cls.Span;
                case RecordDecl rec when rec.Name == name: return rec.Span;
                case InterfaceDecl iface when iface.Name == name: return iface.Span;
                case EnumDecl en when en.Name == name: return en.Span;
                case ConfigDecl cfg when cfg.Key == name: return cfg.Span;
                case TopLevelStmtDecl { Statement: VarDeclStmt v } when v.Name == name: return v.Span;
            }
        }

        return null;
    }

    private static SourceSpan? FindLocalDeclarationSpan(EraScriptFile ast, int cursorLine1, string name)
    {
        SourceSpan? best = null;

        void WalkBlock(BlockStmt blk)
        {
            foreach (var st in blk.Statements)
            {
                if (st.Span.Line > cursorLine1) break;
                switch (st)
                {
                    case VarDeclStmt v when v.Name == name:
                        best = v.Span;
                        break;
                    case ForOfStmt fof when fof.Span.Line <= cursorLine1:
                        if (fof.VarName == name || fof.IndexVarName == name) best = fof.Span;
                        WalkBlock(fof.Body);
                        break;
                    case ForRangeStmt fr when fr.Span.Line <= cursorLine1:
                        if (fr.VarName == name || fr.IndexVarName == name) best = fr.Span;
                        WalkBlock(fr.Body);
                        break;
                    case IfStmt ifs:
                        if (ifs.ThenBranch is BlockStmt tb) WalkBlock(tb);
                        if (ifs.ElseBranch is BlockStmt eb) WalkBlock(eb);
                        break;
                    case WhileStmt ws:
                        WalkBlock(ws.Body);
                        break;
                    case BlockStmt inner:
                        WalkBlock(inner);
                        break;
                }
            }
        }

        foreach (var decl in ast.Declarations)
        {
            if (decl is FunctionDecl fn && fn.Span.Line <= cursorLine1)
            {
                foreach (var p in fn.Parameters)
                {
                    if (p.Name == name) best = p.Span;
                }

                WalkBlock(fn.Body);
            }
            else if (decl is ClassDecl cls && cls.Span.Line <= cursorLine1)
            {
                foreach (var m in cls.Members.OfType<ClassMethodMember>())
                {
                    if (m.Span.Line <= cursorLine1)
                    {
                        foreach (var p in m.Parameters)
                        {
                            if (p.Name == name) best = p.Span;
                        }

                        WalkBlock(m.Body);
                    }
                }
            }
        }

        return best;
    }

    private LspLocation ToLocation(string filePath, SourceSpan span)
    {
        string? text = _workspace.GetDocumentText(filePath);
        string[] lines = text is not null ? EraLspWorkspace.SplitLines(text) : [];
        return new LspLocation(EraLspWorkspace.FilePathToUri(filePath), SpanToRange(span, lines));
    }

    private bool TryFindErcEntity(string key, out ErcEntityInfo? info)
    {
        if (_workspace.Characters.TryGetValue(key, out info)) return true;
        if (_workspace.Talents.TryGetValue(key, out info)) return true;
        if (_workspace.Flags.TryGetValue(key, out info)) return true;
        if (_workspace.Items.TryGetValue(key, out info)) return true;
        if (_workspace.Locations.TryGetValue(key, out info)) return true;
        if (_workspace.Games.TryGetValue(key, out info)) return true;
        info = null;
        return false;
    }

    // =========================================================================
    // Import / Path / Text Parsing Utilities
    // =========================================================================

    private List<LspCompletionItem> CompleteRelativePaths(AnalyzedDocument doc, string partialPath)
    {
        string? baseDir = Path.GetDirectoryName(doc.FilePath);
        if (string.IsNullOrEmpty(baseDir)) return [];

        string dirPart = "";
        int lastSlash = partialPath.LastIndexOf('/');
        if (lastSlash >= 0) dirPart = partialPath[..(lastSlash + 1)];

        string searchDir = string.IsNullOrEmpty(dirPart)
            ? baseDir
            : Path.GetFullPath(Path.Combine(baseDir, dirPart));
        if (!Directory.Exists(searchDir)) return [];

        var items = new List<LspCompletionItem>();
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(searchDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules") continue;
                items.Add(new LspCompletionItem(name + "/", LspCompletionItemKind.File, "目录"));
            }

            foreach (string file in Directory.EnumerateFiles(searchDir))
            {
                if (PathEquals(file, doc.FilePath)) continue;
                string ext = Path.GetExtension(file);
                if (ext.Equals(".ers", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".erc", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".erk", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    string label = ext.Equals(".lua", StringComparison.OrdinalIgnoreCase) ? "原生 Lua 模块 (.lua)" : $"EraScript 文件 ({ext})";
                    items.Add(new LspCompletionItem(name, LspCompletionItemKind.File, label));
                }
            }
        }
        catch
        {
            // 忽略文件系统访问异常
        }

        return items;
    }

    private List<LspCompletionItem> CompleteImportSymbols(AnalyzedDocument doc, string modulePath)
    {
        string? resolved = EraLspWorkspace.ResolveRelativeModulePath(Path.GetDirectoryName(doc.FilePath), modulePath);
        if (resolved is null) return [];

        EraModuleExports? exports = _workspace.GetModuleExportsForPath(resolved);
        if (exports is null) return [];

        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in exports.NamedTypes)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        foreach (var (k, v) in exports.Values)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        return items;
    }

    private static bool TryGetPathCompletionContext(string prefix, out string partialPath)
    {
        var m = Regex.Match(prefix, @"(?:\b(?:from|FROM|include|includes)\s*\(?\s*)""([^""]*)$");
        if (m.Success)
        {
            partialPath = m.Groups[1].Value;
            return true;
        }

        partialPath = "";
        return false;
    }

    private static bool TryGetImportSymbolsContext(string line, int col, out string? modulePath)
    {
        var m = Regex.Match(line, @"\b(?:import|@IMPORT)\s*\{([^}]*)\}\s*(?:from|FROM)\s*""([^""]+)""");
        if (m.Success)
        {
            int braceStart = m.Groups[1].Index;
            int braceEnd = braceStart + m.Groups[1].Length;
            if (col >= braceStart && col <= braceEnd)
            {
                modulePath = m.Groups[2].Value;
                return true;
            }
        }

        modulePath = null;
        return false;
    }

    private static bool TryStripKojoScriptPrefix(string trimmedPrefix, out string scriptPrefix)
    {
        foreach (string kw in new[] { "@ELSEIF ", "@ELSE IF ", "@DO ", "@IF ", "@RETURN " })
        {
            if (trimmedPrefix.StartsWith(kw, StringComparison.Ordinal))
            {
                scriptPrefix = trimmedPrefix[kw.Length..];
                return true;
            }
        }

        scriptPrefix = "";
        return false;
    }

    private static bool IsTypeAnnotationPosition(string prefix)
    {
        // 匹配 `x: |` / `foo(a: |` / `function f(): |` / `let x: |`，但排除对象字面量 `{ key: val }` 与 `switch` / `? :`
        if (Regex.IsMatch(prefix, @"\b(?:let|const|public|private|readonly|static)\s+[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"\)\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"(?:\(|,)\s*(?:public\s+|private\s+|readonly\s+)*[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$") &&
            !prefix.Contains('{'))
        {
            return true;
        }

        return false;
    }

    private static bool TryExtractMemberAccessReceiverMultiline(string[] lines, int lineIdx, string prefix, out string receiverExpr)
    {
        if (TryExtractMemberAccessReceiver(prefix, out receiverExpr))
        {
            return true;
        }

        // 支持多行链式调用：`sb.append_line("x")\n  .indent()\n  .` 或 `  .app|`
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;
        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        string beforeDot = prefix[..(end - 1)].TrimEnd('?').Trim();
        if (!string.IsNullOrEmpty(beforeDot))
        {
            return false;
        }

        // 向上拼接延续链条，直到遇到不是以 `.` 开头的首行接收者
        var parts = new Stack<string>();
        int startPrev = Math.Min(lineIdx - 1, lines.Length - 1);
        for (int i = startPrev; i >= Math.Max(0, startPrev - 20); i--)
        {
            string prevTrimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(prevTrimmed) || prevTrimmed.StartsWith("//", StringComparison.Ordinal))
            {
                break;
            }

            if (prevTrimmed.StartsWith('.') || prevTrimmed.StartsWith("?.", StringComparison.Ordinal))
            {
                parts.Push(prevTrimmed);
                continue;
            }

            // 首行可能是 `sb.append_line(...)` 或 `const x = sb.append(...)`
            string head = ExtractReceiverBeforeDot(prevTrimmed + ".");
            if (!string.IsNullOrEmpty(head))
            {
                parts.Push(head);
            }

            break;
        }

        if (parts.Count == 0)
        {
            receiverExpr = "";
            return false;
        }

        receiverExpr = string.Concat(parts);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    private static bool TryExtractMemberAccessReceiver(string prefix, out string receiverExpr)
    {
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;

        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        string beforeDot = prefix[..end];
        receiverExpr = ExtractReceiverBeforeDot(beforeDot);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    private static string ExtractReceiverBeforeDot(string beforeDot)
    {
        int i = beforeDot.Length;
        if (i > 0 && beforeDot[i - 1] == '.') i--;
        if (i > 0 && beforeDot[i - 1] == '?') i--;
        while (i > 0 && char.IsWhiteSpace(beforeDot[i - 1])) i--;

        int end = i;
        int parenDepth = 0;
        int bracketDepth = 0;

        while (i > 0)
        {
            char c = beforeDot[i - 1];
            if (c == ')') { parenDepth++; i--; continue; }
            if (c == '(')
            {
                if (parenDepth == 0) break;
                parenDepth--;
                i--;
                continue;
            }

            if (c == ']') { bracketDepth++; i--; continue; }
            if (c == '[')
            {
                if (bracketDepth == 0) break;
                bracketDepth--;
                i--;
                continue;
            }

            if (parenDepth > 0 || bracketDepth > 0)
            {
                i--;
                continue;
            }

            if (IsIdentChar(c) || c == '.' || c == '?')
            {
                i--;
                continue;
            }

            break;
        }

        string raw = beforeDot[i..end].Trim();
        string before = beforeDot[..i].TrimEnd();
        if (before.EndsWith("new", StringComparison.Ordinal) &&
            (before.Length == 3 || !IsIdentChar(before[^4])))
        {
            raw = "new " + raw;
        }

        return raw;
    }

    private static bool TryExtractCallContext(string prefix, out string calleeExpr, out int activeParam)
    {
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;
        int commas = 0;
        bool inString = false;
        char quote = '\0';

        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            char c = prefix[i];
            if (inString)
            {
                if (c == quote && (i == 0 || prefix[i - 1] != '\\')) inString = false;
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == ')') parenDepth++;
            else if (c == ']') bracketDepth++;
            else if (c == '}') braceDepth++;
            else if (c == '[' && bracketDepth > 0) bracketDepth--;
            else if (c == '{' && braceDepth > 0) braceDepth--;
            else if (c == ',')
            {
                if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0) commas++;
            }
            else if (c == '(')
            {
                if (parenDepth == 0)
                {
                    string beforeParen = prefix[..i].TrimEnd();
                    string recv = ExtractReceiverBeforeDot(beforeParen + ".");
                    if (!string.IsNullOrEmpty(recv))
                    {
                        calleeExpr = recv;
                        activeParam = commas;
                        return true;
                    }

                    break;
                }

                parenDepth--;
            }
        }

        calleeExpr = "";
        activeParam = 0;
        return false;
    }

    private static List<string> SplitMemberChain(string expr)
    {
        var list = new List<string>();
        int start = 0;
        int pDepth = 0;
        int bDepth = 0;
        bool inStr = false;
        char quote = '\0';

        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (inStr)
            {
                if (c == quote && (i == 0 || expr[i - 1] != '\\')) inStr = false;
                continue;
            }

            if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
            if (c == '(') pDepth++;
            else if (c == ')') pDepth = Math.Max(0, pDepth - 1);
            else if (c == '[') bDepth++;
            else if (c == ']') bDepth = Math.Max(0, bDepth - 1);
            else if (c == '.' && pDepth == 0 && bDepth == 0)
            {
                string seg = expr[start..i].Trim().TrimEnd('?');
                if (!string.IsNullOrEmpty(seg)) list.Add(seg);
                start = i + 1;
            }
        }

        string tail = expr[start..].Trim().TrimEnd('?');
        if (!string.IsNullOrEmpty(tail)) list.Add(tail);
        return list;
    }

    private static string ExtractLeadingIdent(string seg)
    {
        int i = 0;
        while (i < seg.Length && IsIdentChar(seg[i])) i++;
        return seg[..i];
    }

    private static string? DetectActiveConfigBlockKind(string[] lines, int cursorLine)
    {
        for (int i = Math.Min(cursorLine, lines.Length - 1); i >= 0; i--)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;

            if (Regex.IsMatch(trimmed, @"^(chara|talent|flag|item|location|game)_end\s*\(\s*\)$"))
            {
                return null;
            }

            var m = Regex.Match(trimmed, @"^(chara|talent|flag|item|location|game)\s*(?:\(|""|\{)");
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
        }

        return null;
    }

    private static bool IsInsideMultilineDoBlock(string[] lines, int cursorLine)
    {
        int depth = 0;
        bool insideDo = false;
        for (int i = 0; i <= Math.Min(cursorLine, lines.Length - 1); i++)
        {
            string trimmed = lines[i].Trim();
            if (!insideDo && Regex.IsMatch(trimmed, @"^@DO\s*\{"))
            {
                insideDo = true;
                depth = 0;
            }

            if (insideDo)
            {
                foreach (char c in lines[i])
                {
                    if (c == '{') depth++;
                    else if (c == '}') depth--;
                }

                if (i < cursorLine && depth <= 0) insideDo = false;
            }
        }

        return insideDo && depth > 0;
    }

    private static bool TryGetWordRangeAt(string line, int col, out string word, out int start, out int end)
    {
        col = Math.Clamp(col, 0, line.Length);
        if (col == line.Length && col > 0 && IsIdentChar(line[col - 1])) col--;
        else if (col > 0 && !IsIdentChar(line[col]) && IsIdentChar(line[col - 1])) col--;

        if (col >= line.Length || !IsIdentChar(line[col]))
        {
            word = "";
            start = end = col;
            return false;
        }

        start = col;
        while (start > 0 && IsIdentChar(line[start - 1])) start--;
        end = col + 1;
        while (end < line.Length && IsIdentChar(line[end])) end++;
        word = line[start..end];
        return word.Length > 0;
    }

    private static bool TryGetStringLiteralAt(string line, int col, out string value)
    {
        bool inStr = false;
        int start = -1;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                if (!inStr)
                {
                    inStr = true;
                    start = i + 1;
                }
                else
                {
                    if (col >= start && col <= i)
                    {
                        value = line[start..i];
                        return true;
                    }

                    inStr = false;
                }
            }
        }

        value = "";
        return false;
    }

    private static bool IsCursorInsideBlock(string[] lines, int startLine1, int cursorLine1, bool isIndentBased)
    {
        if (cursorLine1 < startLine1) return false;
        if (isIndentBased) return true;

        int startIdx = Math.Max(0, startLine1 - 1);
        int cursorIdx = Math.Clamp(cursorLine1 - 1, 0, Math.Max(0, lines.Length - 1));
        int depth = 0;
        bool sawOpen = false;
        bool inStr = false;
        char quote = '\0';

        for (int i = startIdx; i < lines.Length; i++)
        {
            string l = lines[i];
            for (int cIdx = 0; cIdx < l.Length; cIdx++)
            {
                char c = l[cIdx];
                if (!inStr && c == '/' && cIdx + 1 < l.Length && l[cIdx + 1] == '/') break;
                if (inStr)
                {
                    if (c == quote && (cIdx == 0 || l[cIdx - 1] != '\\')) inStr = false;
                    continue;
                }

                if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
                if (c == '{') { depth++; sawOpen = true; }
                else if (c == '}')
                {
                    depth--;
                    if (sawOpen && depth <= 0)
                    {
                        // 块的结束行就是 i
                        return cursorIdx <= i;
                    }
                }
            }

            if (i >= cursorIdx && sawOpen && depth > 0)
            {
                return true;
            }
        }

        return sawOpen && depth > 0;
    }

    private static void CollectSemanticNameHints(
        EraScriptFile ast,
        HashSet<string> funcNames,
        HashSet<string> constNames,
        HashSet<string> paramNames)
    {
        void WalkBlock(BlockStmt blk)
        {
            foreach (var st in blk.Statements)
            {
                switch (st)
                {
                    case VarDeclStmt { IsConst: true } v:
                        constNames.Add(v.Name);
                        break;
                    case IfStmt ifs:
                        if (ifs.ThenBranch is BlockStmt tb) WalkBlock(tb);
                        if (ifs.ElseBranch is BlockStmt eb) WalkBlock(eb);
                        break;
                    case WhileStmt ws:
                        WalkBlock(ws.Body);
                        break;
                    case ForOfStmt fof:
                        WalkBlock(fof.Body);
                        break;
                    case ForRangeStmt fr:
                        WalkBlock(fr.Body);
                        break;
                }
            }
        }

        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn:
                    funcNames.Add(fn.Name);
                    foreach (var p in fn.Parameters) paramNames.Add(p.Name);
                    WalkBlock(fn.Body);
                    break;
                case ClassDecl cls:
                    foreach (var cp in cls.PrimaryCtorParams) paramNames.Add(cp.Name);
                    foreach (var mm in cls.Members.OfType<ClassMethodMember>())
                    {
                        foreach (var p in mm.Parameters) paramNames.Add(p.Name);
                        WalkBlock(mm.Body);
                    }

                    break;
                case TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v }:
                    constNames.Add(v.Name);
                    break;
            }
        }
    }

    private static string BuildCallSnippet(string name, FunctionType fn)
    {
        var reqParams = fn.Parameters.Where(p => !p.Optional).ToArray();
        if (reqParams.Length == 0)
        {
            return fn.Parameters.Count == 0 ? $"{name}()" : $"{name}($0)";
        }

        var parts = reqParams.Select((p, idx) => $"${{{idx + 1}:{p.Name}}}");
        return $"{name}({string.Join(", ", parts)})";
    }

    private static int TypeToCompletionKind(EraType type) => type switch
    {
        FunctionType => LspCompletionItemKind.Function,
        ClassType => LspCompletionItemKind.Class,
        InterfaceType => LspCompletionItemKind.Interface,
        EnumType => LspCompletionItemKind.Enum,
        RecordType => LspCompletionItemKind.Struct,
        HostObjectType { IsCharacter: false } => LspCompletionItemKind.Module,
        _ => LspCompletionItemKind.Variable,
    };

    private static string FormatTypeRef(EraTypeRef tr) => tr switch
    {
        SimpleTypeRef s => s.Name,
        NullableTypeRef n => FormatTypeRef(n.Inner) + "?",
        ArrayTypeRef a => FormatTypeRef(a.Element) + "[]",
        GenericTypeRef g => $"{g.Name}<{string.Join(", ", g.TypeArguments.Select(FormatTypeRef))}>",
        FunctionTypeRef f => $"({string.Join(", ", f.ParameterTypes.Select(FormatTypeRef))}) => {FormatTypeRef(f.ReturnType)}",
        _ => "any",
    };

    private static string FormatErcEntityDoc(ErcEntityInfo info)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(info.DisplayName))
        {
            sb.Append($"**{info.DisplayName}** (`{info.Key}`)");
        }
        else
        {
            sb.Append($"`{info.Kind}(\"{info.Key}\")`");
        }

        if (!string.IsNullOrWhiteSpace(info.Description))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(info.Description);
        }

        if (info.TalentDefinition is { } td)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append($"形态: `{td.Kind}`");
            if (td.Kind == EraTalentKind.Graded && (td.Min.HasValue || td.Max.HasValue))
            {
                sb.Append($" (`{td.Min}..{td.Max}`)");
            }
            else if (td.Kind == EraTalentKind.Enum && td.AllowedValues is { Count: > 0 })
            {
                sb.Append($" (`{string.Join(" | ", td.AllowedValues)}`)");
            }
        }

        sb.AppendLine();
        sb.AppendLine();
        sb.Append($"*定义于 `{Path.GetFileName(info.FilePath)}:{info.Span.Line}`*");
        return sb.ToString();
    }

    private static LspMarkupContent? MakeDoc(string? markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? null : new LspMarkupContent("markdown", markdown);

    private static LspRange SpanToRange(SourceSpan span, string[] lines)
    {
        int line = Math.Clamp(span.Line - 1, 0, Math.Max(0, lines.Length - 1));
        int lineLen = lines.Length > 0 ? lines[line].Length : 0;
        int startCol = Math.Clamp(span.Column - 1, 0, lineLen);
        int endCol = Math.Clamp(startCol + Math.Max(1, span.Length), startCol, Math.Max(startCol, lineLen));
        return new LspRange(new LspPosition(line, startCol), new LspPosition(line, endCol));
    }

    private static string GetLine(string[] lines, int lineIdx) =>
        lineIdx >= 0 && lineIdx < lines.Length ? lines[lineIdx] : "";

    private static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
