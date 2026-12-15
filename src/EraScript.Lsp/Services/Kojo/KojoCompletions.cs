using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services.Scripting;
using EraScript.Parsing;
using static EraScript.Lsp.Services.LspPresentation;

namespace EraScript.Lsp.Services.Kojo;

internal sealed class KojoCompletions(EraLspWorkspace workspace, ScriptCompletions script)
{
    private readonly KojoStageCompletions _stage = new(workspace);

    private static IEnumerable<LspCompletionItem> LocalItems(AnalyzedDocument doc, LspPosition pos) =>
        (doc.CompileResult.Ast?.KojoLocals ?? []).Where(site => site.VisibleAt(pos.Line + 1))
            .OrderByDescending(site => site.Span.Line).DistinctBy(site => site.Name)
            .Select(site => new LspCompletionItem(site.Name, LspCompletionItemKind.Variable,
                site.IsStoryState ? "跨章节状态 @STATE" : $"剧本局部变量，第 {site.Span.Line} 行", SortText: "0_" + site.Name));

    private LspCompletionList CompleteExpression(AnalyzedDocument doc, LspPosition pos, string expression)
    {
        var result = script.Complete(doc, pos, expression);
        if (Regex.IsMatch(expression, @"\.[\p{L}\p{Nd}_]*$")) return result;
        return new(result.IsIncomplete, LocalItems(doc, pos).Concat(result.Items).DistinctBy(item => item.Label).ToArray());
    }

    // 输入台词时空格很常见，只有明确的参数位置才弹出菜单。
    internal LspCompletionList AfterSpace(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        var rules = doc.Catalog.KojoCatalog;
        string text = prefix.TrimStart();
        if (rules.TryStripDirective(text, EraKojoDirectiveKind.SectionCall, out var call, allowEmptyTail: true) && call.Length == 0 ||
            rules.TryStripDirective(text, EraKojoDirectiveKind.SectionJump, out var jump, allowEmptyTail: true) && jump.Length == 0 ||
            rules.TryStripDirective(text, EraKojoDirectiveKind.LocalAssignment, out var left, allowEmptyTail: true) && left.Length == 0)
            return Complete(doc, pos, prefix);
        return _stage.Complete(doc, pos, prefix) ?? new(false, []);
    }

    internal LspCompletionList Complete(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        string trimmedPrefix = prefix.TrimStart();
        var kojo = doc.Catalog.KojoCatalog;
        if (Regex.IsMatch(trimmedPrefix, @"^@[\p{L}\p{Nd}_]*$"))
            return new(false, Directives(kojo, hasAt: true, trimmedPrefix[1..]).ToList());

        if (kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.SectionJump, out var target) && target.StartsWith('#'))
            return new(false, KojoLabelSymbols.Declarations(doc, pos.Line).Select(item =>
                new LspCompletionItem("#" + item.Name, LspCompletionItemKind.Variable,
                    $"段内标签，第 {item.Span.Line} 行", InsertText: item.Name)).ToList());

        if (_stage.Complete(doc, pos, prefix) is { } stage) return stage;

        int inlineStart = prefix.LastIndexOf("[@", StringComparison.Ordinal);
        if (inlineStart >= 0 && inlineStart > prefix.LastIndexOf(']') &&
            (inlineStart == 0 || prefix[inlineStart - 1] != '\\') && !trimmedPrefix.StartsWith('@'))
        {
            var commands = kojo.Commands.Where(command => command.SupportsInline).Select(command =>
            {
                string insert = command.SnippetWithoutAt.Length == 0 ? command.DirectiveName! : command.SnippetWithoutAt;
                if (!doc.Lines[pos.Line].AsSpan(pos.Character).StartsWith("]")) insert += "]";
                return new LspCompletionItem("@" + command.DirectiveName, LspCompletionItemKind.Keyword,
                    command.Detail, MakeDoc(command.Documentation), insert, LspInsertTextFormat.Snippet);
            });
            return new(false, commands.ToList());
        }

