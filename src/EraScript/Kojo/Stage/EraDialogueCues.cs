using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>台词参数和节奏标记。宿主可以只读台词，也可以按播放计划逐段呈现。</summary>
[EraKojoLibrary(BuiltIn = true, SchemaOnly = true)]
[EraKojoMetaKey("AS", "display_name", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false,
    Detail = "仅本句覆盖显示称呼，保留发言人身份", Snippet = "AS: ${1:大家}")]
[EraKojoMetaKey("LOG", "log", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false,
    DialogueValue = EraKojoLiteralKind.Boolean, Detail = "是否将本句收进玩家回看记录", Snippet = "LOG: ${1:false}")]
[EraKojoMetaKey("VOICE", "voice", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false,
    Detail = "指定本句语音资源，优先于台词 ID", Snippet = "VOICE: ${1:mei_01}")]
[EraKojoMetaKey("SPEED", "speed", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false,
    DialogueValue = EraKojoLiteralKind.PositiveNumber, Detail = "正数显示速度倍率", Snippet = "SPEED: ${1:1.2}")]
[EraKojoMetaKey("AUTO", "auto", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false,
    DialogueValue = EraKojoLiteralKind.Boolean, Detail = "自动结束本句，保留显式等待", Snippet = "AUTO: ${1:true}")]
[EraKojoPacingTag("[WAIT ...]", @"WAIT\s+[0-9]+(?:\.[0-9]+)?", Effect = EraKojoPacingEffect.Delay,
    InsertText = "WAIT ${1:0.5}]", IsSnippet = true, Detail = "句中按秒暂停")]
[EraKojoPacingTag("[PAUSE]", "PAUSE", Effect = EraKojoPacingEffect.Confirm, Detail = "句中等待玩家确认")]
public static partial class EraDialogueCues;
