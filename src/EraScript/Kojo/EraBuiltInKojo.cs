using EraScript.Attributes;
using EraScript.Semantics;

namespace EraScript.Kojo;

/// <summary>共享的剧本事件标签。宿主钩子也可继承此类以获得参数提示与生成读取器。</summary>
public abstract class EraTaggedHook
{
    [EraKojoHookParam("TAGS", Detail = "事件标签，关闭任一标签时跳过整个段落",
        Documentation = "使用 TAGS: [\"纯爱\", \"日常\"] 或 TAGS: \"日常\"。关闭任一标签时跳过事件，不消耗 ONCE。",
        Snippet = "TAGS: [\"${1:日常}\"]")]
    public string[] Tags { get; set; } = [];
}

/// <summary>内置日常对话口上钩子特性模型（<c>@TALK(PRIORITY: 250, ONCE: true)</c> / <c>@Talk</c>）。</summary>
[EraKojoHook(
    "TALK",
    CanonicalName = "Talk",
    BuiltIn = true,
    Detail = "日常对话口上钩子特性",
    Documentation = "【.erk】日常对话口上钩子特性：`@TALK(PRIORITY: 250, ONCE: true)`。",
    SnippetWithoutAt = "TALK(PRIORITY: ${1:200}, ONCE: ${2:false})",
    ScriptDecoratorSnippet = "@Talk(priority: ${1:100}, once: ${2:false})")]
public sealed partial class EraTalkHook : EraTaggedHook
{
    [EraKojoHookParam(
        "PRIORITY",
        Detail = "口上优先级（整数）",
        Documentation = "【.erk 特性参数】口上触发优先级（数值越大越优先匹配）。",
        Snippet = "PRIORITY: ${1:200}")]
    public int Priority { get; set; }

    [EraKojoHookParam(
        "ONCE",
        Detail = "是否仅触发一次",
        Documentation = "【.erk 特性参数】是否仅触发一次（`true` / `false`）。",
        Snippet = "ONCE: ${1|true,false|}")]
    public bool Once { get; set; }
}

/// <summary>内置剧情事件口上钩子特性模型（<c>@EVENT(PRIORITY: 200)</c> / <c>@Event</c>）。</summary>
[EraKojoHook(
    "EVENT",
    CanonicalName = "Event",
    BuiltIn = true,
    Detail = "剧情事件口上钩子特性",
    Documentation = "【.erk】剧情事件口上钩子特性：`@EVENT(PRIORITY: 200)`。",
    SnippetWithoutAt = "EVENT(PRIORITY: ${1:200})",
    ScriptDecoratorSnippet = "@Event(priority: ${1:100})")]
public sealed partial class EraEventHook : EraTaggedHook
{
    [EraKojoHookParam("EVENT_ID", PositionalIndex = 0, Detail = "可选事件标识键")]
    public string? EventId { get; set; }

    [EraKojoHookParam(
        "PRIORITY",
        Detail = "口上优先级（整数）",
        Documentation = "【.erk 特性参数】口上触发优先级（数值越大越优先匹配）。",
        Snippet = "PRIORITY: ${1:200}")]
    public int Priority { get; set; }

    [EraKojoHookParam(
        "ONCE",
        Detail = "是否仅触发一次",
        Documentation = "【.erk 特性参数】是否仅触发一次（`true` / `false`）。",
        Snippet = "ONCE: ${1|true,false|}")]
    public bool Once { get; set; }
}

/// <summary>内置指令交互口上钩子特性模型（<c>@COMMAND("cmd")</c> / <c>@Command("cmd")</c>）。</summary>
[EraKojoHook(
    "COMMAND",
    CanonicalName = "Command",
    BuiltIn = true,
    Detail = "指令交互口上钩子特性",
    Documentation = "【.erk】指令交互口上钩子特性：`@COMMAND(\"cmd\")`。",
    SnippetWithoutAt = "COMMAND(\"${1:cmd}\")",
    ScriptDecoratorSnippet = "@Command(\"${1:cmd}\")")]
public sealed partial class EraCommandHook : EraTaggedHook
{
    [EraKojoHookParam("COMMAND_ID", PositionalIndex = 0, Detail = "绑定的交互指令 ID")]
    public string CommandId { get; set; } = "";

