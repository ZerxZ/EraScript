using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static bool IsAlias(EraKojoCatalog rules, string line, out string declaration) =>
        rules.TryStripDirective(line, EraKojoDirectiveKind.SpeakerAlias, out declaration, allowEmptyTail: true);

    private static void ReadSpeakerAliases(ParserState state)
    {
        foreach (var line in state.Lines)
        {
            if (line.Indent != 0 || !IsAlias(state.KojoRules, line.Trimmed, out var declaration)) continue;
            string[] parts = declaration.Split('=', StringSplitOptions.TrimEntries);
            string[] target = parts.Length == 2 ? parts[1].Split('.') : [];
            string? error = null;
            if (target.Length is < 1 or > 2 || !IsSimpleIdent(parts[0]) || !target.All(IsSimpleIdent))
                error = "发言人别名写作 @ALIAS 店长 = aria 或 @ALIAS 店长 = aria.smile。";
            else if (parts[0] == "self" || parts[0] == target[0] ||
                state.Aliases.ContainsKey(target[0]) || state.Aliases.ContainsValue(parts[0]))
                error = "别名不能覆盖 self、指向自身或串联其他别名。";
            else if (!state.Aliases.TryAdd(parts[0], target[0]))
                error = $"发言人别名 {parts[0]} 重复声明。";
            else
            {
                state.AliasSites.Add(new(parts[0], NameSpan(state, line, declaration, parts[0]), Declaration: true));
                if (target.Length == 2) state.DefaultExpressions.Add(parts[0], target[1]);
            }
            if (error is not null)
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, error, state.LineSpan(line)));
        }
    }

    // 空字段表示沿用外层。没有外层时，省略角色绑定 self，省略表情取 normal。
    internal readonly record struct DialogueCue(string Speaker, string Expression)
    {
        internal DialogueCue Resolve(DialogueCue? parent, string self, IReadOnlyDictionary<string, string> aliases,
            IReadOnlyDictionary<string, string> expressions)
        {
            string actor = Speaker.Length > 0 ? CanonicalSpeaker(Speaker, aliases) : parent?.Speaker ?? self;
            if (Expression.Length > 0) return new(actor, Expression);
            // 合说跟随首位角色的默认表情。嵌套发言沿用已经解析好的外层表情。
            int comma = Speaker.IndexOf(',');
            string primary = comma < 0 ? Speaker : Speaker[..comma];
            return new(actor, parent?.Expression ?? expressions.GetValueOrDefault(primary, "normal"));
        }

        private static string CanonicalSpeaker(string speaker, IReadOnlyDictionary<string, string> aliases)
        {
            if (aliases.Count == 0) return speaker;
            if (!speaker.Contains(',')) return aliases.GetValueOrDefault(speaker, speaker);
            var group = speaker.Split(',');
            for (int i = 0; i < group.Length; i++)
                group[i] = aliases.GetValueOrDefault(group[i], group[i]);
            return string.Join(',', group);
        }
    }

    /// <summary>编译、可视化和语言服务共享的发言前缀。空正文代表一个缩进块。</summary>
    internal static bool TryReadDialogue(string line, bool inSpeakerBlock, out DialogueCue cue, out string text)
    {
        cue = new("", "");
        text = line;
        if (line.Length == 0 || line[0] == '>') return false;

        // 台词内的“时间：明早”等字样属于正文，只有 .表情: 可以覆盖当前角色的表情。
        if (inSpeakerBlock && line[0] != '.') return true;
        int pos = 0;
        while (pos < line.Length && IsIdentChar(line[pos])) pos++;
        string speaker = line[..pos];
        if (pos > 0 && !IsIdentStart(speaker[0])) return false;
        int separator = SkipSpaces(line, pos);
        if (pos > 0 && separator < line.Length && line[separator] is ',' or '，')
        {
            var names = new List<string> { speaker };
            while (separator < line.Length && line[separator] is ',' or '，')
            {
                int start = SkipSpaces(line, separator + 1);
                if (start >= line.Length || !IsIdentStart(line[start])) return false;
                pos = start + 1;
                while (pos < line.Length && IsIdentChar(line[pos])) pos++;
                names.Add(line[start..pos]);
                separator = SkipSpaces(line, pos);
            }
            speaker = string.Join(',', names);
        }
        string expression = "";
        if (pos < line.Length && line[pos] == '.')
        {
            int start = ++pos;
            while (pos < line.Length && IsIdentChar(line[pos])) pos++;
            expression = line[start..pos];
            if (!IsSimpleIdent(expression)) return inSpeakerBlock;
        }
        else if (pos == 0) return false;

        pos = SkipSpaces(line, pos);
        if (pos == line.Length || line[pos] is not (':' or '：') ||
            line.AsSpan(pos).StartsWith("://", StringComparison.Ordinal))
            return inSpeakerBlock;

        cue = new(speaker, expression);
        text = TextAfterSeparator(line, pos + 1);
        return true;
    }

    internal static string NarrationText(string text) =>
        text.StartsWith('>') ? TextAfterSeparator(text, 1) : text;

    private static void RecordSpeakerAliases(ParserState state, SourceLine line, string speakers)
    {
        if (state.Aliases.Count == 0 || speakers.Length == 0) return;
        if (!speakers.Contains(','))
        {
            if (state.Aliases.ContainsKey(speakers))
                state.AliasSites.Add(new(speakers, NameSpan(state, line, line.Trimmed, speakers)));
            return;
        }

        // 合说前缀已去除空格并统一了逗号，源码列应从原始发言人列表读取。
        int offset = 0;
        foreach (string speaker in speakers.Split(','))
        {
            int start = line.Raw.IndexOf(speaker, offset, StringComparison.Ordinal);
            if (start < 0) break;
            if (state.Aliases.ContainsKey(speaker))
                state.AliasSites.Add(new(speaker, new(state.FilePath, line.LineNumber, start + 1, speaker.Length)));
            offset = start + speaker.Length;
        }
    }

    private static void ParseDialogue(ParserState state, List<EraStmt> statements)
    {
        var line = state.Current;
        var span = state.LineSpan(line);
        state.Index++;
        var parent = state.SpeakerBlock;
        bool dialogue = TryReadDialogue(line.Trimmed, parent.HasValue, out var cue, out var text);
        EraExpr callee;
        string? group = null;
        if (dialogue)
        {
            RecordSpeakerAliases(state, line, cue.Speaker);
            var voice = cue.Resolve(parent, "self", state.Aliases, state.DefaultExpressions);
            if (cue.Speaker.Contains(','))
            {
                var ids = voice.Speaker.Split(',');
                if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        "同一句合说不能重复指定同一角色。", span));
            }
            if (text.Length == 0)
            {
                // 使用原始行逐句编译。缩进只限定说话人，不创建函数，也不在块结束时返回。
                state.SpeakerBlock = voice;
                var body = ParseStatementsBlock(state, minIndent: line.Indent + 1, stopAtTopLevelSection: false);
                state.SpeakerBlock = parent;
                if (body.Count == 0)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        "发言人后需要缩进的台词，或在冒号后直接写台词。", span));
                // Lua 也要限制发言块内声明的剧本变量，否则同名变量会覆盖块外的引用。
                if (DeclaresLocal(state, body))
                    statements.Add(new BlockStmt(body, span));
                else statements.AddRange(body);
                return;
            }

            int comma = voice.Speaker.IndexOf(',');
            if (comma >= 0) group = voice.Speaker;
            string primary = comma < 0 ? voice.Speaker : voice.Speaker[..comma];
            callee = new MemberExpr(new IdentExpr(primary, span), voice.Expression, false, span);
        }
        else
        {
            text = NarrationText(text);
            callee = new IdentExpr("nar", span);
        }

        var metadata = dialogue ? ReadDialogueOptions(state, ref text, span) : null;
        if (group is not null) metadata = KojoSpeakerGroup.Attach(metadata, group, span);
        if (text.Contains("[@", StringComparison.Ordinal)) CheckInlineActions(state, line, text, span);
        var argument = new EraCallArg(null, BuildErkTextExpr(text, span, state), span);
        EraCallArg[] arguments = metadata is null ? [argument] : [argument, new(null, metadata, span)];
        statements.Add(new ExprStmt(new CallExpr(callee, arguments, false, span), span));
    }

    private static bool DeclaresLocal(ParserState state, List<EraStmt> body) =>
        state.LocalSites.Count > 0 && body.Any(stmt =>
            stmt is VarDeclStmt && state.LocalSites.Any(site => site.Span.Line == stmt.Span.Line));

    private static void CheckInlineActions(ParserState state, SourceLine line, string text, SourceSpan span)
    {
        int offset = line.Raw.IndexOf(text, StringComparison.Ordinal);
        EraInlineAction.Project(text, state.KojoRules, error: (index, message) =>
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, message,
                offset < 0 ? span : new SourceSpan(state.FilePath, line.LineNumber, offset + index + 1, 2))),
            parameters: state.ParameterNames);
    }
}
