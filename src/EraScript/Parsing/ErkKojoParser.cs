using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Parsing;

/// <summary>
/// 现代 EraBasic 文本优先口上（<c>.erk</c>）前端解析器：
/// 统一采用 <b><c>@</c> 前缀 + 全大写英文口上指令</b> 清晰分隔指令/特性与任意语言台词，
/// 编译为标准 EraScript AST 与规范钩子（<c>Talk</c> / <c>Event</c> / <c>Command</c> / 宿主自定义钩子）：
/// <list type="bullet">
///   <item><description>特性与段头：<c>@TALK(PRIORITY: 250, ONCE: true)</c> / <c>@EVENT(...)</c> / <c>@COMMAND(...)</c> + <c>@KOJO name</c></description></item>
///   <item><description>导入：<c>@IMPORT { a } FROM "./mod.ers"</c></description></item>
///   <item><description>对话：纯文本旁白、<c>角色(表情): 台词</c>、<c>(表情): 台词</c>、<c>角色: 台词</c>（兼容全角冒号 <c>：</c>）</description></item>
///   <item><description>条件：<c>@IF</c> / <c>@ELSEIF</c>（或 <c>@ELSE IF</c>） / <c>@ELSE</c></description></item>
///   <item><description>选项：<c>@CHOICE</c>（元数据使用大写键 <c>[WHEN: ..., LOCK: ..., REASON: "..."]</c>）</description></item>
///   <item><description>动作：<c>@RETURN ...</c>、<c>@DO stmt</c> 单行语句与 <c>@DO { ... }</c> 多行 EraScript 代码块</description></item>
/// </list>
/// </summary>
public static class ErkKojoParser
{
    private readonly record struct SourceLine(int LineNumber, int Indent, string Raw, string Trimmed);

    private static readonly HashSet<string> ForbiddenConfigHeads = new(StringComparer.Ordinal)
    {
        "chara", "talent", "flag", "item", "location", "game", "defaults", "include",
    };

    private static readonly string[] KojoHeaderKeywords = ["@KOJO"];
    private static readonly string[] ImportKeywords = ["@IMPORT"];
    private static readonly string[] IfKeywords = ["@IF"];
    private static readonly string[] ElseIfPrefixes = ["@ELSEIF", "@ELSE IF"];
    private static readonly string[] ElseKeywords = ["@ELSE"];
    private static readonly string[] ChoiceKeywords = ["@CHOICE"];
    private static readonly string[] DoKeywords = ["@DO"];
    private static readonly string[] ReturnKeywords = ["@RETURN"];

    private static readonly HashSet<string> ReservedDirectiveNames = new(StringComparer.Ordinal)
    {
        "IMPORT", "IF", "ELSEIF", "ELSE", "CHOICE", "DO", "RETURN",
    };

    private static readonly Dictionary<string, string> BuiltInHookCanonicalNames = new(StringComparer.Ordinal)
    {
        ["TALK"] = "Talk",
        ["KOJO"] = "Kojo",
        ["EVENT"] = "Event",
        ["DAILY"] = "Daily",
        ["COMMAND"] = "Command",
    };

    private static readonly Dictionary<string, string> AttributeArgCanonicalNames = new(StringComparer.Ordinal)
    {
        ["PRIORITY"] = "priority",
        ["ONCE"] = "once",
    };

    /// <summary>内置 <c>.erk</c> 钩子特性名集合（全大写，供 TextMate / LSP 单源消费）。</summary>
    public static IReadOnlyCollection<string> BuiltInHookDirectiveNames => BuiltInHookCanonicalNames.Keys;

    /// <summary>内置 <c>.erk</c> 控制/语句指令名集合（不含 <c>@</c> 前缀）。</summary>
    public static IReadOnlyCollection<string> ReservedKojoDirectiveNames => ReservedDirectiveNames;

    /// <summary>内置 <c>.erk</c> <c>@CHOICE</c> 元数据键集合。</summary>
    public static IReadOnlyList<string> ChoiceMetadataKeys { get; } = ["WHEN", "LOCK", "REASON", "IF", "ID"];

