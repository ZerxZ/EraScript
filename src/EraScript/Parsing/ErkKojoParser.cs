using System.Text;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Semantics;

namespace EraScript.Parsing;

/// <summary>
/// 现代 EraBasic 文本优先口上（<c>.erk</c>）表驱动前端解析器：
/// 所有结构/控制流指令、钩子特性归一化、特性参数映射、<c>@CHOICE</c>/<c>@CASE</c> 元数据键与 <c>@BGM</c>/<c>@CUTIN</c> 等动作语法糖指令
/// 均由 <c>[EraKojoLibrary]</c> / <c>[EraKojoHook]</c> Roslyn 增量源生成器产出的 <see cref="EraKojoCatalog"/> 单点真源驱动。
/// </summary>
public static partial class ErkKojoParser
{
    internal readonly record struct SourceLine(int LineNumber, int Indent, string Raw, string Trimmed);

    private static readonly HashSet<string> ForbiddenStructuralConfigHeads = new(StringComparer.Ordinal)
    {
        "defaults", "include", "includes", "no_auto_defaults",
    };

    /// <summary>内置 <c>.erk</c> 钩子特性名集合（全大写，由 <c>EraKojoGenerator</c> 单源聚合）。</summary>
    public static IReadOnlyCollection<string> BuiltInHookDirectiveNames { get; } =
        EraBuiltInKojo.AllHooks.Select(h => h.DirectiveName).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>内置 <c>.erk</c> 控制/语句指令名集合（不含 <c>@</c> 前缀，由 <c>EraKojoGenerator</c> 单源聚合）。</summary>
    public static IReadOnlyCollection<string> ReservedKojoDirectiveNames { get; } =
        EraBuiltInKojo.DefaultCatalog.ControlDirectives
            .Where(c => c.Kind != EraKojoDirectiveKind.SectionHeader)
            .Select(c => c.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>内置 <c>.erk</c> <c>@CHOICE</c> / <c>@CASE</c> 元数据键集合（由 <c>EraKojoGenerator</c> 单源聚合）。</summary>
    public static IReadOnlyList<string> ChoiceMetadataKeys { get; } =
        EraBuiltInKojo.DefaultCatalog.MetaKeys.Select(m => m.Name).Distinct(StringComparer.Ordinal).ToArray();

    private sealed class ParserState(string filePath, List<SourceLine> lines, HostTypeCatalog? catalog)
    {
        public string FilePath { get; } = filePath;
        public List<SourceLine> Lines { get; } = lines;
        public HostTypeCatalog? Catalog { get; } = catalog;
        public EraKojoCatalog KojoRules { get; } = catalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
        public IReadOnlySet<string>? CustomConfigKinds => Catalog?.CustomConfigKinds;
        public List<EraDiagnostic> Diagnostics { get; } = [];
        public int Index { get; set; }
        public int ChoiceGroupCounter { get; set; }
        public int RandomGroupCounter { get; set; }
        public DialogueCue? SpeakerBlock { get; set; }
        public HashSet<string> DialogueIds { get; } = new(StringComparer.Ordinal);
        public List<KojoTextReference> TextReferences { get; } = [];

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
        var textKeys = new HashSet<string>(StringComparer.Ordinal);

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;

            if (TryStripTextHeader(state.KojoRules, line.Trimmed, out var key))
            {
                ParseTextBlock(state, key, textKeys, decls);
                continue;
            }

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
            if (TryStripImportLine(state.KojoRules, line.Trimmed, out string importRest))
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
            if (IsAttributeLine(line.Trimmed, state.KojoRules, state.Catalog))
            {
                var pendingAttrs = new List<EraAttribute>();
                int attrStartLine = line.LineNumber;

                while (!state.Eof)
                {
                    SkipBlankAndComments(state);
                    if (state.Eof) break;
                    var al = state.Current;
                    if (al.Indent == 0 && IsAttributeLine(al.Trimmed, state.KojoRules, state.Catalog))
                    {
                        var (parsedAttrs, diags) = ParseNormalizedAttributes(al.Trimmed, filePath, al.LineNumber, state.KojoRules, state.Catalog);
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

                if (TryStripKojoHeader(state.KojoRules, state.Current.Trimmed, out _))
                {
                    var fn = ParseKojoSection(state, pendingAttrs);
                    if (fn is not null) decls.Add(fn);
                    continue;
                }

                if (LooksLikeCodeDecl(state.Current.Trimmed, state.KojoRules, state.Catalog))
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
            if (TryStripKojoHeader(state.KojoRules, line.Trimmed, out _))
            {
                var fn = ParseKojoSection(state, []);
                if (fn is not null) decls.Add(fn);
                continue;
            }

            // 5. 兼容顶层辅助声明
            if (LooksLikeCodeDecl(line.Trimmed, state.KojoRules, state.Catalog))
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

        // 整份剧本读完再检查，允许先写台词，后附文案。
        foreach (var reference in state.TextReferences)
            if (!textKeys.Contains(reference.Key))
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    $"当前文件未声明 @TEXT {reference.Key}。", reference.Span));

        if (decls.Count == 0 && state.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return (null, state.Diagnostics);

        var file = new EraScriptFile(filePath, decls, EraFileKind.Kojo)
        {
            HasKojoChoices = state.ChoiceGroupCounter > 0,
            KojoTextReferences = state.TextReferences.ToArray()
        };
        return (file, state.Diagnostics);
    }

    private static FunctionDecl? ParseKojoSection(ParserState state, List<EraAttribute> leadingAttrs)
    {
        var headerLine = state.Current;
        var span = state.LineSpan(headerLine);
        int headerIndent = headerLine.Indent;
        state.Index++;

        TryStripKojoHeader(state.KojoRules, headerLine.Trimmed, out string afterKw);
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
                var (inlineAttrs, attrDiags) = ParseNormalizedAttributes(rest, state.FilePath, headerLine.LineNumber, state.KojoRules, state.Catalog);
                state.Diagnostics.AddRange(attrDiags);
                if (inlineAttrs is not null) allAttrs.AddRange(inlineAttrs);
            }
            else
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"@KOJO 声明行末尾存在未识别内容: '{rest}'。", span));
            }
        }

        // 若外部宿主通过 [EraKojoHook] 或 HostTypeCatalog.RegisterHookAttribute 为特性绑定了默认上下文类型，且段头未显式声明参数，则自动注入 ctx 参数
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

        // 仅段落自然结束才表示完成。分支、选项和循环结束后还要回到外层继续演出。
        if (!bodyStmts.Any(EndsSection))
        {
            var end = bodyStmts.Count == 0 ? span : bodyStmts[^1].Span;
            bodyStmts.Add(CompletedSection(end));
        }
        return new FunctionDecl(allAttrs, false, kojoName, parameters, null, new BlockStmt(bodyStmts, span), span);
    }

    private static List<EraStmt> ParseStatementsBlock(ParserState state, int minIndent, bool stopAtTopLevelSection)
    {
        var stmts = new List<EraStmt>();
        var rules = state.KojoRules;

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;
            if (line.Indent < minIndent) break;

            if (stopAtTopLevelSection && line.Indent == 0)
            {
                if (TryStripKojoHeader(rules, line.Trimmed, out _) ||
                    TryStripTextHeader(rules, line.Trimmed, out _) ||
                    IsAttributeLine(line.Trimmed, rules, state.Catalog) ||
                    LooksLikeForbiddenConfigBlock(line.Trimmed, state.Catalog) ||
                    LooksLikeCodeDecl(line.Trimmed, rules, state.Catalog))
                {
                    break;
                }
            }

            if (IsElseLine(rules, line.Trimmed) ||
                TryStripElseIf(rules, line.Trimmed, out _) ||
                TryStripCaseLine(rules, line.Trimmed, out _))
            {
                break;
            }

            if (TryStripTextHeader(rules, line.Trimmed, out _))
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    "@TEXT 只能在文件顶层声明。", state.LineSpan(line)));
                state.Index++;
                continue;
            }

            // 1. @IF 条件分支
            if (TryStripIf(rules, line.Trimmed, out _))
            {
                var ifStmt = ParseIfBlock(state, line.Indent);
                if (ifStmt is not null) stmts.Add(ifStmt);
                continue;
            }

            // 1.5 @MATCH 模式匹配分发块
            if (TryStripMatchLine(rules, line.Trimmed, out _))
            {
                var matchStmt = ParseMatchBlock(state, line.Indent);
                if (matchStmt is not null) stmts.Add(matchStmt);
                continue;
            }

            // 1.6 @RANDOM 随机/加权/带条件台词池
            if (IsRandomLine(rules, line.Trimmed))
            {
                stmts.AddRange(ParseRandomBlock(state, line.Indent));
                continue;
            }

            // 1.7 @WHILE 循环与 @BREAK / @CONTINUE
            if (TryStripWhileLine(rules, line.Trimmed, out _))
            {
                var whileStmt = ParseWhileBlock(state, line.Indent);
                if (whileStmt is not null) stmts.Add(whileStmt);
                continue;
            }

            if (IsBreakLine(rules, line.Trimmed))
            {
                stmts.Add(new BreakStmt(state.LineSpan(line)));
                state.Index++;
                continue;
            }

            if (IsContinueLine(rules, line.Trimmed))
            {
                stmts.Add(new ContinueStmt(state.LineSpan(line)));
                state.Index++;
                continue;
            }

            // 1.8 @CALL / @JUMP 段落调用与跳转
            if (TryStripCallLine(rules, line.Trimmed, out string callRest))
            {
                var callStmt = ParseCallOrJump(state, callRest, isJump: false);
                if (callStmt is not null) stmts.Add(callStmt);
                continue;
            }

            if (TryStripJumpLine(rules, line.Trimmed, out string jumpRest))
            {
                var jumpStmt = ParseCallOrJump(state, jumpRest, isJump: true);
                if (jumpStmt is not null) stmts.Add(jumpStmt);
                continue;
            }

            // 2. @CHOICE 交互选项块
            if (TryStripChoiceLine(rules, line.Trimmed, out _))
            {
                stmts.AddRange(ParseChoiceGroup(state, line.Indent));
                continue;
            }

            // 3. @RETURN 独立返回指令
            if (TryStripReturnLine(rules, line.Trimmed, out string returnExpr))
            {
                state.Index++;
                if (ParseSectionReturn(state, line, returnExpr) is { } result) stmts.Add(result);
                continue;
            }

            // 4. @DO 动作语句与 @DO { ... } 多行 EraScript 代码块
            if (TryStripDoLine(rules, line.Trimmed, out string afterDo))
            {
                stmts.AddRange(ParseDoAction(state, afterDo));
                continue;
            }

            // 4.5 由 [EraKojoLibrary] / [EraKojoCommand] 源生成的口上动作语法糖指令（如 @BGM "night" / @TRANS "fade", {...} / @CUTIN "ace"）
            if (rules.TryMatchActionDirective(line.Trimmed, out var actionCmd, out string actionRest, out bool parenthesized))
            {
                var actionStmt = ParseActionCommand(state, actionCmd, actionRest, parenthesized);
                if (actionStmt is not null) stmts.Add(actionStmt);
                continue;
            }

            // 5. 文本优先对话与旁白行（支持 > 显式旁白转义与 ${expr} 动态插值）
            ParseDialogue(state, stmts);
        }

        // Lua 要求 return 位于块末尾。保留提前退场后的原稿，供编辑器和翻译提取使用。
        for (int i = 0; i + 1 < stmts.Count; i++)
            if (stmts[i] is ReturnStmt early) stmts[i] = new BlockStmt([early], early.Span);

        return stmts;
    }
}
