using System.Text.RegularExpressions;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using EraScript.Visual;
using static EraScript.Lsp.Services.LspPresentation;
using Kind = EraScript.Visual.ErkResourceKind;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>光标可能在未完成的命令中。只判断参数位置，资源类别由预览器的 StageEffect 规则提供。</summary>
internal sealed class KojoStageCompletions(EraLspWorkspace workspace)
{
    private readonly record struct Slot(Kind Kind, string Typed, string? Actor = null, bool Script = false);

    internal LspCompletionList? Complete(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        if (FindSlot(doc.Catalog.KojoCatalog, prefix) is not { } slot ||
            KojoTextSymbols.IsStaticText(doc.Lines, doc.Catalog.KojoCatalog, pos.Line)) return null;
        var manifest = workspace.StageResources(doc);
        var keys = manifest?.Keys(slot.Kind) ?? [];
        if (slot.Kind == Kind.Actor)
            keys = keys.Concat(workspace.Characters.Keys);
        else if (slot.Kind == Kind.Expression)
        {
            if (slot.Actor != null && doc.Catalog.Globals.GetValueOrDefault(slot.Actor) is
                HostObjectType { IsCharacter: true, AllowedExpressions: { } expressions })
                keys = expressions;
            else if (!keys.Any()) keys = doc.Catalog.DefaultExpressions;
        }

        string line = doc.Lines[pos.Line];
        int start = prefix.Length - slot.Typed.Length;
        int end = prefix.Length;
        while (end < line.Length && IsKeyChar(line[end])) end++;
        var range = new LspRange(new(pos.Line, start), new(pos.Line, end));
        bool quoted = start > 0 && line[start - 1] == '"';
        string Insert(string key) => slot.Script
            ? (quoted ? "" : "\"") + key + (end < line.Length && line[end] == '"' ? "" : "\"")
            : key;

        var items = new List<LspCompletionItem>();
        foreach (string key in keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!key.All(IsKeyChar) || !key.StartsWith(slot.Typed, StringComparison.OrdinalIgnoreCase)) continue;
            var actor = slot.Kind == Kind.Actor ? workspace.Characters.GetValueOrDefault(key) : null;
            string detail = actor == null ? $"演出资源 · {slot.Kind}" : $"角色 · {actor.DisplayName ?? key}";
            string insert = Insert(key);
            items.Add(new(key, LspCompletionItemKind.Value, detail,
                actor == null ? null : MakeDoc(FormatErcEntityDoc(actor)),
                InsertText: insert, TextEdit: new(range, insert)));
        }
        return new(false, items);
    }

    private static bool IsKeyChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/';

    private static Slot? FindSlot(EraKojoCatalog rules, string prefix)
    {
        string text = prefix.TrimStart();
        if (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith("--", StringComparison.Ordinal)) return null;
        if (rules.TryStripDirective(text, EraKojoDirectiveKind.SpeakerAlias, out var assignment))
        {
            int equals = assignment.IndexOf('=');
            if (equals < 0) return null;
            string actor = assignment[(equals + 1)..].TrimStart();
            return actor.All(c => char.IsLetterOrDigit(c) || c == '_') ? new(Kind.Actor, actor) : null;
        }

        int open = text.LastIndexOf('[');
        bool inline = open >= 0 && open > text.LastIndexOf(']') && (open == 0 || text[open - 1] != '\\');
        if (inline)
        {
            string group = text[(open + 1)..];
            if (!group.StartsWith('@'))
            {
                var field = Regex.Match(group, @"(?:^|,)\s*(\w+)\s*:\s*([\w./-]*)$");
                return field.Success && rules.MetaKeysByName.GetValueOrDefault(field.Groups[1].Value) is
                    { CanonicalKey: "voice", Targets: var targets } && targets.HasFlag(EraKojoMetaTarget.Dialogue)
                    ? new(Kind.Voice, field.Groups[2].Value) : null;
            }
            text = group[(group.LastIndexOf('&') + 1)..].TrimStart();
        }

        if (!rules.TryMatchActionDirective(text, out var command, out var tail, out bool call) ||
            inline && !command.SupportsInline || !text.Any(char.IsWhiteSpace) && !call) return null;
        var slots = ErkVisualCodec.ResourceSlots(command.StageEffect);
        if (slots.IsEmpty) return null;
        if (call || command.ArgumentStyle == EraKojoArgumentStyle.Script)
        {
            var context = CallContext.Find(call ? text : $"action({tail}");
            if (context is not { } arg || arg.Argument >= slots.Length || call && !arg.IsDirective) return null;
            string typed = arg.CurrentArgument;
            if (typed.StartsWith('"')) typed = typed[1..];
            else if (typed.Length != 0) return null;
            return typed.All(IsKeyChar) ? new(slots[arg.Argument], typed, Script: true) : null;
        }
        if (command.ArgumentStyle != EraKojoArgumentStyle.Names) return null;
        string[] names = command.ReadLiteralArguments(tail);
        int index = names.Length - (char.IsWhiteSpace(text[^1]) ? 0 : 1);
        if ((uint)index >= (uint)slots.Length) return null;
        string current = index < names.Length ? names[index] : "";
        return current.All(IsKeyChar) ? new(slots[index], current, names.FirstOrDefault()) : null;
    }
}
