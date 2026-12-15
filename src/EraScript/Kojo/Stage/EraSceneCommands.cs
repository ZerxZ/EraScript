using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>将独立演出指令转为与句内动作相同的宿主数据。资源和预设由宿主解析。</summary>
[EraKojoLibrary(BuiltIn = true)]
public sealed partial class EraSceneCommands(Action<EraStageCue> present)
{
    [EraKojoCommand("SCENE", AllowInline = true, FunctionName = "stage_scene", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.ChangeScene, Detail = "切换背景，保留角色和声音",
        Documentation = "`@SCENE harbor` 立即切换。`@SCENE harbor fade 0.4` 指定过渡预设和秒数。",
        SnippetWithoutAt = "SCENE ${1:harbor} ${2:fade} ${3:0.4}")]
    public void Scene(string background, string? transition = null, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.ChangeScene, background, transition, seconds));

    [EraKojoCommand("ANIMATE", AllowInline = true, FunctionName = "stage_animate", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.AnimateCharacter, Detail = "播放一次角色动作",
        Documentation = "`@ANIMATE mei nod 0.3` 让 mei 点头。省略秒数时用 0.3 秒。",
        SnippetWithoutAt = "ANIMATE ${1:mei} ${2:nod} ${3:0.3}")]
    public void Animate(string actor, string motion, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.AnimateCharacter, actor, motion, seconds));

    [EraKojoCommand("CAMERA", AllowInline = true, FunctionName = "stage_camera", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.FrameCamera, Detail = "将镜头移到指定焦点，可指定倍率与秒数",
        Documentation = "`@CAMERA right 1.15 0.4` 向右侧推进。`@CAMERA center` 恢复居中原景。",
        SnippetWithoutAt = "CAMERA ${1:center} ${2:1.15} ${3:0.4}")]
    public void Camera(string anchor, string? zoom = null, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.FrameCamera, anchor, zoom, seconds));

    [EraKojoCommand("MOVE", AllowInline = true, FunctionName = "stage_move", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.MoveCharacter, Detail = "移动已登场的角色，保留表情",
        Documentation = "`@MOVE mei right 0.4` 将 mei 移到右侧。省略秒数时用 0.3 秒。",
        SnippetWithoutAt = "MOVE ${1:mei} ${2:right} ${3:0.4}")]
    public void Move(string actor, string position, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.MoveCharacter, actor, position, seconds));

    [EraKojoCommand("FACE", AllowInline = true, FunctionName = "stage_face", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.ChangeExpression, Detail = "切换在场角色的表情，保留外观和站位",
        Documentation = "`@FACE mei smile 0.18` 让 mei 微笑。无须插入台词。省略秒数时用 0.18 秒。",
        SnippetWithoutAt = "FACE ${1:mei} ${2:smile} ${3:0.18}")]
    public void Face(string actor, string expression, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.ChangeExpression, actor, expression, seconds));

    [EraKojoCommand("LOOK", AllowInline = true, FunctionName = "stage_look", ArgumentStyle = EraKojoArgumentStyle.Names,
        StageEffect = EraKojoStageEffect.ChangeAppearance, Detail = "切换在场角色的外观，保留表情和站位",
        Documentation = "`@LOOK mei uniform 0.3` 切换到制服。`@LOOK mei default` 恢复默认外观。",
        SnippetWithoutAt = "LOOK ${1:mei} ${2:uniform} ${3:0.3}")]
    public void Look(string actor, string appearance, string? seconds = null) =>
        present(EraStageCue.Create(EraKojoStageEffect.ChangeAppearance, actor, appearance, seconds));
}
