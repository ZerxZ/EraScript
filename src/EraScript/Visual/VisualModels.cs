using System.Text.Json.Serialization;

namespace EraScript.Visual;

public sealed class VisualDiagnosticDto
{
    public string? SourceFile { get; set; }
    public string Code { get; set; } = "";
    public string Severity { get; set; } = "Error";
    public string Message { get; set; } = "";
    public int Line { get; set; }
    public int Column { get; set; }
}

// ==================== .erk 可视化双向文档模型 ====================

public sealed class ErkVisualDocument
{
    internal Semantics.HostTypeCatalog? SourceCatalog { get; init; }
    internal IReadOnlyList<Ast.KojoLocal> Locals { get; set; } = [];
    internal IReadOnlyList<Ast.KojoStateDecl> States { get; set; } = [];
    public List<string> StateDeclarations { get; set; } = [];
    internal Dictionary<string, ErkVisualDocument> Fragments { get; } = new(StringComparer.Ordinal);
    public string FilePath { get; set; } = "";
    public string? BoundCharacter { get; set; }
    public List<string> HeaderComments { get; set; } = [];
    public IReadOnlyList<string> FileTags { get; set; } = [];
    public List<string> Imports { get; set; } = [];
    public Dictionary<string, string> Texts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> SpeakerAliases { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> AliasExpressions { get; set; } = new(StringComparer.Ordinal);
    public List<ErkVisualSection> Sections { get; set; } = [];
    public List<VisualDiagnosticDto> Diagnostics { get; set; } = [];
    public VisualFlowGraph FlowGraph { get; set; } = new();
    public int ParaTranzCount { get; set; }
}

public sealed class ErkVisualAttribute
{
    public string Name { get; set; } = "TALK";
    public List<ErkVisualAttributeArg> Arguments { get; set; } = [];
}

public sealed class ErkVisualAttributeArg
{
    public string? Name { get; set; }
    public string Value { get; set; } = "";
}

public sealed class ErkVisualSection
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "main";
    public bool IsFragment { get; set; }
    public bool IsPreset { get; set; }
    internal string Header => IsPreset ? "@PRESET " : IsFragment ? "@FRAGMENT " : "@KOJO ";
    public List<string> Parameters { get; set; } = [];
    public List<ErkVisualAttribute> Attributes { get; set; } = [];
    public IReadOnlyList<string> EventTags { get; internal set; } = [];
    public List<ErkVisualBlock> Blocks { get; set; } = [];
    public int StartLine { get; set; } = 1;
}

public sealed class ErkVisualBlock
{
    public string Id { get; set; } = "";
    /// <summary>
    /// 块类型：<c>narration</c> | <c>speaker</c> | <c>dialogue</c> | <c>action</c> | <c>action_block</c> |
    /// <c>condition</c> | <c>while</c> | <c>choice_group</c> | <c>return</c> | <c>comment</c>
    /// </summary>
    public string Kind { get; set; } = "narration";
    public int Line { get; set; }

    // narration / dialogue / comment
    /// <summary>发言块内的台词与指令。子行留空的角色和表情从外层读取。</summary>
    public List<ErkVisualBlock>? Body { get; set; }
    /// <summary>行末台词参数的原始内容，不含方括号。</summary>
    public string? DialogueOptions { get; set; }

    public string? Speaker { get; set; }
    public string? Expression { get; set; }
    public string? Text { get; set; }

    // action / action_block / return
    public string? Code { get; set; }

    // condition (IF / ELSEIF / ELSE)
    public List<ErkConditionBranch>? Branches { get; set; }

    // choice_group (CHOICE ...)
    public List<ErkChoiceItem>? Choices { get; set; }
}

public sealed class ErkConditionBranch
{
    public string Id { get; set; } = "";
    /// <summary>条件表达式；为空或 null 表示 ELSE 分支。</summary>
    public string? Condition { get; set; }
    /// <summary>随机池中，null 表示单行候选，空字符串表示无参数的 @CASE。</summary>
    public string? CaseHeader { get; set; }
    public int Line { get; set; }
    public List<ErkVisualBlock> Blocks { get; set; } = [];
}

public sealed class ErkChoiceItem
{
    public string Id { get; set; } = "";
    public string ChoiceId { get; set; } = "";
    public string Label { get; set; } = "";
    public string? TagsSource { get; set; }
    public string? When { get; set; }
    public string? Lock { get; set; }
    public string? Reason { get; set; }
    public int Line { get; set; }
    public List<ErkVisualBlock> Blocks { get; set; } = [];
}