        if (kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.LocalAssignment, out var left, allowEmptyTail: true)
            && !left.Contains('='))
            return new(false, LocalItems(doc, pos).ToArray());

        if ((kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.SectionCall, out var transfer, allowEmptyTail: true) ||
             kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.SectionJump, out transfer, allowEmptyTail: true)) &&
            transfer.All(c => char.IsLetterOrDigit(c) || c == '_'))
            return SectionTargets(doc, pos, transfer);

        if (ErkKojoParser.TryStripCaseLine(kojo, trimmedPrefix, out string caseHeader) &&
            Regex.IsMatch(caseHeader, @"^\[(?:.*,)?\s*[\p{L}_]*$") &&
            IsRandomCase(doc, pos.Line))
            return MetaItems(kojo.MetaKeys.Where(m => (m.Targets & EraKojoMetaTarget.RandomCase) != 0)
                .DistinctBy(m => m.CanonicalKey));

        if (kojo.TryStripScriptTailPrefix(trimmedPrefix, out string scriptPrefix))
            return CompleteExpression(doc, pos, scriptPrefix);

        if (IsInsideMultilineDoBlock(kojo, doc.Lines, pos.Line))
            return script.Complete(doc, pos, prefix);

        if (KojoTextSymbols.Complete(doc, pos, prefix) is { } texts) return texts;

        if (kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.SpeakerAlias, out var assignment)
            && assignment.Contains('='))
            trimmedPrefix = assignment[(assignment.IndexOf('=') + 1)..].TrimStart();

        if (Regex.IsMatch(trimmedPrefix, @"^(?:[\p{L}_][\p{L}\p{Nd}_]*(?:\s*[,，]\s*[\p{L}_][\p{L}\p{Nd}_]*)*)?\.[\p{L}\p{Nd}_]*$"))
        {
            string speaker = trimmedPrefix[..trimmedPrefix.IndexOf('.')];
            if (speaker.Length == 0) speaker = KojoSymbols.EnclosingSpeaker(doc, pos.Line) ?? "";
            var expressions = KojoSymbols.Expressions(doc, speaker);
            var items = expressions.OrderBy(e => e, StringComparer.Ordinal).Select(expr => new LspCompletionItem(
                expr,
                LspCompletionItemKind.EnumMember,
                "角色表情",
                MakeDoc($"使用表情 `{expr}` 发言。"),
                SortText: "0_" + expr)).ToList();
            return new LspCompletionList(false, items);
        }

        var expression = Regex.Match(prefix, @"\[([\p{L}_][\p{L}\p{Nd}_]*)\s*:([^\],]*)$");
        if (expression.Success &&
            kojo.MetaKeysByName.TryGetValue(expression.Groups[1].Value, out var meta) && meta.ValueIsExpression)
            return CompleteExpression(doc, pos, expression.Groups[2].Value);

        // @CHOICE 尾随元数据键补全（由 [EraKojoMetaKey] 源生成表驱动，支持宿主自定义元数据键）
        if (kojo.TryStripDirective(trimmedPrefix, EraKojoDirectiveKind.ChoiceItem, out _) && prefix.Contains('['))
            return MetaItems(kojo.MetaKeys.Where(m =>
                m.IncludeInChoiceCompletions && (m.Targets & EraKojoMetaTarget.Choice) != 0));

        if (CallContext.Find(trimmedPrefix) is { IsDirective: true } call &&
            KojoSymbols.Hook(kojo, call.Name) is { } matchedHook)
        {
            var hookParams = matchedHook.Parameters
                .Where(p => p.PositionalIndex < 0)
                .Select(p => new LspCompletionItem(
                    p.DirectiveKey,
                    LspCompletionItemKind.Property,
                    p.Detail,
                    MakeDoc(p.Documentation),
                    p.Snippet,
                    LspInsertTextFormat.Snippet))
                .ToList();
            if (hookParams.Count > 0)
            {
                return new LspCompletionList(false, hookParams);
            }
        }

        // 对话/旁白内的 {placeholder} 插值补全
        if (Regex.IsMatch(prefix, @"\{[\p{L}\p{Nd}_.]*$"))
        {
            var phItems = new List<LspCompletionItem>
            {
                new("player", LspCompletionItemKind.Variable, "玩家称呼", MakeDoc("当前玩家角色显示名。"), SortText: "0_player"),
                new("self", LspCompletionItemKind.Variable, "当前口上角色", MakeDoc("当前口上绑定角色。"), SortText: "0_self"),
                new("target", LspCompletionItemKind.Variable, "当前交互目标", MakeDoc("当前交互目标角色。"), SortText: "0_target"),
                new("world.day", LspCompletionItemKind.Property, "当前天数", SortText: "1_world.day"),
                new("world.dp", LspCompletionItemKind.Property, "当前世界点数", SortText: "1_world.dp"),
                new("world.location", LspCompletionItemKind.Property, "当前地点", SortText: "1_world.location"),
            };
            foreach (var (key, info) in workspace.Characters)
            {
                phItems.Add(new LspCompletionItem(key, LspCompletionItemKind.Variable, info.DisplayName ?? key, MakeDoc(FormatErcEntityDoc(info)), SortText: "0_" + key));
            }

            var section = doc.CompileResult.Ast?.Declarations.OfType<FunctionDecl>()
                .LastOrDefault(fn => fn.Span.Line <= pos.Line);
            if (section is not null && section.Span.Line > 0 && section.Span.Line <= doc.Lines.Length &&
                ErkKojoParser.ReadSectionHeader(kojo, doc.Lines[section.Span.Line - 1].Trim(), out var header) is null &&
                header.Parameters is not null)
            {
                foreach (var parameter in section.Parameters)
                {
                    phItems.RemoveAll(item => item.Label == parameter.Name);
                    phItems.Add(new(parameter.Name, LspCompletionItemKind.Variable,
                        $"段落 {section.Name} 的参数", SortText: "0_" + parameter.Name));
                }
            }

            return new(false, LocalItems(doc, pos).Concat(phItems).DistinctBy(item => item.Label).ToArray());
        }

        // 与节奏标签共享方括号，只有角色正文后、与正文用空白分隔的尾块接受台词参数。
        int open = prefix.LastIndexOf('[');
        if (open >= 0 && open > prefix.LastIndexOf(']'))
        {
            string pending = prefix[(open + 1)..];
            var items = new List<LspCompletionItem>();
            if (Regex.IsMatch(pending, @"^[A-Za-z0-9_=\->]*$"))
                items.AddRange(kojo.PacingTags.Where(tag => tag.IncludeInCompletions).Select(tag =>
                    new LspCompletionItem(tag.Label, LspCompletionItemKind.Keyword, tag.Detail,
                        MakeDoc(tag.Documentation), tag.InsertText,
                        tag.IsSnippet ? LspInsertTextFormat.Snippet : LspInsertTextFormat.PlainText,
                        FilterText: tag.Label)));

            if (open > 0 && char.IsWhiteSpace(prefix[open - 1]) && !trimmedPrefix.StartsWith('@') &&
                ErkKojoParser.TryReadDialogue(prefix[..open].Trim(), KojoSymbols.EnclosingSpeaker(doc, pos.Line) != null,
                    out _, out var body) && body.Length > 0)
            {
                var fields = pending.Split(',');
                if (!fields[^1].Contains(':'))
                {
                    var existing = fields.Select(field => field.Split(':')[0].Trim()).ToHashSet(StringComparer.Ordinal);
                    items.AddRange(kojo.MetaKeys
                        .Where(key => key.Targets.HasFlag(EraKojoMetaTarget.Dialogue) && !existing.Contains(key.Name))
                        .Select(key => new LspCompletionItem(key.Name, LspCompletionItemKind.Property, key.Detail,
                            MakeDoc(key.Documentation), key.Snippet, LspInsertTextFormat.Snippet)));
                }
            }

            if (items.Count > 0) return new(false, items);
        }

        return LineStart(doc, KojoSymbols.EnclosingSpeaker(doc, pos.Line));
    }

    private static LspCompletionList MetaItems(IEnumerable<EraKojoMetaKeyDescriptor> keys) =>
        new(false, keys.Select(m => new LspCompletionItem(m.Name, LspCompletionItemKind.Property,
            m.Detail, MakeDoc(m.Documentation), m.Snippet, LspInsertTextFormat.Snippet)).ToList());

    private static bool IsRandomCase(AnalyzedDocument doc, int line)
    {
        int indent = ErkKojoParser.MeasureIndent(doc.Lines[line]);
        for (int i = line - 1; i >= 0; i--)
        {
            string text = doc.Lines[i].Trim();
            if (text.Length == 0 || text.StartsWith("//", StringComparison.Ordinal) ||
                ErkKojoParser.MeasureIndent(doc.Lines[i]) >= indent) continue;
            return doc.Catalog.KojoCatalog.TryStripDirective(text, EraKojoDirectiveKind.RandomBlock,
                out _, allowEmptyTail: true);
        }
        return false;
    }

    private LspCompletionList SectionTargets(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        if (doc.CompileResult.Ast is not { } ast) return CompleteExpression(doc, pos, prefix);
        var scope = ast.Declarations.OfType<FunctionDecl>().LastOrDefault(f => f.Span.Line <= pos.Line);
        bool inPreset = scope?.IsPreset == true;
        var items = new List<LspCompletionItem>();
        foreach (var (function, module) in KojoSectionSymbols.Targets(doc, ast, scope))
        {
            string kind = function.IsPreset ? "@PRESET" : function.IsFragment ? "@FRAGMENT" : "@KOJO";
            string source = module == null ? "" : " · " + module;
            string args = string.Join(", ", function.Parameters.Select(p => p.Name + (p.DefaultValue != null ? "?" : "")));
            items.Add(new(function.Name, LspCompletionItemKind.Function, $"{kind} {function.Name}({args}){source}",
                SortText: "0_" + function.Name));
        }
        if (!inPreset) items.AddRange(CompleteExpression(doc, pos, prefix).Items);
        return new(false, items.DistinctBy(item => item.Label).ToArray());
    }

    private static (string Example, string Placeholder) SpeakerChoice(IReadOnlySet<string> allowed)
    {
        var expressions = allowed.OrderBy(e => e == "smile" ? 0 : 1)
            .ThenBy(e => e, StringComparer.Ordinal).ToArray();
        if (expressions.Length == 0) return ("expression", "$1");
        return (expressions[0], "${1|" + string.Join(",", expressions) + "|}");
    }

    private LspCompletionList LineStart(AnalyzedDocument doc, string? speaker)
    {
        var defaults = KojoSymbols.Expressions(doc, speaker ?? "");
        var (example, choice) = SpeakerChoice(defaults);
        var list = new List<LspCompletionItem>();
        if (speaker is null)
        {
            if (doc.CompileResult.Ast is { } ast)
                foreach (var (alias, actor) in ast.KojoSpeakerAliases)
                    list.Add(new LspCompletionItem(alias, LspCompletionItemKind.Variable, $"发言人别名 → {actor}",
                        MakeDoc($"使用 {actor} 的表情和角色绑定。"), $"{alias}: $0",
                        LspInsertTextFormat.Snippet, SortText: "0_" + alias));
            foreach (var (key, info) in workspace.Characters)
            {
                var allowed = KojoSymbols.Expressions(doc, key);
                string placeholder = ReferenceEquals(defaults, allowed) ? choice : SpeakerChoice(allowed).Placeholder;
                list.Add(new LspCompletionItem(
                    key,
                    LspCompletionItemKind.Variable,
                    info.DisplayName is not null ? $"角色：{info.DisplayName}" : "角色",
                    MakeDoc(FormatErcEntityDoc(info)),
                    $"{key}.{placeholder}: $0",
                    LspInsertTextFormat.Snippet,
                    SortText: "0_" + key));
                list.Add(new LspCompletionItem(
                    key + ":",
                    LspCompletionItemKind.Snippet,
                    "连续发言",
                    MakeDoc("每个缩进行单独发言。省略表情时使用 normal，可用 .表情: 临时切换。"),
                    key + ":\n    ${1:第一句}\n    $0",
                    LspInsertTextFormat.Snippet,
                    SortText: "0_" + key + "_block"));
            }
        }

        list.Add(new LspCompletionItem(
            $".{example}: ...",
            LspCompletionItemKind.Snippet,
            "使用当前绑定角色表情发言",
            MakeDoc(speaker is null ? "省略角色名时自动绑定为当前目录角色（`self`）。" : "只修改本句表情，下一句沿用发言块的表情。"),
            $".{choice}: $0",
            LspInsertTextFormat.Snippet,
            SortText: "0__expr"));

        list.AddRange(Directives(doc.Catalog.KojoCatalog, hasAt: false));
        return new(false, list);
    }

    private static IEnumerable<LspCompletionItem> Directives(EraKojoCatalog catalog, bool hasAt, string typed = "")
    {
        int index = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, detail, documentation, snippet, aliases) in VisibleDirectives(catalog))
        {
            if (seen.Add(name)) yield return Create(name, snippet);
            if (typed.Length == 0) continue;
            foreach (string alias in aliases)
                if (alias.StartsWith(typed, StringComparison.Ordinal) && seen.Add(alias))
                    yield return Create(alias, AliasSnippet(snippet, name, alias));

            LspCompletionItem Create(string spelling, string insert)
            {
                string label = "@" + spelling;
                return new(label, LspCompletionItemKind.Keyword, detail, MakeDoc(documentation),
                    hasAt ? insert : "@" + insert, LspInsertTextFormat.Snippet,
                    SortText: $"{(hasAt ? 0 : 1)}_{index++:D3}_{label}", FilterText: hasAt ? label : null);
            }
        }
    }

    private static IEnumerable<(string Name, string Detail, string Documentation, string Snippet, IReadOnlyList<string> Aliases)> VisibleDirectives(
        EraKojoCatalog catalog)
    {
        foreach (var c in catalog.ControlDirectives.Where(c => c.Kind == EraKojoDirectiveKind.SectionHeader))
            yield return (c.Name, c.Detail, c.Documentation, c.SnippetWithoutAt, c.Aliases);
        foreach (var h in catalog.Hooks.Where(h => h.IncludeInKojoCompletions))
            yield return (h.DirectiveName, h.Detail, h.Documentation, h.SnippetWithoutAt, h.Aliases);
        foreach (var c in catalog.ControlDirectives.Where(c => c.Kind != EraKojoDirectiveKind.SectionHeader))
            yield return (c.Name, c.Detail, c.Documentation, c.SnippetWithoutAt, c.Aliases);
        foreach (var a in catalog.Commands)
            if (a.ExposeDirective && !string.IsNullOrWhiteSpace(a.DirectiveName))
                yield return (a.DirectiveName, a.Detail, a.Documentation, a.SnippetWithoutAt, a.Aliases);
    }

    private static bool IsInsideMultilineDoBlock(EraKojoCatalog catalog, string[] lines, int cursorLine)
    {
        int depth = 0;
        bool insideDo = false;
        for (int i = 0; i <= Math.Min(cursorLine, lines.Length - 1); i++)
        {
            string trimmed = lines[i].Trim();
            if (!insideDo && catalog.TryStripDirective(trimmed, EraKojoDirectiveKind.DoAction, out var tail, extraDelimiter: '{') &&
                tail.StartsWith('{'))
            {
                insideDo = true;
                depth = 0;
            }

            if (insideDo)
            {
                foreach (char c in lines[i])
                {
                    if (c == '{') depth++;
                    else if (c == '}') depth--;
                }

                if (i < cursorLine && depth <= 0) insideDo = false;
            }
        }

        return insideDo && depth > 0;
    }
}
