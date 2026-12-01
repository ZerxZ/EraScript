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
///   <item><description>对话：纯文本旁白、<c>角色.表情: 台词</c>、<c>.表情: 台词</c>、<c>角色: 台词</c>（兼容全角冒号 <c>：</c>）</description></item>
///   <item><description>条件：<c>@IF</c> / <c>@ELSEIF</c>（或 <c>@ELSE IF</c>） / <c>@ELSE</c></description></item>
///   <item><description>选项：<c>@CHOICE</c>（元数据使用大写键 <c>[WHEN: ..., LOCK: ..., REASON: "..."]</c>）</description></item>
///   <item><description>动作：<c>@RETURN ...</c>、<c>@DO stmt</c> 单行语句与 <c>@DO { ... }</c> 多行 EraScript 代码块</description></item>
/// </list>
/// </summary>
public static partial class ErkKojoParser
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
    private static readonly string[] MatchKeywords = ["@MATCH"];
    private static readonly string[] CaseKeywords = ["@CASE"];
    private static readonly string[] RandomKeywords = ["@RANDOM"];
    private static readonly string[] WhileKeywords = ["@WHILE"];
    private static readonly string[] BreakKeywords = ["@BREAK"];
    private static readonly string[] ContinueKeywords = ["@CONTINUE"];
    private static readonly string[] CallKeywords = ["@CALL"];
    private static readonly string[] JumpKeywords = ["@JUMP"];
    private static readonly string[] ChoiceKeywords = ["@CHOICE"];
    private static readonly string[] DoKeywords = ["@DO"];
    private static readonly string[] ReturnKeywords = ["@RETURN"];

    private static readonly HashSet<string> ReservedDirectiveNames = new(StringComparer.Ordinal)
    {
        "IMPORT", "IF", "ELSEIF", "ELSE", "MATCH", "CASE", "RANDOM",
        "WHILE", "BREAK", "CONTINUE", "CALL", "JUMP", "CHOICE", "DO", "RETURN",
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

    /// <summary>内置 <c>.erk</c> <c>@CHOICE</c> / <c>@CASE</c> 元数据键集合。</summary>
    public static IReadOnlyList<string> ChoiceMetadataKeys { get; } = ["WHEN", "LOCK", "REASON", "IF", "ID", "WEIGHT"];

    private sealed class ParserState(string filePath, List<SourceLine> lines, HostTypeCatalog? catalog)
    {
        public string FilePath { get; } = filePath;
        public List<SourceLine> Lines { get; } = lines;
        public HostTypeCatalog? Catalog { get; } = catalog;
        public IReadOnlySet<string>? CustomConfigKinds => Catalog?.CustomConfigKinds;
        public List<EraDiagnostic> Diagnostics { get; } = [];
        public int Index { get; set; }
        public int ChoiceGroupCounter { get; set; }
        public int RandomGroupCounter { get; set; }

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

            if (IsElseLine(line.Trimmed) || TryStripElseIf(line.Trimmed, out _) || TryStripCaseLine(line.Trimmed, out _))
            {
                break;
            }

            // 1. @IF 条件分支
            if (TryStripIf(line.Trimmed, out _))
            {
                var ifStmt = ParseIfBlock(state, line.Indent);
                if (ifStmt is not null) stmts.Add(ifStmt);
                continue;
            }

            // 1.5 @MATCH 模式匹配分发块
            if (TryStripMatchLine(line.Trimmed, out _))
            {
                var matchStmt = ParseMatchBlock(state, line.Indent);
                if (matchStmt is not null) stmts.Add(matchStmt);
                continue;
            }

            // 1.6 @RANDOM 随机/加权/带条件台词池
            if (IsRandomLine(line.Trimmed))
            {
                stmts.AddRange(ParseRandomBlock(state, line.Indent));
                continue;
            }

            // 1.7 @WHILE 循环与 @BREAK / @CONTINUE
            if (TryStripWhileLine(line.Trimmed, out _))
            {
                var whileStmt = ParseWhileBlock(state, line.Indent);
                if (whileStmt is not null) stmts.Add(whileStmt);
                continue;
            }

            if (IsBreakLine(line.Trimmed))
            {
                stmts.Add(new BreakStmt(state.LineSpan(line)));
                state.Index++;
                continue;
            }

            if (IsContinueLine(line.Trimmed))
            {
                stmts.Add(new ContinueStmt(state.LineSpan(line)));
                state.Index++;
                continue;
            }

            // 1.8 @CALL / @JUMP 段落调用与跳转
            if (TryStripCallLine(line.Trimmed, out string callRest))
            {
                var callStmt = ParseCallOrJump(state, callRest, isJump: false);
                if (callStmt is not null) stmts.Add(callStmt);
                continue;
            }

            if (TryStripJumpLine(line.Trimmed, out string jumpRest))
            {
                var jumpStmt = ParseCallOrJump(state, jumpRest, isJump: true);
                if (jumpStmt is not null) stmts.Add(jumpStmt);
                continue;
            }

            // 2. @CHOICE 交互选项块
            if (TryStripChoiceLine(line.Trimmed, out _))
            {
                stmts.AddRange(ParseChoiceGroup(state, line.Indent));
                continue;
            }

            // 3. @RETURN 独立返回指令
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

            // 4. @DO 动作语句与 @DO { ... } 多行 EraScript 代码块
            if (TryStripDoLine(line.Trimmed, out string afterDo))
            {
                stmts.AddRange(ParseDoAction(state, afterDo));
                continue;
            }

            // 5. 文本优先对话与旁白行（支持 > 显式旁白转义与 ${expr} 动态插值）
            stmts.Add(ParseDialogueOrNarrationLine(line, state.LineSpan(line), state));
            state.Index++;
        }

        return stmts;
    }

}
