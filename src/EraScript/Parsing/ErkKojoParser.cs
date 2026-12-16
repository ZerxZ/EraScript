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
        public HashSet<string> StateNames { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> DefaultExpressions { get; } = new(StringComparer.Ordinal);
        public SectionLabels? Labels { get; set; }
        public List<KojoLabelSite> LabelSites { get; } = [];
        public List<KojoSectionSite> SectionSites { get; } = [];
        public List<KojoAliasSite> AliasSites { get; } = [];
        public int LoopDepth { get; set; }
        public Dictionary<string, IReadOnlyList<EraParam>> Sections { get; } = new(StringComparer.Ordinal);
        public List<(string Target, List<EraCallArg> Arguments, SourceSpan Span)> Calls { get; } = [];
        public IReadOnlySet<string>? ParameterNames { get; set; }
        public LocalScope? Locals { get; set; }
        public List<KojoLocal> LocalSites { get; } = [];
        public int SectionLine { get; set; }
        public List<KojoCondition> Conditions { get; } = [];
        public HashSet<string> EventTags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> FileTags { get; set; } = [];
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
        ReadFileTags(state);
        ReadSpeakerAliases(state);
        var decls = new List<EraDecl>();
        var textKeys = new HashSet<string>(StringComparer.Ordinal);

        while (!state.Eof)
        {
            SkipBlankAndComments(state);
            if (state.Eof) break;

            var line = state.Current;

            if (TryReadState(state.KojoRules, line.Trimmed, out var stateSource))
            {
                ReadState(state, line, stateSource, decls);
                state.Index++;
                continue;
            }

            if (IsAlias(state.KojoRules, line.Trimmed, out _))
            {
                if (line.Indent != 0)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                        "@ALIAS 只能在文件顶层声明。", state.LineSpan(line)));
                state.Index++;
                continue;
            }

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
                if (subFile is not null)
                {
                    decls.AddRange(subFile.Declarations);
                    foreach (var import in subFile.Declarations.OfType<ImportDecl>().Where(d => d.IsFragmentImport))
                        RecordFragmentImport(state, line, import);
                }
                state.Index++;
                continue;
            }

            // 3. 收集同一个段头的 @TAGS 和钩子，二者的书写顺序不限。
            if (IsAttributeLine(line.Trimmed, state.KojoRules, state.Catalog))
            {
                if (line.Indent != 0)
                {
                    state.Diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                        "段落标签和钩子只能在文件顶层声明。", state.LineSpan(line)));
                    state.Index++;
                    continue;
                }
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
                    if (pendingAttrs.RemoveAll(a => ContentTagSyntax.IsTagDirective(state.KojoRules, a.Name)) > 0)
                        state.Diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                            "@TAGS 只能标记 @KOJO 段落。", new SourceSpan(filePath, attrStartLine, 1, 1)));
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

        for (int i = 0; i < decls.Count; i++)
            if (decls[i] is FunctionDecl fn && (state.FileTags.Count > 0 || fn.Attributes.Count > 0))
            {
                var bound = ContentTagSyntax.BindFunction(fn, state.KojoRules, state.FileTags, state.Diagnostics);
                state.EventTags.UnionWith(bound.EventTags);
                decls[i] = bound;
            }

        CheckFragmentNames(state, decls);
        BindSectionCalls(state);

        // 只有独立片段库可作为模块。混合剧本里的片段保持私有，导入不能触发开场或注册事件。
        bool library = decls.Any(d => d is FunctionDecl { IsFragment: true }) &&
            decls.All(d => d is KojoTextDecl or FunctionDecl { IsFragment: true });
        if (library)
            for (int i = 0; i < decls.Count; i++)
                if (decls[i] is FunctionDecl fn) decls[i] = fn with { IsExport = true };

        if (decls.Count == 0 && state.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return (null, state.Diagnostics);

        var file = new EraScriptFile(filePath, decls, EraFileKind.Kojo)
        {
            IsFragmentLibrary = library,
            HasKojoChoices = state.ChoiceGroupCounter > 0,
            KojoSpeakerAliases = state.Aliases,
            KojoAliasExpressions = state.DefaultExpressions,
            KojoLabels = state.LabelSites.ToArray(),
            KojoSections = state.SectionSites.ToArray(),
            KojoAliases = state.AliasSites.ToArray(),
            KojoLocals = state.LocalSites.OrderBy(site => site.Span.Line).ToArray(),
            KojoFileTags = state.FileTags,
            KojoEventTags = state.EventTags.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            KojoConditions = state.Conditions.ToArray(),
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

        if (ReadSectionHeader(state.KojoRules, headerLine.Trimmed, out var header) is { } error)
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, error, span));
            return null;
        }

        var (kojoName, paramSource, rest, fragment, preset) = header;
        TryStripKojoHeader(state.KojoRules, headerLine.Trimmed, out var source);
        state.SectionSites.Add(new(kojoName, NameSpan(state, headerLine, source, kojoName), Declaration: true));
        if (fragment && (leadingAttrs.Count != 0 || rest.Length != 0))
            state.Diagnostics.Add(new EraDiagnostic(preset ? "ERA242" : "ERA100", DiagnosticSeverity.Error,
                preset ? "@PRESET 不能绑定事件或钩子。" : "@FRAGMENT 不能绑定事件或钩子。", span));
        bool hasExplicitParams = paramSource is not null;
        var parameters = ParseParameters(paramSource, span, state.Diagnostics, state.CustomConfigKinds);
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
        if (state.StateNames.Contains(kojoName) || parameters.Any(p => state.StateNames.Contains(p.Name)))
            state.Diagnostics.Add(new EraDiagnostic("ERA243", DiagnosticSeverity.Error,
                "段落名或参数与 @STATE 同名，请使用不同名称。", span));
        if (!state.Sections.TryAdd(kojoName, parameters))
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"段落或片段 {kojoName} 重复声明。", span));
        bool indented = !state.Eof && state.Current.Indent > headerIndent;
        int bodyIndent = indented ? state.Current.Indent : headerIndent;
        var labels = new SectionLabels(bodyIndent);
        state.Labels = labels;
        state.SectionLine = headerLine.LineNumber;
        if (hasExplicitParams || state.StateNames.Count != 0)
        {
            var names = hasExplicitParams ? parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : [];
            if (!preset) names.UnionWith(state.StateNames);
            state.ParameterNames = names;
        }
        var bodyStmts = ParseStatementsBlock(state, bodyIndent, stopAtTopLevelSection: !indented, preset: preset);
        if (preset) ValidatePreset(state, parameters, bodyStmts, span);

        state.Labels = null;
        state.SectionLine = 0;
        labels.CollectSites(state.LabelSites, headerLine.LineNumber);
        bodyStmts = labels.Lower(bodyStmts, state.Diagnostics, span);
        state.ParameterNames = null;
        // 仅段落自然结束才表示完成。分支、选项和循环结束后还要回到外层继续演出。
        if (!bodyStmts.Any(EndsSection))
        {
            var end = bodyStmts.Count == 0 ? span : bodyStmts[^1].Span;
            bodyStmts.Add(CompletedSection(end));
        }
        return new FunctionDecl(allAttrs, false, kojoName, parameters, null, new BlockStmt(bodyStmts, span), span) { IsFragment = fragment, IsPreset = preset };
    }
}