    [EraKojoHookParam(
        "PRIORITY",
        Detail = "口上优先级（整数）",
        Documentation = "【.erk 特性参数】口上触发优先级（数值越大越优先匹配）。",
        Snippet = "PRIORITY: ${1:200}")]
    public int Priority { get; set; }

    [EraKojoHookParam(
        "ONCE",
        Detail = "是否仅触发一次",
        Documentation = "【.erk 特性参数】是否仅触发一次（`true` / `false`）。",
        Snippet = "ONCE: ${1|true,false|}")]
    public bool Once { get; set; }
}

/// <summary>内置每日定时口上钩子特性模型（<c>@DAILY(PRIORITY: 100)</c> / <c>@Daily</c>）。</summary>
[EraKojoHook(
    "DAILY",
    CanonicalName = "Daily",
    BuiltIn = true,
    Detail = "每日事件口上钩子特性",
    Documentation = "【.erk】每日定时触发口上钩子特性：`@DAILY(PRIORITY: 100)`。",
    SnippetWithoutAt = "DAILY(PRIORITY: ${1:100})",
    ScriptDecoratorSnippet = "@Daily(priority: ${1:100})")]
public sealed partial class EraDailyHook : EraTaggedHook
{
    [EraKojoHookParam(
        "PRIORITY",
        Detail = "口上优先级（整数）",
        Documentation = "【.erk 特性参数】口上触发优先级（数值越大越优先匹配）。",
        Snippet = "PRIORITY: ${1:100}")]
    public int Priority { get; set; }

    [EraKojoHookParam(
        "ONCE",
        Detail = "是否仅触发一次",
        Documentation = "【.erk 特性参数】是否仅触发一次（`true` / `false`）。",
        Snippet = "ONCE: ${1|true,false|}")]
    public bool Once { get; set; }
}

/// <summary>内置显式 <c>@KOJO(...)</c> 特性参数模型（兼容行内或独立 <c>@KOJO(PRIORITY: ...)</c> 写法）。</summary>
[EraKojoHook(
    "KOJO",
    CanonicalName = "Kojo",
    BuiltIn = true,
    IncludeInKojoCompletions = false,
    IncludeInScriptDecorators = false,
    Detail = "显式口上钩子特性",
    Documentation = "【.erk】声明口上段落入口或显式 `@KOJO(...)` 钩子特性。")]
public sealed partial class EraKojoAttrHook : EraTaggedHook
{
    [EraKojoHookParam("PRIORITY", Detail = "口上优先级（整数）", Snippet = "PRIORITY: ${1:100}")]
    public int Priority { get; set; }

    [EraKojoHookParam("ONCE", Detail = "是否仅触发一次", Snippet = "ONCE: ${1|true,false|}")]
    public bool Once { get; set; }
}

/// <summary>
/// <c>.erk</c> 核心语言指令、元数据键、行内节奏标签与核心演出函数单点真源声明库。
/// </summary>
[EraKojoLibrary(BuiltIn = true, SchemaOnly = true)]
[EraKojoControlDirective(
    "KOJO",
    EraKojoDirectiveKind.SectionHeader,
    IsTopLevel = true,
    Detail = "声明口上段落入口",
    Documentation = "【.erk】声明演出段落 `@KOJO section_name`。写完最后一句即可，段落自然结束时返回 `true`。",
    SnippetWithoutAt = "KOJO ${1:section_name}\n    $0")]
[EraKojoControlDirective(
    "TEXT",
    EraKojoDirectiveKind.TextBlock,
    IsTopLevel = true,
    Detail = "声明具名静态台词",
    Documentation = "【.erk】单行写 `@TEXT key: 正文`，多行在 `@TEXT key` 下缩进。单独的 `@TEXT` 下可成组写 `键: 正文`。台词用 `{#key}` 引用本文件文案。",
    SnippetWithoutAt = "TEXT ${1:greeting}\n    ${2:欢迎回来。}")]
[EraKojoControlDirective(
    "FRAGMENT",
    EraKojoDirectiveKind.Fragment,
    IsTopLevel = true,
    Detail = "声明复用的演出片段",
    Documentation = "【.erk】用 `@CALL welcome` 调用带台词或演出命令的片段。片段可带参数，不能挂钩子。",
    SnippetWithoutAt = "FRAGMENT ${1:welcome}\n    $0")]
