using EraScript.Diagnostics;

namespace EraScript.Ast;

/// <summary>
/// EraScript 编译单元根节点（支持 <c>.erc</c> 角色/配置、<c>.erk</c> 口上、<c>.ers</c> 通用脚本）。
/// </summary>
public sealed record EraScriptFile(
    string FilePath,
    IReadOnlyList<EraDecl> Declarations,
    EraFileKind FileKind = EraFileKind.Script)
{
    public IReadOnlyList<KojoTextReference> KojoTextReferences { get; init; } = [];
    internal bool HasKojoChoices { get; init; }
}

/// <summary>
/// 声明式特性节点（<c>.ers</c> 中采用 <c>@Talk(priority: 250, once: true)</c> / <c>@Duel("summon")</c>，
/// <c>.erk</c> 口上中采用 <c>[TALK(PRIORITY: 250, ONCE: true)]</c>）。
/// </summary>
public sealed record EraAttribute(
    string Name,
    IReadOnlyList<EraCallArg> Arguments,
    SourceSpan Span);

public sealed record EraCallArg(
    string? Name,
    EraExpr Value,
    SourceSpan Span);

// ==================== 类型标注与泛型参数节点 ====================

public abstract record EraTypeRef(SourceSpan Span);
public sealed record SimpleTypeRef(string Name, SourceSpan Span) : EraTypeRef(Span);
public sealed record NullableTypeRef(EraTypeRef Inner, SourceSpan Span) : EraTypeRef(Span);
public sealed record ArrayTypeRef(EraTypeRef Element, SourceSpan Span) : EraTypeRef(Span);
public sealed record GenericTypeRef(string Name, IReadOnlyList<EraTypeRef> TypeArguments, SourceSpan Span) : EraTypeRef(Span);
public sealed record FunctionTypeRef(IReadOnlyList<EraTypeRef> ParameterTypes, EraTypeRef ReturnType, SourceSpan Span) : EraTypeRef(Span);

/// <summary>
/// 泛型类型参数声明，例如 <c>&lt;T&gt;</c> 或带接口约束的 <c>&lt;T: ISummonable&gt;</c>。
/// </summary>
public sealed record EraTypeParam(
    string Name,
    EraTypeRef? Constraint,
    SourceSpan Span);

public sealed record EraParam(
    string Name,
    EraTypeRef? Type,
    EraExpr? DefaultValue,
    string? AccessModifier,
    bool IsReadOnly,
    SourceSpan Span,
    bool IsParams = false);

// ==================== 顶层声明节点 ====================

public abstract record EraDecl(SourceSpan Span);

/// <summary>文件内按键读取的静态正文。声明本身不生成 Lua，引用处使用字符串字面量。</summary>
public sealed record KojoTextDecl(string Key, string Text, SourceSpan Span) : EraDecl(Span);

/// <summary>文件内静态文案引用，位置只覆盖键，便于编辑器精确重命名。</summary>
public sealed record KojoTextReference(string Key, SourceSpan Span);

public sealed record ImportDecl(
    IReadOnlyList<string> Names,
    string ModulePath,
    SourceSpan Span) : EraDecl(Span);

public sealed record IncludeDecl(
    string Path,
    SourceSpan Span) : EraDecl(Span);

public sealed record ConfigEntry(
    string Key,
    EraExpr Value,
    SourceSpan Span,
    string? TargetKind = null);

public sealed record DefaultsDecl(
    IReadOnlyList<ConfigEntry> Entries,
    SourceSpan Span,
    string? TargetKind = null,
    bool ResetInherited = false) : EraDecl(Span);

public sealed record ConfigDecl(
    string Kind,
    string? Key,
    IReadOnlyList<ConfigEntry> Entries,
    IReadOnlyList<FunctionDecl> Methods,
    SourceSpan Span) : EraDecl(Span)
{
    // 块跨度覆盖整条声明。重命名只需要第一个实参的原始位置。
    internal SourceSpan? KeySpan { get; init; }
}

