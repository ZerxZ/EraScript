using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Parsing;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>按输入的名称查询口上指令，保留别名和当前钩子的参数语义。</summary>
internal static class KojoSymbols
{
    internal static KojoAliasSite? AliasAt(AnalyzedDocument doc, LspPosition pos) =>
        doc.CompileResult.Ast?.KojoAliases.FirstOrDefault(site => site.Span.Line == pos.Line + 1 &&
            pos.Character >= site.Span.Column - 1 && pos.Character < site.Span.Column + site.Name.Length);

    internal static LspRange AliasRange(KojoAliasSite site)
    {
        int line = site.Span.Line - 1, column = site.Span.Column - 1;
        return new(new(line, column), new(line, column + site.Name.Length));
    }

    // 补全请求可能只包含一个点。按缩进回看外层发言块，不依赖当前行能否完整编译。
    internal static string? EnclosingSpeaker(AnalyzedDocument doc, int line)
    {
        if ((uint)line >= (uint)doc.Lines.Length) return null;
        int indent = ErkKojoParser.MeasureIndent(doc.Lines[line]);
        string? speaker = null;
        for (int i = line - 1; i >= 0 && indent > 0; i--)
        {
            string raw = doc.Lines[i];
            int parent = ErkKojoParser.MeasureIndent(raw);
            if (parent >= indent) continue;
            string text = raw.Trim();
            if (text.Length == 0 || text.StartsWith("//", StringComparison.Ordinal)) continue;
            indent = parent;
            if (!ErkKojoParser.TryReadDialogue(text, false, out var cue, out var body) || body.Length != 0)
                continue;
            if (cue.Speaker.Length > 0) return cue.Speaker;
            speaker = "";
        }
        return speaker;
    }


    internal static IReadOnlySet<string> Expressions(AnalyzedDocument doc, string speaker)
    {
        var catalog = doc.Catalog;
        var aliases = doc.CompileResult.Ast?.KojoSpeakerAliases;
        IReadOnlySet<string> Allowed(string name) =>
            catalog.Globals.GetValueOrDefault(aliases?.GetValueOrDefault(name) ?? name) is HostObjectType { IsCharacter: true, AllowedExpressions: { } expressions }
                ? expressions : catalog.DefaultExpressions;

        if (speaker.Length == 0) return Allowed("self");
        string[] actors = speaker.Split([',', '，'], StringSplitOptions.TrimEntries);
        if (actors.Length == 1) return Allowed(actors[0]);
        var shared = new HashSet<string>(Allowed(actors[0]), StringComparer.Ordinal);
        foreach (string actor in actors.Skip(1)) shared.IntersectWith(Allowed(actor));
        return shared;
    }

    internal static EraKojoHookDescriptor? Hook(EraKojoCatalog catalog, string name) =>
        catalog.HooksByDirectiveOrAlias.GetValueOrDefault(name) ?? catalog.HooksByCanonical.GetValueOrDefault(name);

    internal static CallSignature? Signature(EraKojoCatalog catalog, string name)
    {
        if (catalog.ControlsByName.TryGetValue(name, out var control) &&
            control.Kind is EraKojoDirectiveKind.EventTags or EraKojoDirectiveKind.FileTags)
            return new("@" + name, Parsing.ContentTagSyntax.Signature, control.Documentation);
        if (Hook(catalog, name) is { } hook)
            return new("@" + name, hook.Signature, hook.Documentation,
                hook.Parameters.Select(p => p.Documentation).ToArray());

        return catalog.ActionsByDirectiveOrAlias.TryGetValue(name, out var action)
            ? new("@" + name, action.Signature, action.Documentation) : null;
    }

    internal static LspSignatureHelp? UnparenthesizedAction(EraKojoCatalog catalog, string prefix)
    {
        string text = prefix.TrimStart();
        if (!catalog.TryMatchActionDirective(text, out var action, out string arguments, out bool parenthesized)
            || parenthesized) return null;

        int separator = 1;
        while (separator < text.Length && !char.IsWhiteSpace(text[separator])) separator++;
        if (separator == text.Length) return null;
        var signature = new CallSignature(text[..separator], action.Signature, action.Documentation);
        int index = action.ArgumentStyle switch
        {
            EraKojoArgumentStyle.Text => 0,
            EraKojoArgumentStyle.Names => Math.Max(0, action.ReadLiteralArguments(arguments).Length -
                (char.IsWhiteSpace(text[^1]) ? 0 : 1)),
            _ => CallContext.ArgumentIndex(arguments),
        };
        return signature.ToHelp(index);
    }

    internal static LspHover? GetHover(AnalyzedDocument doc, string line, string word, LspRange range)
    {
        var catalog = doc.Catalog.KojoCatalog;
        int start = range.Start.Character;
        string after = line[range.End.Character..].TrimStart();
        if (start > 0 && line[start - 1] == '@')
        {
            var directiveRange = new LspRange(new(range.Start.Line, start - 1), range.End);
            // @KOJO 既可引导段落，也可作为带括号的钩子。
            if (catalog.ControlsByName.TryGetValue(word, out var control) &&
                !(after.StartsWith('(') && Hook(catalog, word) is not null))
                return Hover("erakojo", "@" + word, control.Documentation, directiveRange);
            if (Signature(catalog, word) is not { } signature) return null;
            string? help = signature.Documentation;
            if (catalog.ActionsByDirectiveOrAlias.TryGetValue(word, out var action))
                help += $"\n\n*去糖目标函数：`{action.FunctionName}`*";
            return Hover("erakojo", signature.Name + signature.Type, help, directiveRange);
        }

        if (doc.FileKind != EraFileKind.Kojo) return null;
        if (start > 0 && line[start - 1] == '.' && (after.StartsWith(':') || after.StartsWith('：')))
        {
            string speaker = line[..(start - 1)].Trim();
            if (speaker.Length == 0) speaker = EnclosingSpeaker(doc, range.Start.Line) ?? "";
            if (Expressions(doc, speaker).Contains(word))
                return Hover("erakojo", "(expression) " + word, "已注册的角色立绘表情。", range);
        }

        if (!after.StartsWith(':')) return null;
        if (CallContext.Find(line[..start]) is { IsDirective: true } call && Hook(catalog, call.Name) is { } hook)
        {
            var parameter = hook.Parameters.FirstOrDefault(p => p.DirectiveKey == word || p.CanonicalKey == word);
            return parameter is null ? null :
                Hover("erakojo", $"{word}: {parameter.ValueType}", parameter.Documentation, range);
        }

        if (catalog.MetaKeysByName.TryGetValue(word, out var meta))
            return Hover("erakojo", $"[{meta.Name}: ...]", meta.Documentation, range);

        return null;
    }
}