[EraKojoControlDirective(
    "PRESET",
    EraKojoDirectiveKind.Preset,
    IsTopLevel = true,
    Detail = "声明可组合的参数化演出预设",
    Documentation = "`@PRESET focus(actor: string)` 内可写行内演出命令，或用 `@CALL` 组合其他预设。只传形参或字面量，禁止递归。跨文件用 `@IMPORT`。",
    SnippetWithoutAt = "PRESET ${1:focus}(actor: string)\n    @MOVE {actor} ${2:left}")]
[EraKojoControlDirective(
    "FILE_TAGS",
    EraKojoDirectiveKind.FileTags,
    IsTopLevel = true,
    Detail = "声明整个文件共用的内容标签",
    Documentation = "`@FILE_TAGS(\"NTR\")` 写在文件首个非注释行。剧本会检查开场和所有段落。脚本模块在加载前检查，关闭时跳过导入和初始化。`@TAGS` 可以追加条件。",
    SnippetWithoutAt = "FILE_TAGS(\"${1:日常}\")")]
[EraKojoControlDirective(
    "TAGS",
    EraKojoDirectiveKind.EventTags,
    IsTopLevel = true,
    Detail = "为下一个剧本段落或脚本函数声明内容标签",
    Documentation = "`@TAGS(\"纯爱\", \"NTL\", \"后宫\")` 放在 `@KOJO` 或脚本函数上方。所有标签都开启时才进入正文。被过滤的调用返回 false。",
    SnippetWithoutAt = "TAGS(\"${1:纯爱}\")")]
[EraKojoControlDirective(
    "STATE",
    EraKojoDirectiveKind.StoryState,
    IsTopLevel = true,
    HasScriptTail = true,
    Detail = "声明跨章节共享的剧本状态",
    Documentation = "`@STATE visits = 0` 在文件开头声明。首次载入时初始化，其他章节重复声明同名同初值即可共享。",
    SnippetWithoutAt = "STATE ${1:visits} = ${2:0}")]
[EraKojoControlDirective(
    "LET",
    EraKojoDirectiveKind.LocalDeclaration,
    HasScriptTail = true,
    Detail = "声明当前剧本块的局部变量",
    Documentation = "`@LET cups = 1` 在当前缩进块内声明变量。正文写 `{cups}`，条件直接写变量名。",
    SnippetWithoutAt = "LET ${1:cups} = ${2:1}")]
[EraKojoControlDirective(
    "SET",
    EraKojoDirectiveKind.LocalAssignment,
    HasScriptTail = true,
    Detail = "修改可见的剧本变量或跨章节状态",
    Documentation = "`@SET cups = cups + 1` 修改可见的 `@LET` 变量或 `@STATE` 状态。宿主状态由 `@DO` 修改。",
    SnippetWithoutAt = "SET ${1:cups} = ${2:cups + 1}")]
[EraKojoControlDirective(
    "LABEL",
    EraKojoDirectiveKind.Label,
    Detail = "在当前段落内标记跳转位置",
    Documentation = "【.erk】在段落的第一层写 `@LABEL end`。`@JUMP #end` 从此处继续，不进入其他段落。",
    SnippetWithoutAt = "LABEL ${1:end}")]
[EraKojoControlDirective(
    "ALIAS",
    EraKojoDirectiveKind.SpeakerAlias,
    IsTopLevel = true,
    Detail = "声明文件内的发言人别名",
    Documentation = "【.erk】`@ALIAS 店长 = aria.smile` 允许用 `店长:` 继承 smile，也可以省略默认表情。别名只用于发言位置，合说时也适用。",
    SnippetWithoutAt = "ALIAS ${1:店长} = ${2:aria}")]
[EraKojoControlDirective(
    "IMPORT",
    EraKojoDirectiveKind.TopLevelImport,
    IsTopLevel = true,
    Detail = "导入脚本符号、剧本片段和演出预设",
    Documentation = "`@IMPORT { welcome } FROM \"./stage.erk\"` 显式导入片段或预设。也可从 `.ers` 模块导入导出的脚本符号。",
    SnippetWithoutAt = "IMPORT { ${1:Symbol} } FROM \"${2:../../scripts/models.ers}\"")]
[EraKojoControlDirective(
    "IF",
    EraKojoDirectiveKind.ConditionIf,
    HasScriptTail = true,
    Detail = "口上条件分支",
    Documentation = "【.erk】口上条件分支：`@IF aria.talents.barista_ace`。",
    SnippetWithoutAt = "IF ${1:aria.favor >= 30}\n    $0")]