public sealed record FunctionDecl(
    IReadOnlyList<EraAttribute> Attributes,
    bool IsExport,
    string Name,
    IReadOnlyList<EraParam> Parameters,
    EraTypeRef? ReturnType,
    BlockStmt Body,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null) : EraDecl(Span);

public sealed record RecordDecl(
    IReadOnlyList<EraAttribute> Attributes,
    bool IsExport,
    string Name,
    IReadOnlyList<EraParam> Fields,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null) : EraDecl(Span);

public abstract record ClassMember(SourceSpan Span);

public sealed record ClassFieldMember(
    string Access,
    bool IsStatic,
    bool IsReadOnly,
    string Name,
    EraTypeRef? Type,
    EraExpr? Initializer,
    SourceSpan Span) : ClassMember(Span);

public sealed record ClassPropertyMember(
    string Access,
    bool IsStatic,
    string Name,
    EraTypeRef? Type,
    EraExpr? GetterExpr,
    BlockStmt? GetterBlock,
    SourceSpan Span) : ClassMember(Span);

public sealed record ClassMethodMember(
    string Access,
    bool IsStatic,
    string Name,
    IReadOnlyList<EraParam> Parameters,
    EraTypeRef? ReturnType,
    BlockStmt Body,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null) : ClassMember(Span);

public sealed record ClassDecl(
    IReadOnlyList<EraAttribute> Attributes,
    bool IsExport,
    string Name,
    IReadOnlyList<EraParam> PrimaryCtorParams,
    IReadOnlyList<string> ImplementedInterfaces,
    IReadOnlyList<ClassMember> Members,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null,
    IReadOnlyList<EraTypeRef>? ImplementedInterfaceRefs = null,
    bool IsPartial = false) : EraDecl(Span);

public sealed record InterfaceMethodSig(
    string Name,
    IReadOnlyList<EraParam> Parameters,
    EraTypeRef? ReturnType,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null);

public sealed record InterfaceDecl(
    bool IsExport,
    string Name,
    IReadOnlyList<InterfaceMethodSig> Methods,
    SourceSpan Span,
    IReadOnlyList<EraTypeParam>? TypeParameters = null,
    bool IsPartial = false) : EraDecl(Span);

public sealed record EnumMemberDecl(
    string Name,
    EraExpr? ExplicitValue,
    SourceSpan Span);

public sealed record EnumDecl(
    bool IsExport,
    string Name,
    IReadOnlyList<EnumMemberDecl> Members,
    SourceSpan Span,
    bool IsPartial = false) : EraDecl(Span);

public sealed record TopLevelStmtDecl(
    EraStmt Statement,
    SourceSpan Span,
    bool IsExport = false) : EraDecl(Span);

// ==================== 语句节点 ====================

public abstract record EraStmt(SourceSpan Span);

public sealed record BlockStmt(
    IReadOnlyList<EraStmt> Statements,
    SourceSpan Span) : EraStmt(Span);

public sealed record VarDeclStmt(
    bool IsConst,
    string Name,
    EraTypeRef? Type,
    EraExpr Initializer,
    SourceSpan Span,
    bool IsLuaStyle = false,
    bool IsStatic = false) : EraStmt(Span);

public sealed record DestructureObjectStmt(
    bool IsConst,
    IReadOnlyList<string> Names,
    EraExpr Initializer,
    SourceSpan Span) : EraStmt(Span);

public sealed record DestructureArrayStmt(
    bool IsConst,
    IReadOnlyList<string> Names,
    string? RestName,
    EraExpr Initializer,
    SourceSpan Span) : EraStmt(Span);

public sealed record IfStmt(
    EraExpr Condition,
    EraStmt ThenBranch,
    EraStmt? ElseBranch,
    SourceSpan Span,
    bool IsLuaStyle = false) : EraStmt(Span);

public sealed record WhileStmt(
    EraExpr Condition,
    BlockStmt Body,
    SourceSpan Span,
    bool IsLuaStyle = false) : EraStmt(Span);

public sealed record ForOfStmt(
    string VarName,
    string IndexVarName,
    EraExpr Iterable,
    bool Reverse,
    BlockStmt Body,
    SourceSpan Span) : EraStmt(Span);