// ==================== 流程图节点与连线模型（Konado / VoidNovelEngine 风格） ====================

public sealed class VisualFlowGraph
{
    public List<VisualFlowNode> Nodes { get; set; } = [];
    public List<VisualFlowEdge> Edges { get; set; } = [];
}

public sealed class VisualFlowNode
{
    public string Id { get; set; } = "";
    public string? BlockId { get; set; }
    /// <summary><c>section</c> | <c>dialogue</c> | <c>narration</c> | <c>action</c> | <c>condition</c> | <c>while</c> | <c>choice</c> | <c>return</c></summary>
    public string Kind { get; set; } = "dialogue";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string? Speaker { get; set; }
    public string? Expression { get; set; }
    public int Line { get; set; }
    public int Column { get; set; }
    public int Row { get; set; }
}

public sealed class VisualFlowEdge
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string? Label { get; set; }
    public string Kind { get; set; } = "next";
}

// ==================== WebGAL / YukimiScript 风格实时舞台快照 ====================

public sealed class ErkStageSnapshot
{
    public string? ActiveBlockId { get; set; }
    public int Line { get; set; }
    public string SectionName { get; set; } = "";
    public string Background { get; set; } = "default_stage";
    public string? Transition { get; set; }
    public double TransitionSeconds { get; set; }
    public string? Bgm { get; set; }
    public string? Voice { get; set; }
    public string? Title { get; set; }
    public string? Caption { get; set; }
    public double CameraZoom { get; set; } = 1.0;
    public string CameraAnchor { get; set; } = "center";
    public double CameraSeconds { get; set; }
    public List<StageCharacterState> CharactersOnStage { get; set; } = [];
    public string? SpeakerKey { get; set; }
    public string? SpeakerName { get; set; }
    public string? Expression { get; set; }
    public string Text { get; set; } = "";
    public bool IsNarration { get; set; }
    public List<StageChoicePreview> ActiveChoices { get; set; } = [];
    public List<string> ActionLog { get; set; } = [];
}

public sealed class StageCharacterState
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Expression { get; set; } = "normal";
    public string? Position { get; set; }
    public bool IsSpeaking { get; set; }
    public string? Motion { get; set; }
    public double MotionSeconds { get; set; }
    public double MoveSeconds { get; set; }
    public string Appearance { get; set; } = "default";
    public double AppearanceSeconds { get; set; }
}

public sealed class StageChoicePreview
{
    public string ChoiceId { get; set; } = "";
    public string Label { get; set; } = "";
    public string? WhenExpr { get; set; }
    public string? LockExpr { get; set; }
    public string? Reason { get; set; }
    public string? FirstBlockId { get; set; }
}

// ==================== .erc 角色/数据可视化表单模型 ====================

public sealed class ErcVisualDocument
{
    public IReadOnlyList<string> FileTags { get; set; } = [];
    public string FilePath { get; set; } = "";
    public List<string> HeaderComments { get; set; } = [];
    public List<string> Includes { get; set; } = [];
    public bool NoAutoDefaults { get; set; }
    public string? DefaultsTargetKind { get; set; }
    public List<ErcConstantItem> Constants { get; set; } = [];
    public List<ErcAssertItem> Asserts { get; set; } = [];
    public List<ErcFieldItem> Defaults { get; set; } = [];
    public List<ErcDataBlock> Blocks { get; set; } = [];
    public List<VisualDiagnosticDto> Diagnostics { get; set; } = [];
}

public sealed class ErcConstantItem
{
    public string Name { get; set; } = "";
    public string ValueExpr { get; set; } = "";
    public int Line { get; set; }
}

public sealed class ErcAssertItem
{
    public string ConditionExpr { get; set; } = "";
    public string? Message { get; set; }
    public int Line { get; set; }
}

public sealed class ErcDataBlock
{
    public IReadOnlyList<string> EventTags { get; set; } = [];
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "chara";
    public string Key { get; set; } = "";
    public int Line { get; set; }
    public List<ErcFieldItem> Fields { get; set; } = [];
}

public sealed class ErcFieldItem
{
    public string Key { get; set; } = "";
    /// <summary><c>string</c> | <c>number</c> | <c>bool</c> | <c>string_array</c> | <c>expr</c></summary>
    public string ValueType { get; set; } = "string";
    public string? StringValue { get; set; }
    public double? NumberValue { get; set; }
    public bool? BoolValue { get; set; }
    public List<string>? ArrayValues { get; set; }
    public string? RawExpr { get; set; }
}
