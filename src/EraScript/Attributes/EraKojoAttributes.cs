namespace EraScript.Attributes;

/// <summary>
/// <c>.erk</c> 口上内置结构与控制流指令分类（由 <c>EraKojoGenerator</c> 单点真源驱动解析器、可视化编解码器、格式化器、三端语法高亮与 LSP）。
/// </summary>
public enum EraKojoDirectiveKind
{
    SectionHeader = 0,
    TopLevelImport = 1,
    ConditionIf = 2,
    ConditionElseIf = 3,
    ConditionElse = 4,
    MatchBlock = 5,
    CaseBranch = 6,
    RandomBlock = 7,
    WhileLoop = 8,
    BreakLoop = 9,
    ContinueLoop = 10,
    SectionCall = 11,
    SectionJump = 12,
    ChoiceItem = 13,
    DoAction = 14,
    ReturnAction = 15,
    TextBlock = 16,
    SpeakerAlias = 17,
    Fragment = 18,
    Label = 19,
    LocalDeclaration = 20,
    LocalAssignment = 21,
    Preset = 22,
    StoryState = 23,
    EventTags = 24,
    FileTags = 25,
}

/// <summary>
/// <c>.erk</c> 方括号元数据键（如 <c>[WHEN: ...]</c> / <c>[WEIGHT: 3]</c>）适用的指令上下文。
/// </summary>
[Flags]
public enum EraKojoMetaTarget
{
    None = 0,
    Choice = 1,
    MatchCase = 2,
    RandomCase = 4,
    Dialogue = 8,
}

/// <summary>
/// <c>.erk</c> 舞台演出命令对可视化舞台预览快照（<c>ErkStageSnapshot</c>）的状态投影语义。
/// </summary>
public enum EraKojoStageEffect
{
    None = 0,
    Transition = 1,
    Background = 2,
    Bgm = 3,
    CameraZoom = 4,
    ShowCharacter,
    HideCharacter,
    HideAll,
    Title,
    Caption,
    ClearDialogue,
    Voice,
    StopVoice,
    StopBgm,
    ChangeScene,
    AnimateCharacter,
    Wait,
    Pause,
    FrameCamera,
    MoveCharacter,
    ChangeExpression,
    ChangeAppearance,
}

/// <summary>连续对白行末的参数只允许字面量，不求值脚本。</summary>
public enum EraKojoLiteralKind { Text, Identifier, PositiveNumber, Boolean }

/// <summary>可选的逐段播放效果。Host 标签交给宿主处理。</summary>
public enum EraKojoPacingEffect { Host, Beat, Confirm, LineBreak, Delay, Clear, AutoAdvance }

/// <summary>无括号时的剧本写法。显式调用仍按 EraScript 表达式解析。</summary>
public enum EraKojoArgumentStyle
{
    Script,
    Text,
    Names,
}

/// <summary>
/// 将 <c>partial class</c> / <c>partial record</c> 声明为单点真源的 <c>.erk</c> 口上钩子特性模型（例如 <c>@TALK</c> → <c>Talk</c> 或宿主自定义 <c>@DUEL_TURN</c> → <c>DuelTurn</c>）。
/// <para>
/// <c>EraKojoGenerator</c> 会自动生成：
/// <list type="bullet">
///   <item><description><c>HookDescriptor</c>（含 <c>.erk</c> 大写指令名、规范特性名、多语种别名、默认上下文类型、参数映射与 LSP 悬停/补全代码片段）；</description></item>
///   <item><description><c>RegisterToCatalog(HostTypeCatalog)</c>（一键同步解析器、类型检查器、格式化器与 LSP）；</description></item>
///   <item><description><c>FromAttribute(EraAttribute)</c>（零反射将 AST 特性节点反序列化为强类型 C# 对象）。</description></item>
/// </list>
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraKojoHookAttribute(string? directiveName = null) : Attribute
{
    /// <summary><c>.erk</c> 中的大写钩子指令名（不含 <c>@</c>，如 <c>"TALK"</c> / <c>"DUEL_TURN"</c>；留空时自动由规范名转为 <c>UPPER_SNAKE_CASE</c>）。</summary>
    public string? DirectiveName { get; } = directiveName;

    /// <summary>编译期与 <c>.ers</c> / <c>EraHookRegistry</c> 使用的规范钩子名（如 <c>"Talk"</c> / <c>"DuelTurn"</c>；留空时自动去除 <c>Era</c> 前缀与 <c>Hook</c> 后缀）。</summary>
    public string? CanonicalName { get; init; }

    /// <summary>是否为 EraScript 语言内置口上钩子。</summary>
    public bool BuiltIn { get; init; }

    /// <summary>可选绑定的默认上下文参数类型名（当 <c>@KOJO</c> 未显式写参数时自动注入 <c>ctx: DefaultContextTypeName</c>）。</summary>
    public string? DefaultContextTypeName { get; init; }

    /// <summary>可选多语种或简写别名（如 <c>["决斗回合"]</c>，在 <c>.erk</c> 中自动归一化为 <see cref="CanonicalName"/>）。</summary>
    public string[]? Aliases { get; init; }

    /// <summary>是否出现在 <c>.erk</c> 的 <c>@</c> 指令补全列表中（默认 <c>true</c>）。</summary>
    public bool IncludeInKojoCompletions { get; init; } = true;

    /// <summary>是否同时出现在 <c>.ers</c> 的 <c>@Decorator</c> 补全列表中（默认 <c>true</c>）。</summary>
    public bool IncludeInScriptDecorators { get; init; } = true;

    /// <summary>LSP 补全项简短说明。</summary>
    public string? Detail { get; init; }

    /// <summary>LSP 悬停与补全详细 Markdown 文档。</summary>
    public string? Documentation { get; init; }

    /// <summary><c>.erk</c> 补全代码片段（不含前导 <c>@</c>，如 <c>"TALK(PRIORITY: ${1:200}, ONCE: ${2:false})"</c>）。</summary>
    public string? SnippetWithoutAt { get; init; }

    /// <summary><c>.ers</c> 装饰器补全代码片段（含前导 <c>@</c>，如 <c>"@Talk(priority: ${1:100}, once: ${2:false})"</c>）。</summary>
    public string? ScriptDecoratorSnippet { get; init; }
}