[EraKojoControlDirective(
    "ELSEIF",
    EraKojoDirectiveKind.ConditionElseIf,
    Aliases = ["ELSE IF"],
    HasScriptTail = true,
    Detail = "口上否则如果分支",
    Documentation = "【.erk】口上否则如果分支：`@ELSEIF aria.favor >= 30`。",
    SnippetWithoutAt = "ELSEIF ${1:cond}\n    $0")]
[EraKojoControlDirective(
    "ELSE",
    EraKojoDirectiveKind.ConditionElse,
    Detail = "口上否则分支",
    Documentation = "【.erk】口上否则分支：`@ELSE`。",
    SnippetWithoutAt = "ELSE\n    $0")]
[EraKojoControlDirective(
    "MATCH",
    EraKojoDirectiveKind.MatchBlock,
    HasScriptTail = true,
    Detail = "口上模式匹配多分支分发（支持 #complete）",
    Documentation = "【.erk】口上模式匹配多分支分发（支持 `@MATCH #complete expr` 穷尽检查）。",
    SnippetWithoutAt = "MATCH ${1:world.slot}\n    @CASE ${2:\"morning\"}\n        $0")]
[EraKojoControlDirective(
    "CASE",
    EraKojoDirectiveKind.CaseBranch,
    HasScriptTail = true,
    Detail = "@MATCH 或 @RANDOM 分支条目",
    Documentation = "【.erk】`@MATCH` 模式匹配分支（`@CASE \"morning\" [WHEN: ...]`）或 `@RANDOM` 随机池条目（`@CASE [WEIGHT: 3, WHEN: ...]`）。",
    SnippetWithoutAt = "CASE ${1:_}\n    $0")]
[EraKojoControlDirective(
    "RANDOM",
    EraKojoDirectiveKind.RandomBlock,
    Detail = "随机 / 加权 / 带条件口上台词池",
    Documentation = "【.erk】直接缩进多行台词，每次等概率选一句。需要分支时用 `@CASE [WEIGHT: n, WHEN: cond]`，每项条件和有效权重只计算一次。",
    SnippetWithoutAt = "RANDOM\n    @CASE [WEIGHT: ${1:1}]\n        $0")]
[EraKojoControlDirective(
    "WHILE",
    EraKojoDirectiveKind.WhileLoop,
    HasScriptTail = true,
    Detail = "口上循环块（如反复交互菜单）",
    Documentation = "【.erk】口上条件循环块：`@WHILE cond`，可配合 `@BREAK` 与 `@CONTINUE`。",
    SnippetWithoutAt = "WHILE ${1:cond}\n    $0")]
[EraKojoControlDirective(
    "BREAK",
    EraKojoDirectiveKind.BreakLoop,
    Detail = "跳出当前 @WHILE 循环",
    Documentation = "【.erk】立即跳出当前 `@WHILE` 口上循环。",
    SnippetWithoutAt = "BREAK")]
[EraKojoControlDirective(
    "CONTINUE",
    EraKojoDirectiveKind.ContinueLoop,
    Detail = "继续下一次 @WHILE 循环迭代",
    Documentation = "【.erk】跳至当前 `@WHILE` 口上循环的下一轮迭代。",
    SnippetWithoutAt = "CONTINUE")]
[EraKojoControlDirective(
    "CALL",
    EraKojoDirectiveKind.SectionCall,
    HasScriptTail = true,
    Detail = "调用同文件或导入的口上段落",
    Documentation = "【.erk】可调用写在后面的同文件段落或 `@IMPORT` 导入的函数。调用结束后从下一行继续。",
    SnippetWithoutAt = "CALL ${1:section_name}")]
[EraKojoControlDirective(
    "JUMP",
    EraKojoDirectiveKind.SectionJump,
    HasScriptTail = true,
    Detail = "跳转到目标口上段落并返回",
    Documentation = "【.erk】尾调用跳转到目标口上段落并直接返回其结果（等价于 `return target()`）。",
    SnippetWithoutAt = "JUMP ${1:section_name}")]
