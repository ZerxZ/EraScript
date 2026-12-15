using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Parsing;

namespace EraScript.Visual;

public static partial class ErkVisualCodec
{
    // 预览只投影字面量，不执行宿主函数。与编译器共享指令别名、正文和参数解析。
    private static void ApplyStageAction(ErkVisualDocument doc, ErkVisualBlock block, ErkStageSnapshot stage,
        Dictionary<string, StageCharacterState> actors, Func<string, string> displayName)
    {
        if (string.IsNullOrWhiteSpace(block.Code)) return;
        string code = block.Code.Trim();
        stage.ActionLog.Add(code);

        var catalog = doc.SourceCatalog;
        var rules = catalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
        var (file, _) = code.StartsWith('@')
            ? ErkKojoParser.Parse(code, doc.FilePath, catalog)
            : EraParser.ParseEraCode(code, doc.FilePath, EraFileKind.Script, block.Line, catalog?.CustomConfigKinds);
        if (file is null) return;

        foreach (var statement in file.Declarations.OfType<TopLevelStmtDecl>())
        {
            if (statement.Statement is not ExprStmt { Expression: CallExpr { Callee: IdentExpr fn } call } ||
                !rules.CommandsByFunction.TryGetValue(fn.Name, out var command)) continue;

            string? Text(int index) => (call.Arguments.ElementAtOrDefault(index)?.Value as StringLiteralExpr)?.Value;
            string? first = Text(0);
            switch (command.StageEffect)
            {
                case EraKojoStageEffect.Background when first != null:
                    stage.Background = first;
                    break;
                case EraKojoStageEffect.Transition:
                    stage.Transition = first;
                    if (call.Arguments.ElementAtOrDefault(1)?.Value is not ObjectLiteralExpr options) break;
                    foreach (var entry in options.Entries)
                    {
                        if (entry is { Key: "bg", Value: StringLiteralExpr bg }) stage.Background = bg.Value;
                        if (entry is { Key: "clear_chars", Value: BoolLiteralExpr { Value: true } }) actors.Clear();
                    }
                    break;
                case EraKojoStageEffect.CameraZoom:
                    stage.CameraZoom = call.Arguments.FirstOrDefault()?.Value switch
                    {
                        FloatLiteralExpr scale => scale.Value,
                        IntLiteralExpr scale => scale.Value,
                        _ => stage.CameraZoom,
                    };
                    break;
                case EraKojoStageEffect.ShowCharacter when first != null:
                    var previous = actors.GetValueOrDefault(first);
                    actors[first] = new StageCharacterState
                    {
                        Key = first,
                        DisplayName = displayName(first),
                        Expression = Text(1) ?? previous?.Expression ?? "normal",
                        Position = Text(2) ?? previous?.Position,
                        IsSpeaking = previous?.IsSpeaking ?? false,
                    };
                    break;
                case EraKojoStageEffect.HideCharacter when first != null:
                    actors.Remove(first);
                    break;
                case EraKojoStageEffect.HideAll:
                    actors.Clear();
                    break;
                case EraKojoStageEffect.ClearDialogue:
                    stage.SpeakerKey = stage.SpeakerName = stage.Expression = stage.Caption = null;
                    stage.Text = "";
                    stage.IsNarration = false;
                    stage.ActiveChoices.Clear();
                    foreach (var actor in actors.Values) actor.IsSpeaking = false;
                    break;
                case EraKojoStageEffect.Title: stage.Title = first; break;
                case EraKojoStageEffect.Caption: stage.Caption = first; break;
                case EraKojoStageEffect.Bgm: stage.Bgm = first; break;
                case EraKojoStageEffect.StopBgm: stage.Bgm = null; break;
                case EraKojoStageEffect.Voice: stage.Voice = first; break;
                case EraKojoStageEffect.StopVoice: stage.Voice = null; break;
            }
        }
    }
}
