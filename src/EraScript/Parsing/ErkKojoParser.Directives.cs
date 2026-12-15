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
    private static IfStmt? ParseIfBlock(ParserState state, int baseIndent)
    {
        var rules = state.KojoRules;
        var ifLine = state.Current;
        var span = state.LineSpan(ifLine);
        state.Index++;

        TryStripIf(rules, ifLine.Trimmed, out string condText);
        if (condText.EndsWith(':'))
        {
            condText = condText[..^1].Trim();
        }

        var (condExpr, condDiags) = EraParser.ParseExpressionSnippet(
            condText,
            state.FilePath,
            ifLine.LineNumber);
        state.Diagnostics.AddRange(condDiags);

        // 条件表达式解析出错时仍继续吞并缩进体与配对的 @ELSEIF/@ELSE，避免孤立分支与卡死
        var thenStmts = ParseIndentedBody(state, baseIndent);
        var thenBlock = new BlockStmt(thenStmts, span);

        EraStmt? elseBranch = null;
        SkipBlankAndComments(state);
        if (!state.Eof && state.Current.Indent == baseIndent)
        {
            if (TryStripElseIf(rules, state.Current.Trimmed, out string elseIfCond))
            {
                var next = state.Current;
                state.Lines[state.Index] = next with { Trimmed = "@IF " + elseIfCond };
                elseBranch = ParseIfBlock(state, baseIndent);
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
                cases.Add(new SwitchCaseBranch(stubCase.Pattern, stubCase.Guard, caseBody, caseSpan));
            }
        }

        return subjectExpr is null ? null : new SwitchStmt(subjectExpr, isComplete, cases, span);
    }

    private static List<EraStmt> ParseRandomBlock(ParserState state, int baseIndent)
    {
        var rules = state.KojoRules;
        var randLine = state.Current;
        var span = state.LineSpan(randLine);
        state.Index++;
        int groupId = ++state.RandomGroupCounter;

        var branches = new List<(EraExpr? WeightExpr, EraExpr? WhenExpr, List<EraStmt> Body, SourceSpan Span)>();
        SkipBlankAndComments(state);
        if (state.Eof || state.Current.Indent <= baseIndent)
        {
            return [];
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

            EraExpr? weightExpr = null;
            EraExpr? whenExpr = null;
            string meta = caseRest.TrimEnd(':').Trim();
            if (meta.StartsWith('[') && meta.EndsWith(']'))
            {
                string inside = meta[1..^1].Trim();
                var (objExpr, metaDiags) = EraParser.ParseExpressionSnippet(
                    $"{{ {inside} }}",
                    state.FilePath,
                    cl.LineNumber);
                state.Diagnostics.AddRange(metaDiags);
                if (objExpr is ObjectLiteralExpr obj)
                {
                    foreach (var e in obj.Entries)
                    {
                        if (e.Key is not null &&
                            rules.TryGetMetaKey(e.Key, EraKojoMetaTarget.RandomCase, out var metaDesc))
                        {
                            if (metaDesc.CanonicalKey == "weight") weightExpr = e.Value;
                            else if (metaDesc.CanonicalKey == "when") whenExpr = e.Value;
                        }
                    }
                }
            }
            else if (!string.IsNullOrEmpty(meta))
            {
                var (wExpr, wDiags) = EraParser.ParseExpressionSnippet(
                    meta,
                    state.FilePath,
                    cl.LineNumber);
                state.Diagnostics.AddRange(wDiags);
                weightExpr = wExpr;
            }

            var body = ParseIndentedBody(state, caseIndent);
            branches.Add((weightExpr, whenExpr, body, caseSpan));
        }

        if (branches.Count == 0) return [];

        bool isSimpleUniform = branches.All(b => b.WeightExpr is null && b.WhenExpr is null);
        if (isSimpleUniform)
        {
            string pickVar = $"__erk_rand_{groupId}";
            var rngCall = new CallExpr(
                new MemberExpr(new IdentExpr("Rng", span), "next_int", false, span),
                [
                    new EraCallArg(null, new IntLiteralExpr(0, span), span),
                    new EraCallArg(null, new IntLiteralExpr(branches.Count, span), span),
                ],
                false,
                span);
            var swCases = branches
                .Select((b, idx) => new SwitchCaseBranch(
                    new ConstantPattern(new IntLiteralExpr(idx, b.Span), b.Span),
                    null,
                    b.Body,
                    b.Span))
                .ToArray();
            return
            [
                new VarDeclStmt(true, pickVar, null, rngCall, span),
                new SwitchStmt(new IdentExpr(pickVar, span), false, swCases, span),
            ];
        }

        // 加权 / 带条件随机池：纯 EraScript 计算总权重 + Rng.next_int(0, total)
        string totalVar = $"__erk_rw_{groupId}";
        string rollVar = $"__erk_rp_{groupId}";
        var stmts = new List<EraStmt>
        {
            new VarDeclStmt(false, totalVar, new SimpleTypeRef("int", span), new IntLiteralExpr(0, span), span),
        };

        foreach (var (w, cond, _, bSpan) in branches)
        {
            var weightVal = w ?? new IntLiteralExpr(1, bSpan);
            var addStmt = new ExprStmt(new AssignExpr("+=", new IdentExpr(totalVar, bSpan), weightVal, bSpan), bSpan);
            if (cond is not null)
            {
                stmts.Add(new IfStmt(cond, new BlockStmt([addStmt], bSpan), null, bSpan));
            }
            else
            {
                stmts.Add(addStmt);
            }
        }

        var rollCall = new CallExpr(
            new MemberExpr(new IdentExpr("Rng", span), "next_int", false, span),
            [
                new EraCallArg(null, new IntLiteralExpr(0, span), span),
                new EraCallArg(null, new IdentExpr(totalVar, span), span),
            ],
            false,
            span);

        EraStmt? dispatchChain = null;
        for (int i = branches.Count - 1; i >= 0; i--)
        {
            var (w, cond, body, bSpan) = branches[i];
            var weightVal = w ?? new IntLiteralExpr(1, bSpan);
            var ltCheck = new BinaryExpr("<", new IdentExpr(rollVar, bSpan), weightVal, bSpan);
            EraExpr branchCond = cond is not null
                ? new BinaryExpr("&&", cond, ltCheck, bSpan)
                : ltCheck;

            EraStmt? elsePart = null;
            if (dispatchChain is not null)
            {
                var decStmt = new ExprStmt(new AssignExpr("-=", new IdentExpr(rollVar, bSpan), weightVal, bSpan), bSpan);
                var guardedDec = cond is not null
                    ? (EraStmt)new IfStmt(cond, new BlockStmt([decStmt], bSpan), null, bSpan)
                    : decStmt;
                elsePart = new BlockStmt([guardedDec, dispatchChain], bSpan);
            }

            dispatchChain = new IfStmt(branchCond, new BlockStmt(body, bSpan), elsePart, bSpan);
        }

        var innerBlock = new List<EraStmt>
        {
            new VarDeclStmt(false, rollVar, new SimpleTypeRef("int", span), rollCall, span),
        };
        if (dispatchChain is not null) innerBlock.Add(dispatchChain);

        stmts.Add(new IfStmt(
            new BinaryExpr(">", new IdentExpr(totalVar, span), new IntLiteralExpr(0, span), span),
            new BlockStmt(innerBlock, span),
            null,
            span));

        return stmts;
    }

    private static WhileStmt? ParseWhileBlock(ParserState state, int baseIndent)
    {
        var whileLine = state.Current;
        var span = state.LineSpan(whileLine);
        state.Index++;

        TryStripWhileLine(state.KojoRules, whileLine.Trimmed, out string condText);
        if (condText.EndsWith(':')) condText = condText[..^1].Trim();

        var (condExpr, condDiags) = EraParser.ParseExpressionSnippet(
            condText,
            state.FilePath,
            whileLine.LineNumber);
        state.Diagnostics.AddRange(condDiags);

        var body = ParseIndentedBody(state, baseIndent);
        return condExpr is null ? null : new WhileStmt(condExpr, new BlockStmt(body, span), span);
    }

    private static ReturnStmt CompletedSection(SourceSpan span) => new(new BoolLiteralExpr(true, span), span);

    private static bool EndsSection(EraStmt stmt) => stmt switch
    {
        ReturnStmt => true,
        BlockStmt block => block.Statements.Any(EndsSection),
        IfStmt { ElseBranch: { } other } branch => EndsSection(branch.ThenBranch) && EndsSection(other),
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

        string callExprText = trimmed.Contains('(') ? trimmed : $"{trimmed}()";
        string snippet = isJump ? $"return {callExprText}" : callExprText;
        var (stmt, diags) = EraParser.ParseStatementSnippet(
            snippet,
            state.FilePath,
            line.LineNumber);
        state.Diagnostics.AddRange(diags);
        return stmt;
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

            var (customId, labelText, metaEntries) = ParseChoiceHeader(rest, line.LineNumber, span, state);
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

            optionObjects.Add(new ArrayElement(false, new ObjectLiteralExpr(entries, span)));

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

    private static (string? CustomId, string LabelText, List<ObjectEntry> MetaEntries) ParseChoiceHeader(
        string rest,
        int lineNumber,
        SourceSpan span,
        ParserState state)
    {
        var rules = state.KojoRules;
        string? customId = null;
        var metaEntries = new List<ObjectEntry>();

        // 1. 可选前置显式 ID：? "solo" 独自迎战
        if (rest.StartsWith('"'))
        {
            int closeQuote = FindClosingQuote(rest, 0);
            if (closeQuote > 0 && closeQuote + 1 < rest.Length && char.IsWhiteSpace(rest[closeQuote + 1]))
            {
                customId = UnquoteIfWrapped(rest[..(closeQuote + 1)]);
                rest = rest[(closeQuote + 1)..].Trim();
            }
        }

        // 2. 可选尾随条件/锁定/宿主扩展元数据：[LOCK: ..., REASON: "...", WHEN: ..., COST: ...]
        if (rest.EndsWith(']'))
        {
            int openBracket = FindMatchingOpeningBracketFromEnd(rest);
            if (openBracket > 0 && char.IsWhiteSpace(rest[openBracket - 1]))
            {
                string inside = rest[(openBracket + 1)..^1].Trim();
                if (rules.LooksLikeChoiceMetaBlock(inside))
                {
                    rest = rest[..openBracket].Trim();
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

                            if (normKey == "id" && e.Value is StringLiteralExpr idStr)
                            {
                                customId = idStr.Value;
                            }
                            else if (interpolate &&
                                     e.Value is StringLiteralExpr strLit &&
                                     (strLit.Value.Contains("${", StringComparison.Ordinal) ||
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
            }
        }

        string label = UnquoteIfWrapped(rest.Trim());
        return (customId, label, metaEntries);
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
            var args = cmd.ReadLiteralArguments(argsRest)
                .Select(value => new EraCallArg(null, new StringLiteralExpr(value, span), span)).ToArray();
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
            var parameters = cmd.Signature.Parameters;
            int supplied = call.Arguments.Count;
            if (supplied < parameters.Count(p => !p.Optional) ||
                (!cmd.Signature.IsVariadic && supplied > parameters.Count))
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