[EraKojoControlDirective(
    "CHOICE",
    EraKojoDirectiveKind.ChoiceItem,
    Detail = "玩家交互选项（支持 [WHEN/LOCK/REASON] 与 ${expr}）",
    Documentation = "【.erk】`WHEN` 为假时隐藏，`LOCK` 为真时锁定。宿主 `ask` 返回可选 ID 时进入对应分支，无可选项时直接继续。",
    SnippetWithoutAt = "CHOICE \"${1:id}\" ${2:选项文本}\n    $0")]
[EraKojoControlDirective(
    "DO",
    EraKojoDirectiveKind.DoAction,
    HasScriptTail = true,
    Detail = "执行单行或多行 EraScript 动作语句",
    Documentation = "【.erk】在口上中执行单行 EraScript 语句（`@DO aria.favor += 8`）或多行代码块（`@DO { ... }`）。",
    SnippetWithoutAt = "DO ${1:aria.favor += 5}")]
[EraKojoControlDirective(
    "RETURN",
    EraKojoDirectiveKind.ReturnAction,
    HasScriptTail = true,
    Detail = "提前结束当前段落",
    Documentation = "【.erk】段末可省略。`@RETURN` 提前结束并返回 `true`。`@RETURN false` 允许后续钩子继续，显式结果按原值返回。",
    SnippetWithoutAt = "RETURN")]
[EraKojoMetaKey(
    "WHEN",
    "when",
    Targets = EraKojoMetaTarget.Choice | EraKojoMetaTarget.MatchCase | EraKojoMetaTarget.RandomCase,
    ValueIsExpression = true,
    IncludeInChoiceCompletions = true,
    Detail = "仅当条件为真时显示选项",
    Documentation = "【.erk @CHOICE / @CASE】仅当条件表达式为真时才显示该选项或启用该分支。",
    Snippet = "WHEN: ${1:cond}")]
[EraKojoMetaKey(
    "IF",
    "when",
    Targets = EraKojoMetaTarget.Choice | EraKojoMetaTarget.RandomCase,
    ValueIsExpression = true,
    IncludeInChoiceCompletions = false,
    Detail = "WHEN 的兼容条件别名",
    Documentation = "【.erk @CHOICE / @CASE】`WHEN` 的等价条件键别名。",
    Snippet = "IF: ${1:cond}")]
[EraKojoMetaKey(
    "LOCK",
    "lock",
    Targets = EraKojoMetaTarget.Choice,
    ValueIsExpression = true,
    IncludeInChoiceCompletions = true,
    Detail = "条件为真时灰显锁定选项",
    Documentation = "【.erk @CHOICE】当条件表达式为真时灰显锁定该选项（可配合 `REASON` 显示锁定提示）。",
    Snippet = "LOCK: ${1:cond}, REASON: \"${2:锁定原因}\"")]
[EraKojoMetaKey(
    "REASON",
    "reason",
    Targets = EraKojoMetaTarget.Choice,
    ValueIsExpression = false,
    InterpolateStringValue = true,
    IncludeInChoiceCompletions = true,
    Detail = "选项锁定提示文案",
    Documentation = "【.erk @CHOICE】选项被 `LOCK` 锁定时显示给玩家的提示文案（支持 `${expr}` 动态插值）。",
    Snippet = "REASON: \"${1:说明}\"")]
[EraKojoMetaKey(
    "ID",
    "id",
    Targets = EraKojoMetaTarget.Choice | EraKojoMetaTarget.Dialogue,
    DialogueValue = EraKojoLiteralKind.Identifier,
    ValueIsExpression = false,
    IncludeInChoiceCompletions = false,
    Detail = "选项或台词的稳定 ID",
    Documentation = "选项使用自己的 ID。台词 ID 在文件内唯一，改写正文时保留同一翻译键，可用作默认配音键。",
    Snippet = "ID: \"${1:line_id}\"")]
[EraKojoMetaKey(
    "TAGS",
    "tags",
    Targets = EraKojoMetaTarget.RandomCase | EraKojoMetaTarget.Choice,
    ValueIsExpression = false,
    IncludeInChoiceCompletions = true,
    Detail = "随机分支或菜单选项的标签",
    Documentation = "任一标签关闭时，隐藏选项或排除随机候选，跳过条件、权重和正文。",
    Snippet = "TAGS: [\"${1:日常}\"]")]
