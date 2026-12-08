using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Config;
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

        // .erc 结构指令与 build.ers 共享动词（实体块与字段动词全部由 [EraConfig] 源生成器单点真源提供）
        ["extends"] = "【.erc】继承同类型基类实体的全部字段与集合（如 `extends(\"base_staff\")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。",
        ["inherit"] = "【.erc】`extends(...)` 的等价别名，继承同类型基类实体。",
        ["set_default"] = "【.erc / build.ers】设置素質、标志或构建选项的默认值。",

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

    private static readonly Dictionary<string, FunctionType> ErcStructuralSignatures = new(StringComparer.Ordinal)
    {
        ["defaults"] = new FunctionType([("target_kind", EraType.String, true)], EraType.Void),
        ["defaults_end"] = new FunctionType([], EraType.Void),
        ["no_auto_defaults"] = new FunctionType([], EraType.Void),
        ["includes"] = new FunctionType([("path", EraType.String, false)], EraType.Void),
        ["extends"] = new FunctionType([("base_key", EraType.String, false)], EraType.Void),
        ["inherit"] = new FunctionType([("base_key", EraType.String, false)], EraType.Void),
    };

    private static readonly EraConfigVerbDescriptor[] DefaultErcScopeVerbs =
    [
        new("set_stamina", new FunctionType([("stamina", EraType.Int, false)], EraType.Void), "默认体力", "【.erc defaults】设置默认初始体力上限。", "set_stamina(${1:1000})"),
        new("set_energy", new FunctionType([("energy", EraType.Int, false)], EraType.Void), "默认精力", "【.erc defaults】设置默认初始精力上限。", "set_energy(${1:1000})"),
        new("add_talents", new FunctionType([("talents", EraType.String, false)], EraType.Void), "追加默认素質", "【.erc defaults】追加默认布尔素質。", "add_talents(${1:cheerful})"),
        new("set_talent", new FunctionType([("key", EraType.String, false), ("value", EraType.Any, false)], EraType.Void), "设置默认分级或枚举素質", "【.erc defaults】设置默认分级或枚举素質初始值。", "set_talent(${1:bravery}, ${2:1})"),
        new("set_schedule", new FunctionType([("schedule", EraType.Any, false)], EraType.Void), "默认日程安排", "【.erc defaults】设置默认日程地点安排。", "set_schedule({ morning: ${1:counter} })"),
        new("defaults_end", new FunctionType([], EraType.Void), "显式结束当前 defaults 作用域", "【.erc】显式闭合当前 `defaults(...)` 作用域块。", "defaults_end()"),
    ];

    private static bool TryResolveErcVerbInfo(
        AnalyzedDocument doc,
        int lineIdx,
        string verbName,
        out FunctionType signature,
        out string? documentation)
    {
        if (ErcStructuralSignatures.TryGetValue(verbName, out var structSig))
        {
            signature = structSig;
            documentation = BuiltInDocs.GetValueOrDefault(verbName);
            return true;
        }

        string canonicalName = doc.Catalog.CustomConfigKindAliases.TryGetValue(verbName, out var mappedKind)
            ? mappedKind
            : verbName;

        if (doc.Catalog.ConfigDesugarCatalog.TryGetDescriptor(canonicalName, out var kindDesc))
        {
            signature = new FunctionType([("key", EraType.String, kindDesc.KeyOptional)], EraType.Void);
            string tag = kindDesc.Kind == "mod" ? "mod.erc" : ".erc";
            documentation = $"【{tag}】{kindDesc.Description}";
            return true;
        }

        if (doc.Catalog.CustomConfigKinds.Contains(canonicalName))
        {
            signature = new FunctionType([("key", EraType.String, false)], EraType.Void);
            documentation = $"【.erc】宿主扩展配置块 `{canonicalName}`。";
            return true;
        }

        if (verbName.EndsWith("_end", StringComparison.Ordinal) && verbName.Length > 4)
        {
            string kindPrefix = verbName[..^4];
            if (doc.Catalog.ConfigDesugarCatalog.IsConfigKind(kindPrefix) ||
                doc.Catalog.CustomConfigKinds.Contains(kindPrefix))
            {
                signature = new FunctionType([], EraType.Void);
                documentation = $"【.erc】显式闭合当前 `{kindPrefix}(...)` 作用域块。";
                return true;
            }
        }

        string? activeKind = DetectActiveConfigBlockKind(doc.Lines, lineIdx, doc.Catalog);
        if (doc.Catalog.ConfigDesugarCatalog.TryGetVerbDescriptor(activeKind, verbName, out var verbDesc))
        {
            signature = verbDesc.Signature;
            documentation = verbDesc.Documentation;
            return true;
        }

        signature = null!;
        documentation = null;
        return false;
    }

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

    private static readonly (string Label, string Detail, string Snippet)[] ErcStructuralBlocks =
    [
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