    private sealed class ParserState(string filePath, List<SourceLine> lines, HostTypeCatalog? catalog)
    {
        public string FilePath { get; } = filePath;
        public List<SourceLine> Lines { get; } = lines;
        public HostTypeCatalog? Catalog { get; } = catalog;
        public IReadOnlySet<string>? CustomConfigKinds => Catalog?.CustomConfigKinds;
        public List<EraDiagnostic> Diagnostics { get; } = [];
        public int Index { get; set; }
        public int ChoiceGroupCounter { get; set; }

        public bool Eof => Index >= Lines.Count;
        public SourceLine Current => Lines[Index];

        public SourceSpan LineSpan(SourceLine line) =>
            new(FilePath, line.LineNumber, line.Indent + 1, Math.Max(1, line.Trimmed.Length));
    }

    public static (EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> Diagnostics) Parse(
        string source,
        string filePath,
        HostTypeCatalog? catalog = null)
    {
        var rawLines = SplitLines(source);
        var state = new ParserState(filePath, rawLines, catalog);
        var decls = new List<EraDecl>();

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;

            // 1. 禁止 .erc 静态配置块混入 .erk（报 ERA218）
            if (LooksLikeForbiddenConfigBlock(line.Trimmed, state.Catalog))
            {
                state.Diagnostics.Add(new EraDiagnostic(
                    "ERA218",
                    DiagnosticSeverity.Error,
                    ".erk 口上文件中禁止声明静态配置块、defaults 或配置 include（请迁移至 .erc 角色/配置文件）。",
                    state.LineSpan(line)));
                SkipBalancedBlockOrLine(state);
                continue;
            }

            // 2. 顶层 IMPORT（统一大写英文关键字，归一化为标准 import ... from ...）
            if (TryStripLeadingKeyword(line.Trimmed, ImportKeywords, out string importRest))
            {
                string normalizedImport = NormalizeImportRest(importRest);
                var (subFile, diags) = EraParser.ParseEraCode(
                    "import " + normalizedImport,
                    filePath,
                    EraFileKind.Kojo,
                    line.LineNumber,
                    state.CustomConfigKinds);
                state.Diagnostics.AddRange(diags);
                if (subFile is not null) decls.AddRange(subFile.Declarations);
                state.Index++;
                continue;
            }

            // 3. 特性行 @TALK(...) / @EVENT(...) / @COMMAND(...) 或宿主注册特性
            if (IsAttributeLine(line.Trimmed))
            {
                var pendingAttrs = new List<EraAttribute>();
                int attrStartLine = line.LineNumber;

                while (!state.Eof)
                {
                    SkipBlankAndComments(state);
                    if (state.Eof) break;
                    var al = state.Current;
                    if (al.Indent == 0 && IsAttributeLine(al.Trimmed))
                    {
                        var (parsedAttrs, diags) = ParseNormalizedAttributes(al.Trimmed, filePath, al.LineNumber, state.Catalog);
                        state.Diagnostics.AddRange(diags);
                        if (parsedAttrs is not null) pendingAttrs.AddRange(parsedAttrs);
                        state.Index++;
                    }
                    else
                    {
                        break;
                    }
                }

                SkipBlankAndComments(state);
                if (state.Eof)
                {
                    state.Diagnostics.Add(new EraDiagnostic(
                        "ERA100",
                        DiagnosticSeverity.Error,
                        "特性声明后缺少对应的 '@KOJO 段落名' 声明。",
                        new SourceSpan(filePath, attrStartLine, 1, 1)));
                    break;
                }

                if (TryStripKojoHeader(state.Current.Trimmed, out _))
                {
                    var fn = ParseKojoSection(state, pendingAttrs);
                    if (fn is not null) decls.Add(fn);
                    continue;
                }

                if (LooksLikeCodeDecl(state.Current.Trimmed))
                {
                    ParseEmbeddedCodeDecl(state, pendingAttrs, decls);
                    continue;
                }

                state.Diagnostics.Add(new EraDiagnostic(
                    "ERA100",
                    DiagnosticSeverity.Error,
                    "特性声明后必须紧跟 '@KOJO 段落名' 声明。",
                    state.LineSpan(state.Current)));
                state.Index++;
                continue;
            }

            // 4. @KOJO 段落
            if (TryStripKojoHeader(line.Trimmed, out _))
            {
                var fn = ParseKojoSection(state, []);
                if (fn is not null) decls.Add(fn);
                continue;
            }

            // 5. 兼容顶层辅助声明
            if (LooksLikeCodeDecl(line.Trimmed))
            {
                ParseEmbeddedCodeDecl(state, [], decls);
                continue;
            }

            // 6. 无 KOJO 头的纯线性口上文本流（保证每轮必然推进 state.Index，杜绝孤立 @ELSE/@ELSEIF 死循环）
            int beforeIdx = state.Index;
            var stmts = ParseStatementsBlock(state, minIndent: 0, stopAtTopLevelSection: true);
            foreach (var stmt in stmts)
            {
                decls.Add(new TopLevelStmtDecl(stmt, stmt.Span));
            }

            if (state.Index == beforeIdx && !state.Eof)
            {
                state.Diagnostics.Add(new EraDiagnostic(
                    "ERA100",
                    DiagnosticSeverity.Error,
                    $"意外的孤立口上指令: '{state.Current.Trimmed}'。",
                    state.LineSpan(state.Current)));
                state.Index++;
            }
        }