[EraKojoMetaKey(
    "WEIGHT",
    "weight",
    Targets = EraKojoMetaTarget.RandomCase,
    ValueIsExpression = true,
    IncludeInChoiceCompletions = false,
    Detail = "@RANDOM 分支抽取权重",
    Documentation = "【.erk @RANDOM @CASE】该随机台词分支的抽取权重表达式（默认为 `1`）。",
    Snippet = "WEIGHT: ${1:1}")]
[EraKojoPacingTag("[-]", "-", Effect = EraKojoPacingEffect.Confirm, InsertText = "-]", Detail = "等待确认后继续本句", Documentation = "与 `[PAUSE]` 相同。固定时长停顿使用 `[WAIT 0.25]`。")]
[EraKojoPacingTag("[>]", ">", Effect = EraKojoPacingEffect.AutoAdvance, InsertText = ">]", Detail = "句尾自动继续", Documentation = "放在正文末尾，省略默认句尾确认。保留句中的显式等待。")]
[EraKojoPacingTag("[wait]", "wait", Effect = EraKojoPacingEffect.Confirm, InsertText = "wait]", Detail = "等待输入继续", Documentation = "暂停当前台词流并等待输入。")]
[EraKojoPacingTag("[clear]", "clear", Effect = EraKojoPacingEffect.Clear, InsertText = "clear]", Detail = "清空对话框", Documentation = "清空当前对话框历史文本。")]
[EraKojoPacingTag("[br]", "br", Effect = EraKojoPacingEffect.LineBreak, InsertText = "br]", Detail = "强制换行", Documentation = "在当前对话框内插入强制换行。")]
[EraKojoPacingTag("[shake]", "shake", InsertText = "shake]", Detail = "抖动演出特效", Documentation = "触发对话框或立绘抖动特效。")]
[EraKojoPacingTag("[flash]", "flash", InsertText = "flash]", Detail = "闪白演出特效", Documentation = "触发屏幕闪白演出特效。")]
[EraKojoPacingTag("[color=...]", "color=[^\\]]+", InsertText = "color=${1:#60a5fa}]", IsSnippet = true, IncludeInCompletions = false, Detail = "行内文本着色标签", Documentation = "切换后续行内文本颜色。")]
public static partial class EraBuiltInKojoLibrary
{
    [EraKojoCommand(
        ExposeDirective = false,
        Localized = true,
        Detail = "输出旁白文本",
        Documentation = "输出旁白文本（自动纳入本地化词条提取）。")]
    public static void Nar(string text, object? opts = null) { }

    [EraKojoCommand(
        ExposeDirective = false,
        Detail = "以指定角色与表情输出台词",
        Documentation = "以指定角色与表情输出台词。")]
    public static void Say(object speaker, string? text = null, object? opts = null) { }

    [EraKojoCommand(
        ExposeDirective = false,
        Detail = "弹出交互选项列表并返回选中 ID",
        Documentation = "弹出交互选项列表并返回玩家选中的选项 ID。")]
    public static string Ask(object choices) => "";

    [EraKojoCommand(
        "TRANS",
        StageEffect = EraKojoStageEffect.Transition,
        Detail = "执行舞台场景转场",
        Documentation = "执行舞台转场（支持 `.erk` 直接写 `@TRANS \"fade\", { time: 1.2, bg: \"...\" }` 或调用 `trans(...)`）。",
        SnippetWithoutAt = "TRANS \"${1:fade}\", { time: ${2:1.2}, bg: \"${3:bg_key}\" }")]
    public static void Trans(string kind, object? opts = null) { }

    [EraKojoCommand(
        "TOAST",
        Localized = true,
        Detail = "弹出轻量提示条（自动本地化提取）",
        Documentation = "弹出轻量提示条（支持 `.erk` 直接写 `@TOAST \"提示\"` 或调用 `toast(...)`，自动纳入本地化提取）。",
        SnippetWithoutAt = "TOAST \"${1:提示文案}\"")]
    public static void Toast(string text, object? opts = null) { }

    [EraKojoCommand(
        ExposeDirective = false,
        Detail = "向宿主输出调试日志",
        Documentation = "向宿主输出调试日志。")]
    public static void DebugLog(object msg) { }
}