public sealed record ForRangeStmt(
    string VarName,
    string IndexVarName,
    EraExpr Start,
    EraExpr End,
    bool Inclusive,
    bool Reverse,
    BlockStmt Body,
    SourceSpan Span) : EraStmt(Span);

/// <summary>Lua 原生数值循环：<c>for i = start, stop[, step] do ... end</c>。</summary>
public sealed record LuaForNumericStmt(
    string VarName,
    EraExpr Start,
    EraExpr Stop,
    EraExpr? Step,
    BlockStmt Body,
    SourceSpan Span) : EraStmt(Span);

/// <summary>Lua 原生泛型迭代循环：<c>for k, v in pairs(t) do ... end</c>。</summary>
public sealed record LuaForInStmt(
    IReadOnlyList<string> VarNames,
    EraExpr Iterator,
    BlockStmt Body,
    SourceSpan Span) : EraStmt(Span);

/// <summary>Lua 原生循环：<c>repeat ... until cond</c>。</summary>
public sealed record RepeatUntilStmt(
    BlockStmt Body,
    EraExpr Condition,
    SourceSpan Span) : EraStmt(Span);

public sealed record DeferStmt(
    EraStmt Body,
    SourceSpan Span) : EraStmt(Span);

public sealed record UsingStmt(
    EraExpr Target,
    SourceSpan Span) : EraStmt(Span);

public sealed record ComptimeAssertStmt(
    EraExpr Condition,
    string? Message,
    SourceSpan Span) : EraStmt(Span);

public sealed record ReturnStmt(
    EraExpr? Value,
    SourceSpan Span) : EraStmt(Span);

public sealed record BreakStmt(SourceSpan Span) : EraStmt(Span);
public sealed record ContinueStmt(SourceSpan Span) : EraStmt(Span);
public sealed record ThroughStmt(SourceSpan Span) : EraStmt(Span);

public sealed record SwitchCaseBranch(
    EraPattern Pattern,
    EraExpr? Guard,
    IReadOnlyList<EraStmt> Statements,
    SourceSpan Span);

public sealed record SwitchStmt(
    EraExpr Subject,
    bool IsComplete,
    IReadOnlyList<SwitchCaseBranch> Cases,
    SourceSpan Span) : EraStmt(Span);

public sealed record ExprStmt(EraExpr Expression, SourceSpan Span) : EraStmt(Span);

// ==================== 模式匹配节点 ====================

public abstract record EraPattern(SourceSpan Span);
public sealed record WildcardPattern(SourceSpan Span) : EraPattern(Span);
public sealed record ConstantPattern(EraExpr Value, SourceSpan Span) : EraPattern(Span);
public sealed record RelationalPattern(string Operator, EraExpr Value, SourceSpan Span) : EraPattern(Span);
public sealed record RangePattern(EraExpr Start, EraExpr End, bool Inclusive, SourceSpan Span) : EraPattern(Span);
public sealed record EnumPattern(string EnumName, string MemberName, SourceSpan Span) : EraPattern(Span);
public sealed record OrPattern(IReadOnlyList<EraPattern> Patterns, SourceSpan Span) : EraPattern(Span);
public sealed record PropertyPatternEntry(string PropertyName, EraPattern Pattern, SourceSpan Span);
public sealed record PropertyPattern(IReadOnlyList<PropertyPatternEntry> Entries, SourceSpan Span) : EraPattern(Span);

public sealed record SwitchArm(
    EraPattern Pattern,
    EraExpr? Guard,
    EraExpr Result,
    SourceSpan Span);

// ==================== 表达式节点 ====================

public abstract record EraExpr(SourceSpan Span);

public sealed record IntLiteralExpr(long Value, SourceSpan Span) : EraExpr(Span);
public sealed record FloatLiteralExpr(double Value, SourceSpan Span) : EraExpr(Span);
public sealed record BoolLiteralExpr(bool Value, SourceSpan Span) : EraExpr(Span);
public sealed record StringLiteralExpr(string Value, SourceSpan Span) : EraExpr(Span);
public sealed record NullLiteralExpr(SourceSpan Span) : EraExpr(Span);
public sealed record ThisExpr(SourceSpan Span) : EraExpr(Span);
public sealed record IdentExpr(string Name, SourceSpan Span) : EraExpr(Span);