/// <summary>
/// 配置 <c>[EraKojoHook]</c> 模型中属性与口上特性参数（位置参数或大写命名参数如 <c>PRIORITY: 200</c>）的映射元数据。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class EraKojoHookParamAttribute(string? directiveKey = null) : Attribute
{
    /// <summary><c>.erk</c> 中的大写参数键（如 <c>"PRIORITY"</c>；留空时自动由属性名转为 <c>UPPER_SNAKE_CASE</c>）。</summary>
    public string? DirectiveKey { get; } = directiveKey;

    /// <summary>编译后归一化到 Lua / <c>EraHookEntry.NamedArgs</c> 的规范参数键（如 <c>"priority"</c>；留空时自动转为 <c>snake_case</c>）。</summary>
    public string? CanonicalKey { get; init; }

    /// <summary>若 <c>&gt;= 0</c>，支持从对应 0-based 位置参数读取（例如 <c>@COMMAND("brew")</c> 的第 0 个参数）。</summary>
    public int PositionalIndex { get; init; } = -1;

    /// <summary>LSP 参数补全简短说明。</summary>
    public string? Detail { get; init; }

    /// <summary>LSP 参数悬停/补全文档。</summary>
    public string? Documentation { get; init; }

    /// <summary>LSP 参数补全代码片段（如 <c>"PRIORITY: ${1:200}"</c>）。</summary>
    public string? Snippet { get; init; }
}

/// <summary>
/// 将 <c>partial class</c> 声明为 <c>.erk</c> 口上指令与演出命令库：
/// 由 <c>EraKojoGenerator</c> 自动生成 <c>KojoDescriptor</c>、<c>RegisterToCatalog(HostTypeCatalog)</c>，
/// 以及（当 <see cref="SchemaOnly"/> 为 <c>false</c> 时）零反射跨后端绑定 <c>InstallToLua</c> / <c>InstallToBackend</c>。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraKojoLibraryAttribute : Attribute
{
    /// <summary>是否为 EraScript 内置核心口上指令库。</summary>
    public bool BuiltIn { get; init; }

    /// <summary>若为 <c>true</c>，仅生成编译器/去糖/LSP 描述符与 <c>RegisterToCatalog</c>，不生成 VM 函数安装代码。</summary>
    public bool SchemaOnly { get; init; }
}

