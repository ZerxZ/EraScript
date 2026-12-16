using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static List<EraStmt> ParseStatementsBlock(ParserState state, int minIndent, bool stopAtTopLevelSection, bool preset = false)
    {
        var stmts = new List<EraStmt>();
        var rules = state.KojoRules;
        using var scope = new LocalScope(state);
        int regionStart = 0;
        bool warnedUnreachable = false;

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;
            if (line.Indent < minIndent) break;
            bool directive = line.Trimmed.StartsWith('@');

            if (directive && IsFileTags(rules, line.Trimmed))
            {
                state.Diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                    "@FILE_TAGS 只能在文件开头声明一次，前面只允许注释和空行。", state.LineSpan(line)));
                state.Index++;
                continue;
            }

            if (stopAtTopLevelSection && line.Indent == 0)
            {
                if (TryStripKojoHeader(rules, line.Trimmed, out _) ||
                    TryStripTextHeader(rules, line.Trimmed, out _) ||
                    IsAlias(rules, line.Trimmed, out _) ||
                    TryReadState(rules, line.Trimmed, out _) ||
                    IsAttributeLine(line.Trimmed, rules, state.Catalog) ||
                    LooksLikeForbiddenConfigBlock(line.Trimmed, state.Catalog) ||
                    LooksLikeCodeDecl(line.Trimmed, rules, state.Catalog))
                {
                    break;
                }
            }

            if (preset && TryConsumePresetLine(state, line, stmts)) continue;

            if (directive && (IsElseLine(rules, line.Trimmed) ||
                TryStripElseIf(rules, line.Trimmed, out _) ||
                TryStripCaseLine(rules, line.Trimmed, out _)))
            {
                break;
            }

            if (state.Labels is { } labels && line.Indent == labels.Indent)
                labels.RootIndex = stmts.Count;
            if (directive && rules.TryStripDirective(line.Trimmed, EraKojoDirectiveKind.Label, out var label, allowEmptyTail: true))
            {
                if (state.Labels is null || state.Labels.Indent != line.Indent)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        "@LABEL 只能写在段落或片段正文的第一层。", state.LineSpan(line)));
                else state.Labels.Declare(label, state.LineSpan(line), state.Diagnostics);
                regionStart = stmts.Count;
                warnedUnreachable = false;
                state.Index++;
                continue;
            }

            if (directive && SkipMisplacedDeclaration(state, line)) continue;

            // 标签可能是另一条路线的入口。每段连续的不可达正文只标第一行。
            if (!warnedUnreachable && stmts.Count > regionStart && EndsBlock(stmts[^1]))
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA245", DiagnosticSeverity.Warning,
                    "前面的指令已离开当前块，这里的内容不会执行。", state.LineSpan(line)));
                warnedUnreachable = true;
            }

            // 只有 @ 开头的行可能命中指令目录。保留未知 @ 文本原有的台词回退。
            if (!directive || !TryParseStatementDirective(state, scope, stmts))
                ParseDialogue(state, stmts);
        }

        // Lua 要求 return 位于块末尾。保留提前退场后的原稿，供编辑器和翻译提取使用。
        for (int i = 0; i + 1 < stmts.Count; i++)
            if (stmts[i] is ReturnStmt or BreakStmt or ContinueStmt)
                stmts[i] = new BlockStmt([stmts[i]], stmts[i].Span);

        return stmts;
    }

    // 预设调用在这里完成绑定。单条演出通过检查后，继续走常规的指令解析。
    private static bool TryConsumePresetLine(ParserState state, SourceLine line, List<EraStmt> stmts)
    {
        var rules = state.KojoRules;
        if (TryStripCallLine(rules, line.Trimmed, out var nested))
        {
            if (ParseCallOrJump(state, nested, isJump: false) is ExprStmt
                { Expression: CallExpr { Callee: IdentExpr, IsOptional: false, TypeArguments: null } call } invocation &&
                call.Arguments.All(arg => IsScalarLiteral(arg.Value) ||
                    arg.Value is IdentExpr id && state.ParameterNames?.Contains(id.Name) == true))
                stmts.Add(invocation);
            else
                state.Diagnostics.Add(new EraDiagnostic("ERA242", DiagnosticSeverity.Error,
                    "组合预设请用 @CALL 预设名(形参或字面量)。", state.LineSpan(line)));
            return true;
        }

        if (EraInlineAction.ReadGroup(rules, line.Trimmed, state.ParameterNames) is not [_])
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA242", DiagnosticSeverity.Error,
                "@PRESET 每行只允许一条行内演出指令或 @CALL 其他预设。需要台词或逻辑请用 @FRAGMENT。",
                state.LineSpan(line)));
            state.Index++;
            return true;
        }

        return false;
    }

    private static bool SkipMisplacedDeclaration(ParserState state, SourceLine line)
    {
        var rules = state.KojoRules;
        var text = line.Trimmed;
        if (IsAlias(rules, text, out _))
        {
            if (line.Indent != 0) return Reject("@ALIAS 只能在文件顶层声明。");
            state.Index++;
            return true;
        }

        if (TryStripTextHeader(rules, text, out _))
            return Reject("@TEXT 只能在文件顶层声明。");
        if (rules.TryStripDirective(text, EraKojoDirectiveKind.Fragment, out _, allowEmptyTail: true) ||
            rules.TryStripDirective(text, EraKojoDirectiveKind.Preset, out _, allowEmptyTail: true))
            return Reject("@FRAGMENT 和 @PRESET 只能在文件顶层声明。");
        if (rules.TryStripDirective(text, EraKojoDirectiveKind.EventTags, out _, allowEmptyTail: true, extraDelimiter: '('))
            return Reject("@TAGS 只能写在 @KOJO 段头，例如 @TAGS(\"纯爱\", \"日常\")。");
        if (TryReadState(rules, text, out _))
            return Reject("@STATE 必须在文件开头、段落之外声明。", "ERA243");
        return false;

        bool Reject(string message, string code = "ERA100")
        {
            state.Diagnostics.Add(new(code, DiagnosticSeverity.Error, message, state.LineSpan(line)));
            state.Index++;
            return true;
        }
    }

    private static bool TryParseStatementDirective(ParserState state, LocalScope scope, List<EraStmt> stmts)
    {
        var line = state.Current;
        var rules = state.KojoRules;
        if (TryReadLocal(rules, line.Trimmed, out var declaration, out var source))
        {
            state.Index++;
            if (scope.Parse(line, declaration, source) is { } local) stmts.Add(local);
            return true;
        }

        if (TryStripIf(rules, line.Trimmed, out _))
        {
            var ifStmt = ParseIfBlock(state, line.Indent);
            if (ifStmt is not null) stmts.Add(ifStmt);
            return true;
        }

        if (TryStripMatchLine(rules, line.Trimmed, out _))
        {
            var matchStmt = ParseMatchBlock(state, line.Indent);
            if (matchStmt is not null) stmts.Add(matchStmt);
            return true;
        }

        if (IsRandomLine(rules, line.Trimmed))
        {
            stmts.AddRange(ParseRandomBlock(state, line.Indent));
            return true;
        }

        if (TryStripWhileLine(rules, line.Trimmed, out _))
        {
            var whileStmt = ParseWhileBlock(state, line.Indent);
            if (whileStmt is not null) stmts.Add(whileStmt);
            return true;
        }

        if (IsBreakLine(rules, line.Trimmed))
        {
            if (state.LoopDepth == 0)
                state.Diagnostics.Add(new EraDiagnostic("ERA240", DiagnosticSeverity.Error,
                    "@BREAK 只能在 @WHILE 循环中使用。", state.LineSpan(line)));
            stmts.Add(new BreakStmt(state.LineSpan(line)));
            state.Index++;
            return true;
        }

        if (IsContinueLine(rules, line.Trimmed))
        {
            if (state.LoopDepth == 0)
                state.Diagnostics.Add(new EraDiagnostic("ERA240", DiagnosticSeverity.Error,
                    "@CONTINUE 只能在 @WHILE 循环中使用。", state.LineSpan(line)));
            stmts.Add(new ContinueStmt(state.LineSpan(line)));
            state.Index++;
            return true;
        }

        if (TryStripCallLine(rules, line.Trimmed, out string callRest))
        {
            var callStmt = ParseCallOrJump(state, callRest, isJump: false);
            if (callStmt is not null) stmts.Add(callStmt);
            return true;
        }

        if (TryStripJumpLine(rules, line.Trimmed, out string jumpRest))
        {
            var jumpStmt = ParseCallOrJump(state, jumpRest, isJump: true);
            if (jumpStmt is not null) stmts.Add(jumpStmt);
            return true;
        }

        if (TryStripChoiceLine(rules, line.Trimmed, out _))
        {
            stmts.AddRange(ParseChoiceGroup(state, line.Indent));
            return true;
        }

        if (TryStripReturnLine(rules, line.Trimmed, out string returnExpr))
        {
            state.Index++;
            if (ParseSectionReturn(state, line, returnExpr) is { } result) stmts.Add(result);
            return true;
        }

        if (TryStripDoLine(rules, line.Trimmed, out string afterDo))
        {
            stmts.AddRange(ParseDoAction(state, afterDo));
            return true;
        }

        // 宿主演出指令由生成的目录决定。
        if (rules.TryMatchActionDirective(line.Trimmed, out var actionCmd, out string actionRest, out bool parenthesized))
        {
            var actionStmt = ParseActionCommand(state, actionCmd, actionRest, parenthesized);
            if (actionStmt is not null) stmts.Add(actionStmt);
            return true;
        }

        return false;
    }
}