public sealed record TemplatePart(bool IsExpression, string RawText, EraExpr? Expression)
{
    public KojoTextReference? TextReference { get; init; }
}
public sealed record TemplateStringExpr(IReadOnlyList<TemplatePart> Parts, SourceSpan Span) : EraExpr(Span);

public sealed record ArrayElement(bool IsSpread, EraExpr Expression);
public sealed record ArrayLiteralExpr(IReadOnlyList<ArrayElement> Elements, SourceSpan Span) : EraExpr(Span);

public sealed record ObjectEntry(bool IsSpread, string? Key, EraExpr Value, SourceSpan Span);
public sealed record ObjectLiteralExpr(IReadOnlyList<ObjectEntry> Entries, SourceSpan Span) : EraExpr(Span);

public sealed record ListCompExpr(
    EraExpr Projection,
    string VarName,
    EraExpr Iterable,
    EraExpr? Condition,
    SourceSpan Span) : EraExpr(Span);

public sealed record UnaryExpr(string Operator, EraExpr Operand, SourceSpan Span) : EraExpr(Span);
public sealed record BinaryExpr(string Operator, EraExpr Left, EraExpr Right, SourceSpan Span) : EraExpr(Span);
public sealed record ChainedComparisonExpr(
    IReadOnlyList<EraExpr> Operands,
    IReadOnlyList<string> Operators,
    SourceSpan Span) : EraExpr(Span);

public sealed record InExpr(EraExpr Item, EraExpr Collection, bool Negated, SourceSpan Span) : EraExpr(Span);
public sealed record IsNullExpr(EraExpr Target, bool Negated, SourceSpan Span) : EraExpr(Span);
public sealed record PipeExpr(EraExpr Input, EraExpr Target, SourceSpan Span) : EraExpr(Span);
public sealed record AssignExpr(string Operator, EraExpr Target, EraExpr Value, SourceSpan Span) : EraExpr(Span);
public sealed record ConditionalExpr(EraExpr Condition, EraExpr WhenTrue, EraExpr WhenFalse, SourceSpan Span) : EraExpr(Span);
public sealed record IfExpr(EraExpr Condition, BlockStmt ThenBranch, BlockStmt ElseBranch, SourceSpan Span) : EraExpr(Span);
public sealed record SwitchExpr(EraExpr Subject, IReadOnlyList<SwitchArm> Arms, SourceSpan Span, bool IsComplete = false) : EraExpr(Span);
public sealed record WithCopyExpr(EraExpr Source, IReadOnlyList<ObjectEntry> Overrides, SourceSpan Span) : EraExpr(Span);

public sealed record MemberExpr(EraExpr Target, string MemberName, bool IsOptional, SourceSpan Span) : EraExpr(Span);
public sealed record IndexExpr(EraExpr Target, EraExpr Index, bool FromEnd, SourceSpan Span) : EraExpr(Span);
public sealed record SliceExpr(EraExpr Target, EraExpr? Start, EraExpr? End, SourceSpan Span) : EraExpr(Span);
public sealed record CallExpr(
    EraExpr Callee,
    IReadOnlyList<EraCallArg> Arguments,
    bool IsOptional,
    SourceSpan Span,
    IReadOnlyList<EraTypeRef>? TypeArguments = null,
    bool IsColonCall = false) : EraExpr(Span)
{
    internal bool IsKojoChoice { get; init; }
}

public sealed record NewExpr(
    string TypeName,
    IReadOnlyList<EraCallArg> Arguments,
    SourceSpan Span,
    IReadOnlyList<EraTypeRef>? TypeArguments = null) : EraExpr(Span);

public sealed record ArrowFnExpr(
    IReadOnlyList<EraParam> Parameters,
    EraExpr? ExpressionBody,
    BlockStmt? BlockBody,
    SourceSpan Span) : EraExpr(Span);

public sealed record ComptimeRunExpr(
    EraExpr Expression,
    SourceSpan Span) : EraExpr(Span);