/// <summary>
/// 在 <c>[EraKojoLibrary]</c> 类的方法上声明舞台/口上命令：
/// 自动同步全局函数签名、可选本地化词条提取（<see cref="Localized"/>），以及可选的 <c>.erk</c> <c>@DIRECTIVE args...</c> 去糖规则！
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class EraKojoCommandAttribute(string? directiveName = null) : Attribute
{
    /// <summary><c>.erk</c> 中的大写去糖指令名（不含 <c>@</c>，如 <c>"BGM"</c> / <c>"CUTIN"</c>；留空时自动转为 <c>UPPER_SNAKE_CASE</c>）。</summary>
    public string? DirectiveName { get; } = directiveName;

    /// <summary>脚本侧全局函数名（如 <c>"bgm"</c> / <c>"cutin"</c>；留空时自动由方法名去 <c>Async</c> 后转为 <c>snake_case</c>）。</summary>
    public string? FunctionName { get; init; }

    /// <summary>是否在 <c>.erk</c> 中暴露 <c>@DIRECTIVE ...</c> 语法糖指令（自动去糖为对 <see cref="FunctionName"/> 的调用；默认 <c>true</c>）。</summary>
    public bool ExposeDirective { get; init; } = true;

    /// <summary>是否在 <c>RegisterToCatalog</c> 时将该函数注册到 <c>HostTypeCatalog.Globals</c>（默认 <c>true</c>）。</summary>
    public bool RegisterGlobal { get; init; } = true;

    /// <summary>是否将其字符串参数自动纳入 <c>ParaTranzExtractor</c> 本地化提取与 <c>{placeholder}</c> 校验。</summary>
    public bool Localized { get; init; }

    /// <summary>对可视化舞台预览快照（<c>ErkStageSnapshot</c>）的演出投影类型。</summary>
    public EraKojoStageEffect StageEffect { get; init; } = EraKojoStageEffect.None;

    /// <summary>Text 保留整行原文，Names 按空白分隔名称，Script 沿用表达式参数。</summary>
    public EraKojoArgumentStyle ArgumentStyle { get; init; }

    /// <summary>允许将字面量命令作为行内演出数据交给播放器，不执行脚本。</summary>
    public bool AllowInline { get; init; }

    /// <summary>可选多语种或简写指令别名（不含 <c>@</c>，如 <c>["特写"]</c> → <c>@特写 "..."</c>）。</summary>
    public string[]? Aliases { get; init; }

    /// <summary>LSP 补全项简短说明。</summary>
    public string? Detail { get; init; }

    /// <summary>LSP 悬停与补全详细 Markdown 文档。</summary>
    public string? Documentation { get; init; }

    /// <summary><c>.erk</c> <c>@</c> 补全代码片段（不含前导 <c>@</c>）。</summary>
    public string? SnippetWithoutAt { get; init; }
}

/// <summary>
/// 在 <c>[EraKojoLibrary]</c> 类上声明 <c>.erk</c> 结构/控制流指令单点真源元数据。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class EraKojoControlDirectiveAttribute(string name, EraKojoDirectiveKind kind) : Attribute
{
    public string Name { get; } = name;
    public EraKojoDirectiveKind Kind { get; } = kind;
    public string[]? Aliases { get; init; }
    public bool IsTopLevel { get; init; }
    public bool HasScriptTail { get; init; }
    public string? Detail { get; init; }
    public string? Documentation { get; init; }
    public string? SnippetWithoutAt { get; init; }
}

/// <summary>
/// 在 <c>[EraKojoLibrary]</c> 类上声明 <c>.erk</c> <c>@CHOICE</c> / <c>@CASE</c> 方括号元数据键（如 <c>WHEN</c>、<c>LOCK</c>、<c>REASON</c>、<c>WEIGHT</c> 或宿主自定义 <c>COST</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class EraKojoMetaKeyAttribute(string name, string canonicalKey) : Attribute
{
    public string Name { get; } = name;
    public string CanonicalKey { get; } = canonicalKey;
    public EraKojoMetaTarget Targets { get; init; } = EraKojoMetaTarget.Choice;
    public EraKojoLiteralKind DialogueValue { get; init; }
    public bool ValueIsExpression { get; init; } = true;
    public bool InterpolateStringValue { get; init; }
    public bool IncludeInChoiceCompletions { get; init; } = true;
    public string? Detail { get; init; }
    public string? Documentation { get; init; }
    public string? Snippet { get; init; }
}

/// <summary>
/// 在 <c>[EraKojoLibrary]</c> 类上声明 <c>.erk</c> 对话行内节奏与演出控制标签（如 <c>[-]</c>、<c>[&gt;]</c>、<c>[wait]</c>、<c>[shake]</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class EraKojoPacingTagAttribute(string label, string regexPattern) : Attribute
{
    public string Label { get; } = label;
    public string RegexPattern { get; } = regexPattern;
    public EraKojoPacingEffect Effect { get; init; }
    public string? InsertText { get; init; }
    public bool IsSnippet { get; init; }
    public bool IncludeInCompletions { get; init; } = true;
    public string? Detail { get; init; }
    public string? Documentation { get; init; }
}
