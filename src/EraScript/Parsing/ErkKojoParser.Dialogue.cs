using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    // 空字段表示沿用外层。没有外层时，省略角色绑定 self，省略表情取 normal。
    internal readonly record struct DialogueCue(string Speaker, string Expression)
    {
        internal DialogueCue Resolve(DialogueCue? parent, string self) => new(
            Speaker.Length > 0 ? Speaker : parent?.Speaker ?? self,
            Expression.Length > 0 ? Expression : parent?.Expression ?? "normal");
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
        text = TrimLeadingSingleSpace(line[(pos + 1)..]);
        return true;
    }

    internal static string NarrationText(string text) =>
        text.StartsWith('>') ? TrimLeadingSingleSpace(text[1..]) : text;

    private static void ParseDialogue(ParserState state, List<EraStmt> statements)
    {
        var line = state.Current;
        var span = state.LineSpan(line);
        state.Index++;
        var parent = state.SpeakerBlock;
        bool dialogue = TryReadDialogue(line.Trimmed, parent.HasValue, out var cue, out var text);
        EraExpr callee;
        if (dialogue)
        {
            var voice = cue.Resolve(parent, "self");
            if (text.Length == 0)
            {
                // 使用原始行逐句编译。缩进只限定说话人，不创建函数，也不在块结束时返回。
                state.SpeakerBlock = voice;
                var body = ParseStatementsBlock(state, minIndent: line.Indent + 1, stopAtTopLevelSection: false);
                state.SpeakerBlock = parent;
                if (body.Count == 0)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        "发言人后需要缩进的台词，或在冒号后直接写台词。", span));
                statements.AddRange(body);
                return;
            }

            callee = new MemberExpr(new IdentExpr(voice.Speaker, span), voice.Expression, false, span);
        }
        else
        {
            text = NarrationText(text);
            callee = new IdentExpr("nar", span);
        }

        var metadata = dialogue ? ReadDialogueOptions(state, ref text, span) : null;
        var argument = new EraCallArg(null, BuildErkTextExpr(text, span, state), span);
        EraCallArg[] arguments = metadata is null ? [argument] : [argument, new(null, metadata, span)];
        statements.Add(new ExprStmt(new CallExpr(callee, arguments, false, span), span));
    }
}