/// <summary>
/// 通用舞台视听演出命令标准集（<c>bgm</c> / <c>sfx</c> / <c>se</c> / <c>bg</c> / <c>camera_zoom</c> 及对应 <c>@BGM</c> / <c>@BG</c> 等口上指令语法糖）。
/// </summary>
[EraKojoLibrary(BuiltIn = true, SchemaOnly = true)]
public static partial class EraCommonStageCommands
{
    [EraKojoCommand(
        "BGM",
        StageEffect = EraKojoStageEffect.Bgm,
        Detail = "切换或播放背景音乐（BGM）",
        Documentation = "切换或播放背景音乐（支持 `.erk` 直接写 `@BGM \"track_id\"` 或调用 `bgm(\"track_id\")`）。",
        SnippetWithoutAt = "BGM \"${1:track_id}\"")]
    public static void Bgm(string track, object? opts = null) { }

    [EraKojoCommand(
        "SFX",
        Detail = "播放音效（SFX）",
        Documentation = "播放音效（支持 `.erk` 直接写 `@SFX \"sound_id\"` 或调用 `sfx(\"sound_id\")`）。",
        SnippetWithoutAt = "SFX \"${1:sound_id}\"")]
    public static void Sfx(string sound) { }

    [EraKojoCommand(
        "SE",
        Detail = "播放音效（SE）",
        Documentation = "播放音效（支持 `.erk` 直接写 `@SE \"clip_id\"` 或调用 `se(\"clip_id\")`）。",
        SnippetWithoutAt = "SE \"${1:clip_id}\"")]
    public static void Se(string clip, object? opts = null) { }

    [EraKojoCommand(
        "BG",
        StageEffect = EraKojoStageEffect.Background,
        Detail = "切换背景立绘/场景图",
        Documentation = "切换背景立绘/场景图（支持 `.erk` 直接写 `@BG \"image_id\"` 或调用 `bg(\"image_id\")`）。",
        SnippetWithoutAt = "BG \"${1:image_id}\"")]
    public static void Bg(string image, object? opts = null) { }

    [EraKojoCommand(
        "CAMERA_ZOOM",
        StageEffect = EraKojoStageEffect.CameraZoom,
        Detail = "调整舞台镜头缩放倍率",
        Documentation = "调整舞台镜头缩放倍率（支持 `.erk` 直接写 `@CAMERA_ZOOM 1.15` 或调用 `camera_zoom(1.15)`）。",
        SnippetWithoutAt = "CAMERA_ZOOM ${1:1.15}")]
    public static void CameraZoom(double scale, double? duration = null) { }
}

/// <summary>
/// 内置 <c>.erk</c> 口上语言规格单点真源聚合入口（供 <c>ErkKojoParser</c>、<c>HostTypeCatalog</c>、<c>ErkVisualCodec</c>、<c>EraFormatter</c>、<c>EraGrammarSpec</c> 与 <c>EraLspFeatures</c> 共享）。
/// </summary>
public static class EraBuiltInKojo
{
    public static IReadOnlyList<EraKojoHookDescriptor> AllHooks { get; } = Config.EraBuiltInRegistry.AllHooks;
    public static IReadOnlyList<EraKojoLibraryDescriptor> AllLibraries { get; } = Config.EraBuiltInRegistry.AllLibraries;

    public static EraKojoCatalog CreateDefaultCatalog() =>
        new(AllLibraries, AllHooks);

    public static EraKojoCatalog DefaultCatalog { get; } = CreateDefaultCatalog();

    /// <summary>将默认内置口上钩子与核心演出函数注入 <see cref="HostTypeCatalog"/>（零手写重复签名）。</summary>
    public static void RegisterDefaultsToCatalog(HostTypeCatalog catalog)
    {
        foreach (var library in AllLibraries)
        {
            // 通用舞台命令仅提供编辑器元数据，函数由宿主按需安装。
            if (ReferenceEquals(library, EraCommonStageCommands.KojoDescriptor)) catalog.KojoCatalog.RegisterLibrary(library);
            else catalog.RegisterKojoLibrary(library);
        }
        foreach (var hook in AllHooks)
        {
            catalog.RegisterKojoHook(hook);
        }
    }

    /// <summary>按需补齐通用舞台全局函数签名（若宿主未自定义同名全局函数）。</summary>
    public static void RegisterCommonStageGlobalsIfMissing(HostTypeCatalog catalog)
    {
        catalog.RegisterKojoLibrary(EraCommonStageCommands.KojoDescriptor, overwriteExistingGlobals: false);
    }
}
