using System.Text;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Lexing;
using EraScript.Semantics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static EraExpr? ParseCondition(ParserState state, SourceLine line, string text, string directive)
    {
        if (text.Length == 0)
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA241", DiagnosticSeverity.Error,
                $"{directive} 缺少布尔条件。", state.LineSpan(line)));
            return null;
        }
        int offset = line.Raw.LastIndexOf(text, StringComparison.Ordinal);
        var (expr, errors) = EraParser.ParseExpressionSnippet(new string(' ', Math.Max(0, offset)) + text,
            state.FilePath, line.LineNumber);
        state.Diagnostics.AddRange(errors);
        if (expr != null) state.Conditions.Add(new(directive, expr, expr.Span));
        return expr;
    }

    private static IfStmt? ParseIfBlock(ParserState state, int baseIndent, string? elseIf = null)
    {
        var rules = state.KojoRules;
        var ifLine = state.Current;
        var span = state.LineSpan(ifLine);
        state.Index++;

        string condText = elseIf ?? "";
        if (elseIf == null) TryStripIf(rules, ifLine.Trimmed, out condText);
        if (condText.EndsWith(':'))
        {
            condText = condText[..^1].Trim();
        }

        var condExpr = ParseCondition(state, ifLine, condText, elseIf == null ? "@IF" : "@ELSEIF");

        // 条件表达式解析出错时仍继续吞并缩进体与配对的 @ELSEIF/@ELSE，避免孤立分支与卡死
        var thenStmts = ParseIndentedBody(state, baseIndent);
        var thenBlock = new BlockStmt(thenStmts, span);

        EraStmt? elseBranch = null;
        SkipBlankAndComments(state);
        if (!state.Eof && state.Current.Indent == baseIndent)
        {
            if (TryStripElseIf(rules, state.Current.Trimmed, out string elseIfCond))
            {
                elseBranch = ParseIfBlock(state, baseIndent, elseIfCond);
            }
            else if (IsElseLine(rules, state.Current.Trimmed))
            {
                var elseLine = state.Current;
                var elseSpan = state.LineSpan(elseLine);
                state.Index++;
                var elseStmts = ParseIndentedBody(state, baseIndent);
                elseBranch = new BlockStmt(elseStmts, elseSpan);
            }
        }

        return condExpr is null ? null : new IfStmt(condExpr, thenBlock, elseBranch, span);
    }

    private static SwitchStmt? ParseMatchBlock(ParserState state, int baseIndent)
    {
        var rules = state.KojoRules;
        var matchLine = state.Current;
        var span = state.LineSpan(matchLine);
        state.Index++;

        TryStripMatchLine(rules, matchLine.Trimmed, out string rest);
        bool isComplete = false;
        if (rest.StartsWith("#complete", StringComparison.Ordinal))
        {
            isComplete = true;
            rest = rest["#complete".Length..].Trim();
        }

        if (rest.EndsWith(':')) rest = rest[..^1].Trim();

        var (subjectExpr, subjDiags) = EraParser.ParseExpressionSnippet(
            rest,
            state.FilePath,
            matchLine.LineNumber);
        state.Diagnostics.AddRange(subjDiags);

        var cases = new List<SwitchCaseBranch>();
        SkipBlankAndComments(state);
        if (state.Eof || state.Current.Indent <= baseIndent)
        {
            return subjectExpr is null ? null : new SwitchStmt(subjectExpr, isComplete, cases, span);
        }

        int caseIndent = state.Current.Indent;
        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof || state.Current.Indent < caseIndent) break;

            var cl = state.Current;
            if (cl.Indent != caseIndent || !TryStripCaseLine(rules, cl.Trimmed, out string caseRest)) break;

            var caseSpan = state.LineSpan(cl);
            state.Index++;

            string cleanCase = caseRest.TrimEnd(':').Trim();
            // 支持 @CASE pat WHEN guard 或 @CASE pat [WHEN: guard]
            string? guardStr = null;
            if (cleanCase.EndsWith(']'))
            {
                int ob = FindMatchingOpeningBracketFromEnd(cleanCase);
                if (ob > 0 && char.IsWhiteSpace(cleanCase[ob - 1]))
                {
                    string inside = cleanCase[(ob + 1)..^1].Trim();
                    int colonIdx = inside.IndexOf(':');
                    if (colonIdx > 0 &&
                        rules.TryGetMetaKey(inside[..colonIdx].Trim(), EraKojoMetaTarget.MatchCase, out var metaDesc) &&
                        metaDesc.CanonicalKey == "when")
                    {
                        guardStr = inside[(colonIdx + 1)..].Trim();
                        cleanCase = cleanCase[..ob].Trim();
                    }
                }
            }
            else
            {
                int whenIdx = cleanCase.IndexOf(" WHEN ", StringComparison.Ordinal);
                if (whenIdx > 0)
                {
                    guardStr = cleanCase[(whenIdx + 6)..].Trim();
                    cleanCase = cleanCase[..whenIdx].Trim();
                }
            }

            string syntheticSwitch = guardStr is not null
                ? $"switch (0) {{ case {cleanCase} when {guardStr}: }}"
                : $"switch (0) {{ case {cleanCase}: }}";
            var (stubStmt, stubDiags) = EraParser.ParseStatementSnippet(
                syntheticSwitch,
                state.FilePath,
                cl.LineNumber);
            state.Diagnostics.AddRange(stubDiags);

            var caseBody = ParseIndentedBody(state, caseIndent);
            if (stubStmt is SwitchStmt { Cases.Count: > 0 } stubSw)
            {
                var stubCase = stubSw.Cases[0];
                if (stubCase.Guard is { } guard) state.Conditions.Add(new("@CASE WHEN", guard, caseSpan));
                cases.Add(new SwitchCaseBranch(stubCase.Pattern, stubCase.Guard, caseBody, caseSpan));
            }
        }

        return subjectExpr is null ? null : new SwitchStmt(subjectExpr, isComplete, cases, span);
    }

    private static EraStmt? ParseWhileBlock(ParserState state, int baseIndent)
    {
        var whileLine = state.Current;
        var span = state.LineSpan(whileLine);
        state.Index++;

        TryStripWhileLine(state.KojoRules, whileLine.Trimmed, out string condText);
        if (condText.EndsWith(':')) condText = condText[..^1].Trim();

        var condExpr = ParseCondition(state, whileLine, condText, "@WHILE");

        int jumps = state.Labels?.JumpCount ?? 0;
        state.LoopDepth++;
        var body = ParseIndentedBody(state, baseIndent);
        state.LoopDepth--;
        if (condExpr is null) return null;
        var loop = new WhileStmt(condExpr, new BlockStmt(body, span), span);
        return state.Labels is { } labels && jumps != labels.JumpCount
            ? SectionLabels.Propagate(loop) : loop;
    }

    private static ReturnStmt CompletedSection(SourceSpan span) => new(new BoolLiteralExpr(true, span), span);

    private static bool EndsSection(EraStmt stmt) => EndsBlock(stmt, includeLoopExits: false);

    private static bool EndsBlock(EraStmt stmt, bool includeLoopExits = true) => stmt switch
    {
        ReturnStmt => true,
        BreakStmt or ContinueStmt => includeLoopExits,
        BlockStmt block => block.Statements.Any(item => EndsBlock(item, includeLoopExits)),
        IfStmt { ElseBranch: { } other } branch =>
            EndsBlock(branch.ThenBranch, includeLoopExits) && EndsBlock(other, includeLoopExits),
        _ => false,
    };

    private static EraStmt? ParseSectionReturn(ParserState state, SourceLine line, string expression)
    {
        if (expression.Length == 0) return CompletedSection(state.LineSpan(line));

        var (stmt, diagnostics) = EraParser.ParseStatementSnippet(
            "return " + expression, state.FilePath, line.LineNumber);
        state.Diagnostics.AddRange(diagnostics);
        // 尾随注释没有提供返回值。
        return stmt is ReturnStmt { Value: null } ? CompletedSection(state.LineSpan(line)) : stmt;
    }

    private static EraStmt? ParseCallOrJump(ParserState state, string targetRest, bool isJump)
    {
        var line = state.Current;
        var span = state.LineSpan(line);
        state.Index++;

        string trimmed = targetRest.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                $"'{(isJump ? "@JUMP" : "@CALL")}' 后缺少目标段落名或调用表达式。", span));
            return null;
        }

        if (trimmed.StartsWith('#'))
        {
            if (isJump && state.Labels is not null && IsSimpleIdent(trimmed[1..]))
                return state.Labels.Jump(trimmed[1..], span, state.LoopDepth);
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                "段内跳转写作 @JUMP #标签名。调用片段或其他段落请用 @CALL 名称。", span));
            return null;
        }

        string callExprText = trimmed.Contains('(') ? trimmed : $"{trimmed}()";
        string snippet = isJump ? $"return {callExprText}" : callExprText;
        var (stmt, diags) = EraParser.ParseStatementSnippet(
            snippet,
            state.FilePath,
            line.LineNumber);
        state.Diagnostics.AddRange(diags);
        var expression = isJump ? (stmt as ReturnStmt)?.Value : (stmt as ExprStmt)?.Expression;
        if (expression is not CallExpr { Callee: IdentExpr id } call) return stmt;

        if (trimmed.StartsWith(id.Name, StringComparison.Ordinal) && state.ParameterNames?.Contains(id.Name) != true)
            state.SectionSites.Add(new(id.Name, NameSpan(state, line, trimmed, id.Name)));

        // 同文件的声明可能出现在后面，读完整个文件后再匹配签名。
        var arguments = call.Arguments.ToList();
        state.Calls.Add((id.Name, arguments, span));
        var pending = call with { Arguments = arguments, KojoTransfer = span };
        return isJump ? new ReturnStmt(pending, span) : new ExprStmt(pending, span);
    }

    private static List<EraStmt> ParseChoiceGroup(ParserState state, int baseIndent)
    {
        var rules = state.KojoRules;
        var groupStartSpan = state.LineSpan(state.Current);
        int groupId = ++state.ChoiceGroupCounter;
        string pickVarName = $"__erk_choice_{groupId}";

        var optionObjects = new List<ArrayElement>();
        var branches = new List<(string Id, List<EraStmt> Body, SourceSpan Span)>();
        var seenChoiceIds = new HashSet<string>(StringComparer.Ordinal);
        int optionSeq = 0;

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;
            if (line.Indent != baseIndent || !TryStripChoiceLine(rules, line.Trimmed, out string rest)) break;

            optionSeq++;
            var span = state.LineSpan(line);
            state.Index++;

            var (customId, labelText, metaEntries, tags) = ParseChoiceHeader(rest, line.LineNumber, span, state);
            state.EventTags.UnionWith(tags);
            string choiceId = customId ?? $"choice_{optionSeq}";
            if (!seenChoiceIds.Add(choiceId))
            {
                state.Diagnostics.Add(new EraDiagnostic(
                    "ERA228",
                    DiagnosticSeverity.Error,
                    $"同一选项组中存在重复的选项 ID \"{choiceId}\"。",
                    span));
            }

            var entries = new List<ObjectEntry>
            {
                new(false, "id", new StringLiteralExpr(choiceId, span), span),
                new(false, "label", BuildErkTextExpr(labelText, span, state), span),
            };
            // Lua 的 nil 会移除表字段。未写条件时显式启用，写了条件但得到 nil 时隐藏。
            if (!metaEntries.Any(e => e.Key == "when"))
                entries.Add(new ObjectEntry(false, "when", new BoolLiteralExpr(true, span), span));
            entries.AddRange(metaEntries);

            optionObjects.Add(new ArrayElement(false, new ObjectLiteralExpr(entries, span) { ChoiceTags = tags }));

            var body = ParseIndentedBody(state, baseIndent);
            branches.Add((choiceId, body, span));
        }

        var result = new List<EraStmt>();
        var askCall = new CallExpr(
            new IdentExpr("ask", groupStartSpan),
            [new EraCallArg(null, new ArrayLiteralExpr(optionObjects, groupStartSpan), groupStartSpan)],
            false,
            groupStartSpan) { IsKojoChoice = true };

        result.Add(new VarDeclStmt(true, pickVarName, null, askCall, groupStartSpan));

        EraStmt? chain = null;
        for (int i = branches.Count - 1; i >= 0; i--)
        {
            var (id, body, bSpan) = branches[i];
            if (body.Count == 0 && chain is null) continue;
            var cmp = new BinaryExpr(
                "==",
                new IdentExpr(pickVarName, bSpan),
                new StringLiteralExpr(id, bSpan),
                bSpan);
            chain = new IfStmt(cmp, new BlockStmt(body, bSpan), chain, bSpan);
        }

        if (chain is not null) result.Add(chain);
        return result;
    }

    private static (string? CustomId, string LabelText, List<ObjectEntry> MetaEntries, IReadOnlyList<string> Tags) ParseChoiceHeader(
        string rest,
        int lineNumber,
        SourceSpan span,
        ParserState state)
    {
        var rules = state.KojoRules;
        var (customId, label, inside) = SplitChoiceHeader(rest, rules);
        var metaEntries = new List<ObjectEntry>();
        IReadOnlyList<string>? tags = null;
        if (inside is not null)
        {
            var (objExpr, diags) = EraParser.ParseExpressionSnippet(
                $"{{ {inside} }}",
                state.FilePath,
                lineNumber);
            state.Diagnostics.AddRange(diags);
            if (objExpr is ObjectLiteralExpr obj)
            {
                foreach (var e in obj.Entries)
                {
                    bool interpolate = false;
                    string normKey;
                    if (e.Key is not null &&
                        rules.TryGetMetaKey(e.Key, EraKojoMetaTarget.Choice, out var metaDesc))
                    {
                        normKey = metaDesc.CanonicalKey;
                        interpolate = metaDesc.InterpolateStringValue;
                    }
                    else
                    {
                        normKey = e.Key ?? "";
                    }

                    if (normKey == "tags")
                    {
                        if (tags != null)
                            state.Diagnostics.Add(new("ERA100", DiagnosticSeverity.Error, "同一选项只能声明一次 TAGS。", e.Span));
                        tags = ContentTagSyntax.ReadEventTags(e.Value, state.Diagnostics);
                    }
                    else if (normKey == "id" && e.Value is StringLiteralExpr idStr)
                    {
                        customId = idStr.Value;
                    }
                    else if (interpolate &&
                             e.Value is StringLiteralExpr strLit &&
                             (state.ParameterNames is { Count: > 0 } && strLit.Value.Contains('{') ||
                              strLit.Value.Contains("${", StringComparison.Ordinal) ||
                             strLit.Value.Contains("{#", StringComparison.Ordinal)))
                    {
                        metaEntries.Add(e with { Key = normKey, Value = BuildErkTextExpr(strLit.Value, span, state, metadata: true) });
                    }
                    else
                    {
                        metaEntries.Add(e with { Key = normKey });
                    }
                }
            }
        }

        return (customId, label, metaEntries, tags ?? []);
    }

    private static EraStmt? ParseActionCommand(
        ParserState state,
        EraKojoActionCommandDescriptor cmd,
        string argsRest,
        bool parenthesized)
    {
        var line = state.Current;
        state.Index++;

        var span = state.LineSpan(line);
        EraStmt? statement;

        if (!parenthesized && cmd.ArgumentStyle != EraKojoArgumentStyle.Script)
        {
            // 台词和资源名直接构造字面量，正文中的引号和代码片段不会进入脚本解析器。
            var literals = cmd.ReadLiteralArguments(argsRest);
            if (cmd.AcceptsCount(literals.Length) && !EraStageCue.ValidTemplate(cmd.StageEffect, literals))
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    $"@{cmd.DirectiveName} {EraStageCue.InvalidArguments(cmd.StageEffect)}", span));
            var args = literals.Select(value => new EraCallArg(null, BuildErkTextExpr(value, span, state, literalArgument: true), span)).ToArray();
            statement = new ExprStmt(new CallExpr(new IdentExpr(cmd.FunctionName, span), args, false, span), span);
        }
        else
        {
            string arguments = parenthesized ? argsRest : $"({argsRest})";
            var (parsed, diagnostics) = EraParser.ParseStatementSnippet(
                cmd.FunctionName + arguments, state.FilePath, line.LineNumber);
            state.Diagnostics.AddRange(diagnostics);
            statement = parsed;
        }

        if (statement is ExprStmt { Expression: CallExpr call })
        {
            int supplied = call.Arguments.Count;
            if (!cmd.AcceptsCount(supplied))
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    $"@{cmd.DirectiveName} 的参数数量不正确，收到 {supplied} 个。{cmd.Signature}", span));
            }
        }
        return statement;
    }

    private static List<EraStmt> ParseDoAction(ParserState state, string afterDo)
    {
        var line = state.Current;
        var span = state.LineSpan(line);

        // 多行代码块：DO { ... }
        if (afterDo.StartsWith('{'))
        {
            int startLineNum = line.LineNumber;
            state.Index++;
            var sb = new StringBuilder();
            int braceDepth = 0;
            bool started = false;

            void Consume(string seg)
            {
                foreach (char ch in seg)
                {
                    if (!started)
                    {
                        if (ch == '{') { started = true; braceDepth = 1; }
                        continue;
                    }

                    if (ch == '{') { braceDepth++; sb.Append(ch); }
                    else if (ch == '}')
                    {
                        braceDepth--;
                        if (braceDepth > 0) sb.Append(ch);
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }
            }

            Consume(afterDo);
            if (started && braceDepth > 0) sb.Append('\n');

            while (!state.Eof && (!started || braceDepth > 0))
            {
                var cur = state.Current;
                state.Index++;
                Consume(cur.Raw);
                if (braceDepth > 0) sb.Append('\n');
            }

            if (!started || braceDepth != 0)
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "'@DO { ... }' 嵌入代码块缺少闭合 '}'。", span));
                return [];
            }

            var (subFile, diags) = EraParser.ParseEraCode(
                sb.ToString(),
                state.FilePath,
                EraFileKind.Script,
                startLineNum,
                state.CustomConfigKinds);
            state.Diagnostics.AddRange(diags);
            var stmts = new List<EraStmt>();
            if (subFile is not null)
            {
                foreach (var d in subFile.Declarations)
                {
                    if (d is TopLevelStmtDecl top) stmts.Add(top.Statement);
                }
            }

            return stmts;
        }

        // 单行语句：@DO aria.favor += 10 / @DO bgm("night")
        state.Index++;
        if (string.IsNullOrWhiteSpace(afterDo))
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "'@DO' 后缺少动作语句。", span));
            return [];
        }

        if (TryStripReturnLine(state.KojoRules, afterDo, out string expression))
            return ParseSectionReturn(state, line, expression) is { } result ? [result] : [];

        var (stmt, stmtDiags) = EraParser.ParseStatementSnippet(
            afterDo,
            state.FilePath,
            line.LineNumber);
        state.Diagnostics.AddRange(stmtDiags);
        return stmt is not null ? [stmt] : [];
    }

    private static (IReadOnlyList<EraAttribute>? Attributes, IReadOnlyList<EraDiagnostic> Diagnostics) ParseNormalizedAttributes(
        string raw,
        string filePath,
        int lineNumber,
        EraKojoCatalog rules,
        HostTypeCatalog? catalog)
    {
        var (attrs, diags) = EraParser.ParseAttributesSnippet(raw, filePath, lineNumber);
        if (attrs is null) return (null, diags);

        var mapped = new List<EraAttribute>(attrs.Count);
        foreach (var a in attrs)
        {
            if (ContentTagSyntax.IsTagDirective(rules, a.Name))
            {
                mapped.Add(a);
                continue;
            }
            string mappedName = rules.NormalizeHookName(
                a.Name,
                catalog?.KojoHookAttributes,
                catalog?.HookAttributeAliases);

            var mappedArgs = a.Arguments.Select(arg =>
                arg.Name is not null
                    ? arg with { Name = rules.NormalizeHookArgumentName(mappedName, arg.Name) }
                    : arg).ToArray();
            mapped.Add(a with { Name = mappedName, Arguments = mappedArgs });
        }

        return (mapped, diags);
    }

    private static List<EraStmt> ParseIndentedBody(ParserState state, int parentIndent)
    {
        SkipBlankAndComments(state);
        if (state.Eof || state.Current.Indent <= parentIndent)
        {
            return [];
        }

        return ParseStatementsBlock(state, minIndent: state.Current.Indent, stopAtTopLevelSection: false);
    }

    private static void ParseEmbeddedCodeDecl(ParserState state, List<EraAttribute> leadingAttrs, List<EraDecl> decls)
    {
        int startLine = state.Current.LineNumber;
        var sb = new StringBuilder();
        int braceDepth = 0;
        bool sawBrace = false;

        while (!state.Eof)
        {
            var line = state.Current;
            sb.AppendLine(line.Raw);
            state.Index++;

            foreach (char c in line.Raw)
            {
                if (c == '{') { braceDepth++; sawBrace = true; }
                else if (c == '}') { braceDepth--; }
            }

            if (sawBrace && braceDepth <= 0) break;
        }

        var (subFile, diags) = EraParser.ParseEraCode(
            sb.ToString(),
            state.FilePath,
            EraFileKind.Kojo,
            startLine,
            state.CustomConfigKinds);
        state.Diagnostics.AddRange(diags);
        if (subFile is not null)
        {
            foreach (var d in subFile.Declarations)
            {
                if (d is FunctionDecl fn && leadingAttrs.Count > 0)
                {
                    decls.Add(fn with { Attributes = [.. leadingAttrs, .. fn.Attributes] });
                }
                else
                {
                    decls.Add(d);
                }
            }
        }
    }

}
