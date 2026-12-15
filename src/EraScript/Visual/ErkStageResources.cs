using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Parsing;
using DialogueCue = EraScript.Parsing.ErkKojoParser.DialogueCue;
using Kind = EraScript.Visual.ErkResourceKind;

namespace EraScript.Visual;

public enum ErkResourceKind { Actor, Background, Expression, Position, Anchor, Motion, Transition, Voice, Music, Appearance }

public sealed record ErkResourceReference(ErkResourceKind Kind, string Key, string FilePath, int Line);

public static partial class ErkVisualCodec
{
    // 由指令描述符的 StageEffect 决定参数语义。预览和编辑器共用此表，宿主别名自动生效。
    internal static ReadOnlySpan<Kind> ResourceSlots(EraKojoStageEffect effect) => effect switch
    {
        EraKojoStageEffect.ChangeScene => [Kind.Background, Kind.Transition],
        EraKojoStageEffect.Background => [Kind.Background],
        EraKojoStageEffect.Transition => [Kind.Transition],
        EraKojoStageEffect.ShowCharacter => [Kind.Actor, Kind.Expression, Kind.Position],
        EraKojoStageEffect.MoveCharacter => [Kind.Actor, Kind.Position],
        EraKojoStageEffect.ChangeExpression => [Kind.Actor, Kind.Expression],
        EraKojoStageEffect.ChangeAppearance => [Kind.Actor, Kind.Appearance],
        EraKojoStageEffect.HideCharacter => [Kind.Actor],
        EraKojoStageEffect.AnimateCharacter => [Kind.Actor, Kind.Motion],
        EraKojoStageEffect.FrameCamera => [Kind.Anchor],
        EraKojoStageEffect.Voice => [Kind.Voice],
        EraKojoStageEffect.Bgm => [Kind.Music],
        _ => [],
    };

    /// <summary>扫描全部分支和独立片段。可附加试走结果，补齐当前路线中通过参数传入的键。</summary>
    public static IReadOnlyList<ErkResourceReference> CollectStageResources(
        ErkVisualDocument document, ErkRoutePreview? route = null)
    {
        var collector = new ResourceCollector();
        foreach (var doc in document.Fragments.Values.Prepend(document).Distinct())
            collector.ScanDocument(doc);
        if (route != null)
            foreach (var entry in route.Timeline)
                foreach (var action in entry.Step.StageActions)
                    collector.Collect(action.Effect, action.Arguments, entry.FilePath, entry.Line);

        return collector.Results();
    }

    private sealed class ResourceCollector
    {
        private readonly HashSet<ErkResourceReference> _references = [];

        internal IReadOnlyList<ErkResourceReference> Results() =>
            _references.OrderBy(r => r.FilePath, StringComparer.Ordinal).ThenBy(r => r.Line)
                .ThenBy(r => r.Kind).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();

        internal void ScanDocument(ErkVisualDocument doc)
        {
            foreach (var section in doc.Sections)
            {
                var parameters = ErkKojoParser.ParseParameters($"({string.Join(", ", section.Parameters)})",
                    SourceSpan.Empty, []).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                ScanBlocks(doc, section.Blocks, null, parameters);
            }
        }

        private void ScanBlocks(ErkVisualDocument doc, List<ErkVisualBlock> blocks,
            DialogueCue? parent, IReadOnlySet<string> parameters)
        {
            foreach (var block in blocks)
            {
                if (block.Kind is "dialogue" or "speaker")
                {
                    var voice = Voice(block, parent, doc);
                    if (block.Kind == "dialogue") Add(Kind.Expression, voice.Expression, doc.FilePath, block.Line);
                    foreach (var id in voice.Speaker.Split(','))
                        if (id != "self") Add(Kind.Actor, id, doc.FilePath, block.Line);
                    if (block.Body != null) ScanBlocks(doc, block.Body, voice, parameters);
                }
                if (block.Kind is "dialogue" or "narration")
                    ScanLine(doc, block, parameters);
                if (block.Kind == "action" && block.Code is { } code && code.StartsWith('@'))
                    ScanCommand(doc, block.Line, code);
                foreach (var branch in block.Branches ?? []) ScanBlocks(doc, branch.Blocks, parent, parameters);
                foreach (var choice in block.Choices ?? []) ScanBlocks(doc, choice.Blocks, parent, parameters);
            }
        }

        private void ScanLine(ErkVisualDocument doc, ErkVisualBlock block, IReadOnlySet<string> parameters)
        {
            var rules = doc.SourceCatalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
            var fields = ErkKojoParser.PreviewFields(rules, block.DialogueOptions);
            Add(Kind.Voice, fields("voice") as string, doc.FilePath, block.Line);
            var text = KojoTextTemplate.Preview(block.Text ?? "", doc.Texts);
            if (doc.Locals.Count != 0)
                parameters = parameters.Concat(doc.Locals.Where(v => v.VisibleAt(block.Line)).Select(v => v.Name))
                    .ToHashSet(StringComparer.Ordinal);
            EraInlineAction.Project(text, rules, (_, action) =>
                Collect(action.Effect, action.Arguments, doc.FilePath, block.Line), parameters: parameters);
        }

        private void ScanCommand(ErkVisualDocument doc, int line, string code)
        {
            var rules = doc.SourceCatalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
            if (!rules.TryMatchActionDirective(code, out var cmd, out var tail, out bool call)) return;
            if (!call && cmd.ArgumentStyle == EraKojoArgumentStyle.Names)
            {
                Collect(cmd.StageEffect, cmd.ReadLiteralArguments(tail), doc.FilePath, line);
                return;
            }
            foreach (var (command, expression) in StageCalls(doc, code, line))
            {
                var args = expression.Arguments.Select(a => (a.Value as StringLiteralExpr)?.Value).ToArray();
                Collect(command.StageEffect, args, doc.FilePath, line);
                if (command.StageEffect != EraKojoStageEffect.Transition ||
                    expression.Arguments.ElementAtOrDefault(1)?.Value is not ObjectLiteralExpr options) continue;
                foreach (var item in options.Entries)
                    if (item is { Key: "bg", Value: StringLiteralExpr bg })
                        Add(Kind.Background, bg.Value, doc.FilePath, line);
            }
        }

        private void Add(Kind kind, string? key, string file, int line)
        {
            if (!string.IsNullOrWhiteSpace(key) && !key.Contains('{'))
                _references.Add(new(kind, key, file, line));
        }

        internal void Collect(EraKojoStageEffect effect, IReadOnlyList<string?> args, string file, int line)
        {
            var slots = ResourceSlots(effect);
            for (int i = 0; i < slots.Length && i < args.Count; i++)
                Add(slots[i], args[i], file, line);
        }
    }
}