        var partialAst = decls.Count > 0 ? new EraScriptFile(filePath, decls, EraFileKind.Kojo) : null;
        if (state.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return (partialAst, state.Diagnostics);
        }

        return (new EraScriptFile(filePath, decls, EraFileKind.Kojo), state.Diagnostics);
    }

    private static FunctionDecl? ParseKojoSection(ParserState state, List<EraAttribute> leadingAttrs)
    {
        var headerLine = state.Current;
        var span = state.LineSpan(headerLine);
        int headerIndent = headerLine.Indent;
        state.Index++;

        TryStripKojoHeader(headerLine.Trimmed, out string afterKw);
        if (string.IsNullOrEmpty(afterKw))
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "'@KOJO' 后缺少段落名。", span));
            return null;
        }

        int pos = 0;
        while (pos < afterKw.Length && IsIdentChar(afterKw[pos])) pos++;
        if (pos == 0)
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"非法的口上段落名: '{afterKw}'。", span));
            return null;
        }

        string kojoName = afterKw[..pos];
        string rest = afterKw[pos..].Trim();

        // 可选参数列表 (ctx) / (dmg: Chara)
        var parameters = new List<EraParam>();
        bool hasExplicitParams = false;
        if (rest.StartsWith('('))
        {
            int closeParen = FindMatchingDelimiter(rest, 0, '(', ')');
            if (closeParen < 0)
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "口上段落参数列表缺少闭合 ')'。", span));
                return null;
            }

            string paramSource = rest[..(closeParen + 1)];
            rest = rest[(closeParen + 1)..].Trim();
            hasExplicitParams = true;

            var (stubFile, stubDiags) = EraParser.ParseEraCode(
                $"function __p{paramSource} {{}}",
                state.FilePath,
                EraFileKind.Script,
                headerLine.LineNumber,
                state.CustomConfigKinds);
            state.Diagnostics.AddRange(stubDiags);
            if (stubFile?.Declarations.FirstOrDefault() is FunctionDecl stubFn)
            {
                parameters.AddRange(stubFn.Parameters);
            }
        }

        if (rest.StartsWith(':'))
        {
            rest = rest[1..].Trim();
        }

        var allAttrs = new List<EraAttribute>(leadingAttrs);
        if (!string.IsNullOrEmpty(rest))
        {
            if (rest.StartsWith('@'))
            {
                var (inlineAttrs, attrDiags) = ParseNormalizedAttributes(rest, state.FilePath, headerLine.LineNumber, state.Catalog);
                state.Diagnostics.AddRange(attrDiags);
                if (inlineAttrs is not null) allAttrs.AddRange(inlineAttrs);
            }
            else
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"@KOJO 声明行末尾存在未识别内容: '{rest}'。", span));
            }
        }

        // 若外部宿主通过 HostTypeCatalog.RegisterHookAttribute 为特性绑定了默认上下文类型，且段头未显式声明参数，则自动注入 ctx 参数
        if (!hasExplicitParams &&
            state.Catalog is not null &&
            allAttrs.Any(a => state.Catalog.HookDefaultContextTypes.ContainsKey(a.Name)))
        {
            parameters.Add(new EraParam("ctx", null, null, null, false, span));
        }

        SkipBlankAndComments(state);
        List<EraStmt> bodyStmts;
        if (!state.Eof && state.Current.Indent > headerIndent)
        {
            bodyStmts = ParseStatementsBlock(state, minIndent: state.Current.Indent, stopAtTopLevelSection: false);
        }
        else
        {
            bodyStmts = ParseStatementsBlock(state, minIndent: headerIndent, stopAtTopLevelSection: true);
        }

        return new FunctionDecl(allAttrs, false, kojoName, parameters, null, new BlockStmt(bodyStmts, span), span);
    }

    private static List<EraStmt> ParseStatementsBlock(ParserState state, int minIndent, bool stopAtTopLevelSection)
    {
        var stmts = new List<EraStmt>();

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;
            if (line.Indent < minIndent) break;

            if (stopAtTopLevelSection && line.Indent == 0)
            {
                if (TryStripKojoHeader(line.Trimmed, out _) ||
                    IsAttributeLine(line.Trimmed) ||
                    LooksLikeForbiddenConfigBlock(line.Trimmed, state.Catalog) ||
                    LooksLikeCodeDecl(line.Trimmed))
                {
                    break;
                }
            }

            if (IsElseLine(line.Trimmed) || TryStripElseIf(line.Trimmed, out _))
            {
                break;
            }

            // 1. IF 条件分支
            if (TryStripIf(line.Trimmed, out _))
            {
                var ifStmt = ParseIfBlock(state, line.Indent);
                if (ifStmt is not null) stmts.Add(ifStmt);
                continue;
            }

            // 2. ? / CHOICE 交互选项块
            if (TryStripChoiceLine(line.Trimmed, out _))
            {
                stmts.AddRange(ParseChoiceGroup(state, line.Indent));
                continue;
            }

            // 3. RETURN 独立返回指令
            if (TryStripReturnLine(line.Trimmed, out string returnExpr))
            {
                state.Index++;
                string snippet = string.IsNullOrEmpty(returnExpr) ? "return" : "return " + returnExpr;
                var (retStmt, retDiags) = EraParser.ParseStatementSnippet(
                    snippet,
                    state.FilePath,
                    line.LineNumber,
                    state.CustomConfigKinds);
                state.Diagnostics.AddRange(retDiags);
                if (retStmt is not null) stmts.Add(retStmt);
                continue;
            }

            // 4. DO 动作语句与 DO { ... } 多行 EraScript 代码块
            if (TryStripDoLine(line.Trimmed, out string afterDo))
            {
                stmts.AddRange(ParseDoAction(state, afterDo));
                continue;
            }

            // 5. 文本优先对话与旁白行
            stmts.Add(ParseDialogueOrNarrationLine(line, state.LineSpan(line)));
            state.Index++;
        }

        return stmts;
    }

    private static IfStmt? ParseIfBlock(ParserState state, int baseIndent)
    {
        var ifLine = state.Current;
        var span = state.LineSpan(ifLine);
        state.Index++;

        TryStripIf(ifLine.Trimmed, out string condText);
        if (condText.EndsWith(':'))
        {
            condText = condText[..^1].Trim();
        }

        var (condExpr, condDiags) = EraParser.ParseExpressionSnippet(
            condText,
            state.FilePath,
            ifLine.LineNumber,
            state.CustomConfigKinds);
        state.Diagnostics.AddRange(condDiags);

        // 条件表达式解析出错时仍继续吞并缩进体与配对的 @ELSEIF/@ELSE，避免孤立分支与卡死
        var thenStmts = ParseIndentedBody(state, baseIndent);
        var thenBlock = new BlockStmt(thenStmts, span);

        EraStmt? elseBranch = null;
        SkipBlankAndComments(state);
        if (!state.Eof && state.Current.Indent == baseIndent)
        {
            if (TryStripElseIf(state.Current.Trimmed, out string elseIfCond))
            {
                var next = state.Current;
                state.Lines[state.Index] = next with { Trimmed = "@IF " + elseIfCond };
                elseBranch = ParseIfBlock(state, baseIndent);
            }
            else if (IsElseLine(state.Current.Trimmed))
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

    private static List<EraStmt> ParseChoiceGroup(ParserState state, int baseIndent)
    {
        var groupStartSpan = state.LineSpan(state.Current);
        int groupId = ++state.ChoiceGroupCounter;
        string pickVarName = $"__erk_choice_{groupId}";

        var optionObjects = new List<ArrayElement>();
        var branches = new List<(string Id, List<EraStmt> Body, SourceSpan Span)>();
        int optionSeq = 0;

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;
            if (line.Indent != baseIndent || !TryStripChoiceLine(line.Trimmed, out string rest)) break;

            optionSeq++;
            var span = state.LineSpan(line);
            state.Index++;

            var (customId, labelText, metaEntries) = ParseChoiceHeader(rest, line.LineNumber, span, state);
            string choiceId = customId ?? $"choice_{optionSeq}";

            var entries = new List<ObjectEntry>
            {
                new(false, "id", new StringLiteralExpr(choiceId, span), span),
                new(false, "label", new StringLiteralExpr(labelText, span), span),
            };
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
            groupStartSpan);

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

        // 2. 可选尾随条件/锁定元数据：[LOCK: ..., REASON: "...", WHEN: ...]
        if (rest.EndsWith(']'))
        {
            int openBracket = FindMatchingOpeningBracketFromEnd(rest);
            if (openBracket > 0 && char.IsWhiteSpace(rest[openBracket - 1]))
            {
                string inside = rest[(openBracket + 1)..^1].Trim();
                if (LooksLikeChoiceMeta(inside))
                {
                    rest = rest[..openBracket].Trim();
                    var (objExpr, diags) = EraParser.ParseExpressionSnippet(
                        $"{{ {inside} }}",
                        state.FilePath,
                        lineNumber,
                        state.CustomConfigKinds);
                    state.Diagnostics.AddRange(diags);
                    if (objExpr is ObjectLiteralExpr obj)
                    {
                        foreach (var e in obj.Entries)
                        {
                            string normKey = e.Key switch
                            {
                                "ID" => "id",
                                "IF" or "WHEN" => "when",
                                "LOCK" => "lock",
                                "REASON" => "reason",
                                _ => e.Key ?? "",
                            };

                            if (normKey == "id" && e.Value is StringLiteralExpr idStr)
                            {
                                customId = idStr.Value;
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

        string normalizedStmt = NormalizeReturnPrefix(afterDo);
        var (stmt, stmtDiags) = EraParser.ParseStatementSnippet(
            normalizedStmt,
            state.FilePath,
            line.LineNumber,
            state.CustomConfigKinds);
        state.Diagnostics.AddRange(stmtDiags);
        return stmt is not null ? [stmt] : [];
    }

    private static EraStmt ParseDialogueOrNarrationLine(SourceLine line, SourceSpan span)
    {
        string text = line.Trimmed;

        // 1. 省略角色名的表情直呼：(smile): 台词 / (smile)：台词 -> self.smile("台词")
        if (text.StartsWith('('))
        {
            int close = text.IndexOf(')');
            if (close > 1)
            {
                string exprName = text[1..close].Trim();
                if (IsSimpleIdent(exprName))
                {
                    int afterParen = SkipSpaces(text, close + 1);
                    if (afterParen < text.Length && (text[afterParen] == ':' || text[afterParen] == '：'))
                    {
                        string dialogue = TrimLeadingSingleSpace(text[(afterParen + 1)..]);
                        return MakeSayStmt("self", exprName, dialogue, span);
                    }
                }
            }
        }

        // 2. 剧本式角色+表情：alice(surprised): 台词 / alice(surprised)：台词
        //    以及角色默认表情：alice: 台词 / alice：台词
        if (text.Length > 0 && IsIdentStart(text[0]))
        {
            int pos = 1;
            while (pos < text.Length && IsIdentChar(text[pos])) pos++;
            string speaker = text[..pos];

            if (pos < text.Length && text[pos] == '(')
            {
                int close = text.IndexOf(')', pos + 1);
                if (close > pos + 1)
                {
                    string exprName = text[(pos + 1)..close].Trim();
                    if (IsSimpleIdent(exprName))
                    {
                        int afterParen = SkipSpaces(text, close + 1);
                        if (afterParen < text.Length && (text[afterParen] == ':' || text[afterParen] == '：'))
                        {
                            string dialogue = TrimLeadingSingleSpace(text[(afterParen + 1)..]);
                            return MakeSayStmt(speaker, exprName, dialogue, span);
                        }
                    }
                }
            }
            else
            {
                int afterIdent = SkipSpaces(text, pos);
                if (afterIdent < text.Length && (text[afterIdent] == ':' || text[afterIdent] == '：'))
                {
                    bool isUrlScheme = text[afterIdent] == ':' &&
                                       afterIdent + 2 < text.Length &&
                                       text[afterIdent + 1] == '/' &&
                                       text[afterIdent + 2] == '/';
                    if (!isUrlScheme)
                    {
                        string dialogue = TrimLeadingSingleSpace(text[(afterIdent + 1)..]);
                        return MakeSayStmt(speaker, "normal", dialogue, span);
                    }
                }
            }
        }

        // 3. 纯文本旁白行 -> nar("...")
        return new ExprStmt(
            new CallExpr(
                new IdentExpr("nar", span),
                [new EraCallArg(null, new StringLiteralExpr(text, span), span)],
                false,
                span),
            span);
    }

    private static (IReadOnlyList<EraAttribute>? Attributes, IReadOnlyList<EraDiagnostic> Diagnostics) ParseNormalizedAttributes(
        string raw,
        string filePath,
        int lineNumber,
        HostTypeCatalog? catalog)
    {
        var (attrs, diags) = EraParser.ParseAttributesSnippet(raw, filePath, lineNumber, catalog?.CustomConfigKinds);
        if (attrs is null) return (null, diags);

        var mapped = new List<EraAttribute>(attrs.Count);
        foreach (var a in attrs)
        {
            string mappedName = a.Name;
            if (BuiltInHookCanonicalNames.TryGetValue(a.Name, out var builtIn))
            {
                mappedName = builtIn;
            }
            else if (catalog is not null)
            {
                if (catalog.HookAttributeAliases.TryGetValue(a.Name, out var hostAlias))
                {
                    mappedName = hostAlias;
                }
                else
                {
                    foreach (string registeredHook in catalog.KojoHookAttributes)
                    {
                        if (registeredHook.Equals(a.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            mappedName = registeredHook;
                            break;
                        }
                    }
                }
            }

            var mappedArgs = a.Arguments.Select(arg =>
                arg.Name is not null && AttributeArgCanonicalNames.TryGetValue(arg.Name, out var argCanonical)
                    ? arg with { Name = argCanonical }
                    : arg).ToArray();
            mapped.Add(a with { Name = mappedName, Arguments = mappedArgs });
        }

        return (mapped, diags);
    }

    private static EraStmt MakeSayStmt(string speaker, string exprName, string dialogue, SourceSpan span)
    {
        return new ExprStmt(
            new CallExpr(
                new MemberExpr(new IdentExpr(speaker, span), exprName, false, span),
                [new EraCallArg(null, new StringLiteralExpr(dialogue, span), span)],
                false,
                span),
            span);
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

    private static List<SourceLine> SplitLines(string source)
    {
        var normalized = source.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawParts = normalized.Split('\n');
        var list = new List<SourceLine>(rawParts.Length);
        for (int i = 0; i < rawParts.Length; i++)
        {
            string raw = rawParts[i];
            int indent = 0;
            foreach (char c in raw)
            {
                if (c == ' ') indent++;
                else if (c == '\t') indent += 4;
                else break;
            }

            list.Add(new SourceLine(i + 1, indent, raw, raw.Trim()));
        }

        return list;
    }

    private static void SkipBlankAndComments(ParserState state)
    {
        while (!state.Eof)
        {
            string t = state.Current.Trimmed;
            if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal))
            {
                state.Index++;
            }
            else
            {
                break;
            }
        }
    }

    private static void SkipBalancedBlockOrLine(ParserState state)
    {
        int braceDepth = 0;
        bool sawBrace = false;
        while (!state.Eof)
        {
            string raw = state.Current.Raw;
            state.Index++;
            foreach (char c in raw)
            {
                if (c == '{') { braceDepth++; sawBrace = true; }
                else if (c == '}') { braceDepth--; }
            }

            if (!sawBrace || braceDepth <= 0) break;
        }
    }

    private static bool TryStripLeadingKeyword(string trimmed, string[] keywords, out string rest)
    {
        foreach (string kw in keywords)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                char.IsWhiteSpace(trimmed[kw.Length]))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool TryStripKojoHeader(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, KojoHeaderKeywords, out rest);

    private static bool TryStripIf(string trimmed, out string cond)
    {
        foreach (string kw in IfKeywords)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '('))
            {
                cond = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        cond = "";
        return false;
    }

    private static bool TryStripElseIf(string trimmed, out string cond)
    {
        foreach (string kw in ElseIfPrefixes)
        {
            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '('))
            {
                cond = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        cond = "";
        return false;
    }

    private static bool IsElseLine(string trimmed)
    {
        string clean = trimmed.TrimEnd(':').Trim();
        foreach (string kw in ElseKeywords)
        {
            if (clean == kw) return true;
        }

        return false;
    }

    private static bool TryStripChoiceLine(string trimmed, out string rest) =>
        TryStripLeadingKeyword(trimmed, ChoiceKeywords, out rest);

    private static bool TryStripDoLine(string trimmed, out string rest)
    {
        foreach (string kw in DoKeywords)
        {
            if (trimmed == kw)
            {
                rest = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) || trimmed[kw.Length] == '{'))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    private static bool TryStripReturnLine(string trimmed, out string expr)
    {
        foreach (string kw in ReturnKeywords)
        {
            if (trimmed == kw)
            {
                expr = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                char.IsWhiteSpace(trimmed[kw.Length]))
            {
                expr = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        expr = "";
        return false;
    }

    private static string NormalizeReturnPrefix(string stmt)
    {
        foreach (string kw in ReturnKeywords)
        {
            if (stmt == kw) return "return";
            if (stmt.StartsWith(kw, StringComparison.Ordinal) &&
                stmt.Length > kw.Length &&
                char.IsWhiteSpace(stmt[kw.Length]))
            {
                return "return " + stmt[kw.Length..].Trim();
            }
        }

        return stmt;
    }

    private static string NormalizeImportRest(string rest)
    {
        // 将顶层 IMPORT { a } FROM "./m.ers" 中的 FROM 归一化为标准 from
        int idx = rest.IndexOf(" FROM ", StringComparison.Ordinal);
        if (idx >= 0)
        {
            return rest[..idx] + " from " + rest[(idx + 6)..];
        }

        return rest;
    }

    private static bool IsAttributeLine(string trimmed) =>
        TryConsumeAttributesPrefix(trimmed, out int endPos) && endPos == trimmed.Length;

    private static bool TryConsumeAttributesPrefix(string trimmed, out int endPos)
    {
        endPos = 0;
        if (trimmed.Length < 2 || trimmed[0] != '@') return false;

        int pos = 0;
        int count = 0;
        while (pos < trimmed.Length && trimmed[pos] == '@')
        {
            int nameStart = pos + 1;
            if (nameStart >= trimmed.Length || !char.IsAsciiLetterUpper(trimmed[nameStart]))
            {
                return false;
            }

            int nameEnd = nameStart + 1;
            while (nameEnd < trimmed.Length && IsIdentChar(trimmed[nameEnd])) nameEnd++;
            string name = trimmed[nameStart..nameEnd];

            if (ReservedDirectiveNames.Contains(name))
            {
                return false;
            }

            // @KOJO <name> 是段头声明，不是特性（除非显式写 @KOJO(...)）
            if (name == "KOJO" && (nameEnd >= trimmed.Length || trimmed[nameEnd] != '('))
            {
                return false;
            }

            pos = nameEnd;
            if (pos < trimmed.Length && trimmed[pos] == '(')
            {
                int closeParen = FindMatchingDelimiter(trimmed, pos, '(', ')');
                if (closeParen < 0) return false;
                pos = closeParen + 1;
            }

            count++;
            pos = SkipSpaces(trimmed, pos);
        }

        endPos = pos;
        return count > 0;
    }

    private static bool LooksLikeForbiddenConfigBlock(string trimmed, HostTypeCatalog? catalog)
    {
        int pos = 0;
        while (pos < trimmed.Length && IsIdentChar(trimmed[pos])) pos++;
        if (pos == 0) return false;
        string head = trimmed[..pos];
        bool isForbiddenHead = ForbiddenConfigHeads.Contains(head) ||
                               (catalog is not null &&
                                (catalog.CustomConfigKinds.Contains(head) ||
                                 catalog.CustomConfigKindAliases.ContainsKey(head)));
        if (!isForbiddenHead) return false;

        string rest = trimmed[pos..].Trim();
        if (head == "include") return rest.StartsWith('"');
        if (head == "defaults") return rest.StartsWith('{');
        return rest.Contains('{');
    }

    private static bool LooksLikeCodeDecl(string trimmed)
    {
        string check = trimmed;
        if (TryConsumeAttributesPrefix(trimmed, out int endPos) && endPos < trimmed.Length)
        {
            check = trimmed[endPos..];
        }

        return check.StartsWith("function ", StringComparison.Ordinal) ||
               check.StartsWith("export ", StringComparison.Ordinal) ||
               check.StartsWith("enum ", StringComparison.Ordinal) ||
               check.StartsWith("record ", StringComparison.Ordinal) ||
               check.StartsWith("class ", StringComparison.Ordinal) ||
               check.StartsWith("interface ", StringComparison.Ordinal);
    }

    private static bool LooksLikeChoiceMeta(string inside)
    {
        int colon = inside.IndexOf(':');
        if (colon <= 0) return false;
        string firstKey = inside[..colon].Trim();
        return firstKey is "WHEN" or "IF" or "LOCK" or "REASON" or "ID";
    }

    private static int FindClosingQuote(string text, int startQuote)
    {
        for (int i = startQuote + 1; i < text.Length; i++)
        {
            if (text[i] == '"' && text[i - 1] != '\\') return i;
        }

        return -1;
    }

    private static int FindMatchingOpeningBracketFromEnd(string text)
    {
        int depth = 0;
        bool inQuotes = false;
        for (int i = text.Length - 1; i >= 0; i--)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) inQuotes = !inQuotes;
            if (inQuotes) continue;
            if (c == ']') depth++;
            else if (c == '[')
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static int FindMatchingDelimiter(string text, int openIndex, char open, char close)
    {
        int depth = 0;
        bool inQuotes = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) inQuotes = !inQuotes;
            if (inQuotes) continue;
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static string UnquoteIfWrapped(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            return s[1..^1].Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\\\", "\\");
        }

        return s;
    }

    private static int SkipSpaces(string s, int index)
    {
        while (index < s.Length && (s[index] == ' ' || s[index] == '\t')) index++;
        return index;
    }

    private static string TrimLeadingSingleSpace(string s) =>
        s.Length > 0 && s[0] == ' ' ? s[1..] : s;

    private static bool IsIdentStart(char c) => c == '_' || char.IsLetter(c);
    private static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);

    private static bool IsSimpleIdent(string s)
    {
        if (s.Length == 0 || !IsIdentStart(s[0])) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!IsIdentChar(s[i])) return false;
        }

        return true;
    }
}
