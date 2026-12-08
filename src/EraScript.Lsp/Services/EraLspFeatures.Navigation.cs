using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    // =========================================================================
    // 3. Hover
    // =========================================================================

    public LspHover? GetHover(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return null;

        // 字符串内若命中 .erc 实体键（如 add_talents("barista_ace")）直接展示实体卡片
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal) &&
            TryFindErcEntity(strVal, out var ercFromStr) && ercFromStr is not null)
        {
            string md = $"```eraconfig\n{ercFromStr.Kind}(\"{ercFromStr.Key}\")\n```\n\n{FormatErcEntityDoc(ercFromStr)}";
            return new LspHover(new LspMarkupContent("markdown", md));
        }

        if (!TryGetWordRangeAt(line, pos.Character, out string word, out int startCol, out int endCol))
        {
            return null;
        }

        var hoverRange = new LspRange(new LspPosition(pos.Line, startCol), new LspPosition(pos.Line, endCol));

        // 0. .erk 角色表情悬停：aria.surprised: 或 .smile:
        if (doc.FileKind == EraFileKind.Kojo &&
            startCol > 0 && line[startCol - 1] == '.' &&
            doc.Catalog.DefaultExpressions.Contains(word))
        {
            return new LspHover(
                new LspMarkupContent("markdown", $"```erakojo\n(expression) {word}\n```\n\n已注册的角色立绘表情。"),
                hoverRange);
        }

        // 1. 成员访问悬停（支持多行链式调用）
        string beforeWord = line[..startCol].TrimEnd();
        if (beforeWord.EndsWith('.') || beforeWord.EndsWith("?.", StringComparison.Ordinal))
        {
            if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, beforeWord, out string receiverExpr))
            {
                var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr);
                if (recvType is not null)
                {
                    var unwrapped = recvType.UnwrapNullable();
                    var memberType = ResolveMemberType(unwrapped, word, doc);
                    if (memberType is not null)
                    {
                        string ownerName = unwrapped switch
                        {
                            ClassType c => c.Name,
                            RecordType r => r.Name,
                            InterfaceType i => i.Name,
                            EnumType e => e.Name,
                            HostObjectType h => h.Name,
                            _ => unwrapped.ToString(),
                        };
                        string? extraDoc = BuiltInDocs.GetValueOrDefault($"{ownerName}.{word}");
                        if (extraDoc is null && ownerName == "TalentBag" && _workspace.Talents.TryGetValue(word, out var tInfo))
                        {
                            extraDoc = FormatErcEntityDoc(tInfo);
                        }
                        else if (extraDoc is null && ownerName == "FlagBag" && _workspace.Flags.TryGetValue(word, out var fInfo))
                        {
                            extraDoc = FormatErcEntityDoc(fInfo);
                        }

                        string md = $"```erascript\n({ownerName}) {word}: {memberType}\n```";
                        if (!string.IsNullOrWhiteSpace(extraDoc)) md += $"\n\n{extraDoc}";
                        return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
                    }
                }
            }
        }

        // 2. .erc 动词签名与文档悬停（由 [EraConfig] 源生成元数据表驱动 + 任意自定义 set_<key>/add_<key>/remove_<key>）
        if (doc.FileKind == EraFileKind.Config)
        {
            if (TryResolveErcVerbInfo(doc, pos.Line, word, out var ercSig, out var eDoc))
            {
                string md = $"```eraconfig\n{word}{ercSig}\n```";
                if (!string.IsNullOrWhiteSpace(eDoc)) md += $"\n\n{eDoc}";
                return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
            }

            if (word.StartsWith("set_", StringComparison.Ordinal) && word.Length > 4)
            {
                string field = word[4..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(value: any) => void\n```\n\n【.erc Xmake 动词】设置当前配置块字段 `{field}`（覆写语义）。"), hoverRange);
            }

            if (word.StartsWith("add_", StringComparison.Ordinal) && word.Length > 4)
            {
                string field = word[4..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(...items: any) => void\n```\n\n【.erc Xmake 动词】向当前配置块集合字段 `{field}` 追加元素。"), hoverRange);
            }

            if (word.StartsWith("remove_", StringComparison.Ordinal) && word.Length > 7)
            {
                string field = word[7..];
                return new LspHover(new LspMarkupContent("markdown", $"```eraconfig\n{word}(...items: any) => void\n```\n\n【.erc Xmake 动词】从继承的集合字段 `{field}` 中移除指定元素。"), hoverRange);
            }
        }

        // 2.5 .erk 指令、钩子、演出动作与元数据键悬停（由 [EraKojoLibrary] / [EraKojoHook] 源生成表驱动）
        if (startCol > 0 && line[startCol - 1] == '@')
        {
            if (TryResolveKojoDirectiveHover(doc, word, out string kojoMd))
            {
                var atHoverRange = new LspRange(new LspPosition(pos.Line, startCol - 1), hoverRange.End);
                return new LspHover(new LspMarkupContent("markdown", kojoMd), atHoverRange);
            }
        }
        else if (doc.FileKind == EraFileKind.Kojo)
        {
            string afterWord = line[hoverRange.End.Character..].TrimStart();
            if (afterWord.StartsWith(':'))
            {
                if (doc.Catalog.KojoCatalog.MetaKeysByName.TryGetValue(word, out var metaDesc))
                {
                    string md = $"```erakojo\n[{metaDesc.Name}: ...]\n```\n\n{metaDesc.Documentation}";
                    return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
                }

                if (doc.Catalog.KojoCatalog.GlobalHookParams.TryGetValue(word, out var hpDesc))
                {
                    string md = $"```erakojo\n{hpDesc.DirectiveKey}: {hpDesc.ValueType}\n```\n\n{hpDesc.Documentation}";
                    return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
                }
            }
        }

        // 3. 作用域变量 / 参数 / it / this
        var scopeSymbols = CollectScopeSymbols(doc, pos.Line);
        if (scopeSymbols.TryGetValue(word, out var sym))
        {
            string md = $"```erascript\n{word}: {sym.Type}\n```";
            if (!string.IsNullOrWhiteSpace(sym.Doc)) md += $"\n\n{sym.Doc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        // 4. 文件级函数 / 类型 / 顶层符号（含导入自 .ers 与 .lua 的符号）
        if (doc.CompileResult.TypeInfo is { } typeInfo)
        {
            if (typeInfo.Functions.TryGetValue(word, out var fnType))
            {
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\nfunction {word}{fnType}\n```"), hoverRange);
            }

            if (typeInfo.Classes.TryGetValue(word, out var clsType))
            {
                string md = $"```erascript\nclass {clsType}\n```";
                if (BuiltInDocs.TryGetValue(word, out var cDoc)) md += $"\n\n{cDoc}";
                return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
            }

            if (typeInfo.Records.TryGetValue(word, out var recType))
            {
                string fields = string.Join(", ", recType.Fields.Select(kv => $"{kv.Key}: {kv.Value}"));
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\nrecord {recType}({fields})\n```"), hoverRange);
            }

            if (typeInfo.TopLevelSymbols.TryGetValue(word, out var topType))
            {
                return new LspHover(new LspMarkupContent("markdown", $"```erascript\n{word}: {topType}\n```"), hoverRange);
            }
        }

        // 5. .erc 实体（角色 / 素質 / 标志 / 道具 / 地点）
        if (TryFindErcEntity(word, out var ercInfo) && ercInfo is not null)
        {
            string md = $"```eraconfig\n{ercInfo.Kind}(\"{ercInfo.Key}\")\n```\n\n{FormatErcEntityDoc(ercInfo)}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        // 6. HostTypeCatalog 全局符号与命名类型
        if (doc.Catalog.Globals.TryGetValue(word, out var gType))
        {
            string md = $"```erascript\n(global) {word}: {gType}\n```";
            if (ResolveSymbolDocumentation(doc.Catalog, word) is { } gDoc && !string.IsNullOrWhiteSpace(gDoc)) md += $"\n\n{gDoc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        if (doc.Catalog.NamedTypes.TryGetValue(word, out var nType))
        {
            string md = $"```erascript\n(type) {nType}\n```";
            if (ResolveSymbolDocumentation(doc.Catalog, word) is { } nDoc && !string.IsNullOrWhiteSpace(nDoc)) md += $"\n\n{nDoc}";
            return new LspHover(new LspMarkupContent("markdown", md), hoverRange);
        }

        if (ResolveSymbolDocumentation(doc.Catalog, word) is { } fallbackDoc && !string.IsNullOrWhiteSpace(fallbackDoc))
        {
            return new LspHover(new LspMarkupContent("markdown", $"**`{word}`**\n\n{fallbackDoc}"), hoverRange);
        }

        return null;
    }

    // =========================================================================
    // 4. Go to Definition
    // =========================================================================

    public LspLocation? GetDefinition(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return null;

        // 1. 字符串路径跳转：import ... from "./models.ers" / "../lua/plain_utils.lua" / includes("../base_defaults.erc")
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal))
        {
            string? resolved = EraLspWorkspace.ResolveRelativeModulePath(Path.GetDirectoryName(doc.FilePath), strVal);
            if (resolved is not null)
            {
                return new LspLocation(
                    EraLspWorkspace.FilePathToUri(resolved),
                    new LspRange(new LspPosition(0, 0), new LspPosition(0, 0)));
            }

            if (TryFindErcEntity(strVal, out var ercByStr) && ercByStr is not null)
            {
                return ToLocation(ercByStr.FilePath, ercByStr.Span);
            }
        }

        if (!TryGetWordRangeAt(line, pos.Character, out string word, out int startCol, out _))
        {
            return null;
        }

        // 2. 成员跳转
        string beforeWord = line[..startCol].TrimEnd();
        if (beforeWord.EndsWith('.') || beforeWord.EndsWith("?.", StringComparison.Ordinal))
        {
            if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, beforeWord, out string receiverExpr))
            {
                var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr)?.UnwrapNullable();
                if (recvType is HostObjectType { Name: "TalentBag" } && _workspace.Talents.TryGetValue(word, out var tInfo))
                {
                    return ToLocation(tInfo.FilePath, tInfo.Span);
                }

                if (recvType is HostObjectType { Name: "FlagBag" } && _workspace.Flags.TryGetValue(word, out var fInfo))
                {
                    return ToLocation(fInfo.FilePath, fInfo.Span);
                }

                if (recvType is ClassType cls)
                {
                    var memLoc = FindClassMemberDefinition(doc, cls.Name, word);
                    if (memLoc is not null) return memLoc;
                }
                else if (recvType is EnumType en)
                {
                    var enLoc = FindTopLevelDeclarationLocation(doc, en.Name);
                    if (enLoc is not null) return enLoc;
                }
            }
        }

        // 3. 当前文件内局部变量/参数定义
        if (doc.CompileResult.Ast is { } ast)
        {
            var localSpan = FindLocalDeclarationSpan(ast, pos.Line + 1, word);
            if (localSpan is not null)
            {
                return ToLocation(doc.FilePath, localSpan.Value);
            }
        }

        // 4. 当前文件及导入模块（含 .ers 与 .lua）的顶层声明
        var declLoc = FindTopLevelDeclarationLocation(doc, word);
        if (declLoc is not null) return declLoc;

        // 5. 工作区 .erc 实体定义（角色/素質/标志/道具/地点）
        if (TryFindErcEntity(word, out var erc) && erc is not null)
        {
            return ToLocation(erc.FilePath, erc.Span);
        }

        // 6. 工作区 C# [EraModule] / [EraHostType] 定义
        if (_workspace.TryGetCSharpHostLocation(word, out var csLoc))
        {
            int line0 = Math.Max(0, csLoc.Line - 1);
            return new LspLocation(
                EraLspWorkspace.FilePathToUri(csLoc.FilePath),
                new LspRange(new LspPosition(line0, 0), new LspPosition(line0, 0)));
        }

        return null;
    }

    // =========================================================================
    // 5. Signature Help
    // =========================================================================

    public LspSignatureHelp? GetSignatureHelp(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        int col = Math.Clamp(pos.Character, 0, line.Length);
        string prefix = line[..col];

        FunctionType? fnType = null;
        string displayName;
        int activeParam;

        if (!TryExtractCallContext(prefix, out string calleeExpr, out activeParam))
        {
            // .erk 免括号动作指令签名提示（例如 `@CUTIN "ace", ` / `@TRANS "fade", `）
            string trimmedPrefix = prefix.TrimStart();
            if (doc.FileKind == EraFileKind.Kojo &&
                doc.Catalog.KojoCatalog.TryMatchActionDirective(trimmedPrefix, out var unparenAct, out string unparenArgs, out bool isParen) &&
                !isParen &&
                (trimmedPrefix.Contains(' ') || prefix.EndsWith(' ')))
            {
                fnType = unparenAct.Signature;
                displayName = "@" + (unparenAct.DirectiveName ?? unparenAct.FunctionName.ToUpperInvariant());
                calleeExpr = unparenAct.FunctionName;
                activeParam = CountTopLevelCommas(unparenArgs);
            }
            else
            {
                return null;
            }
        }
        else
        {
            displayName = calleeExpr;

            // .erc 动词签名提示（由 [EraConfig] 源生成元数据表驱动）
            if (doc.FileKind == EraFileKind.Config && TryResolveErcVerbInfo(doc, pos.Line, calleeExpr, out var ercFn, out _))
            {
                fnType = ercFn;
            }
            // .erk @HOOK(...) / @ACTION(...) 签名提示（由 [EraKojoHook] / [EraKojoCommand] 源生成表驱动）
            else if (doc.FileKind == EraFileKind.Kojo &&
                     prefix.TrimStart().StartsWith("@" + calleeExpr, StringComparison.Ordinal) &&
                     (doc.Catalog.KojoCatalog.HooksByDirectiveOrAlias.TryGetValue(calleeExpr, out var kojoHook)
                         ? (fnType = kojoHook.Signature) is not null
                         : doc.Catalog.KojoCatalog.ActionsByDirectiveOrAlias.TryGetValue(calleeExpr, out var kojoAct) &&
                           (fnType = kojoAct.Signature) is not null))
            {
                displayName = "@" + calleeExpr;
            }
            else if (Regex.Match(calleeExpr, @"^new\s+([A-Za-z_][A-Za-z0-9_]*)$") is { Success: true } newMatch)
            {
                string clsName = newMatch.Groups[1].Value;
                if (clsName == "StringBuilder")
                {
                    fnType = new FunctionType([("initial", EraType.Any, true)], doc.Catalog.NamedTypes["StringBuilder"]);
                    displayName = "new StringBuilder";
                }
                else if (FindClassDeclInDocOrImports(doc, clsName) is { } clsDecl)
                {
                    var ps = clsDecl.PrimaryCtorParams.Select(p => (p.Name, p.Type is not null ? (EraType)new PrimitiveType(FormatTypeRef(p.Type)) : EraType.Any, p.DefaultValue is not null)).ToArray();
                    fnType = new FunctionType(ps, new PrimitiveType(clsName));
                    displayName = $"new {clsName}";
                }
            }
            else if (calleeExpr.Contains('.'))
            {
                int lastDot = calleeExpr.LastIndexOf('.');
                string recv = calleeExpr[..lastDot].TrimEnd('?');
                string mem = calleeExpr[(lastDot + 1)..].Trim();
                if (string.IsNullOrEmpty(recv) &&
                    TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, prefix[..prefix.LastIndexOf('.')] + ".", out string multiRecv))
                {
                    recv = multiRecv;
                }

                var recvType = ResolveExpressionTypeForCursor(doc, pos.Line, recv);
                if (recvType is not null && ResolveMemberType(recvType.UnwrapNullable(), mem, doc) is FunctionType mf)
                {
                    fnType = mf;
                    displayName = mem;
                }
            }
            else
            {
                var resolved = ResolveExpressionTypeForCursor(doc, pos.Line, calleeExpr);
                if (resolved is FunctionType f)
                {
                    fnType = f;
                }
                else if (resolved is RecordType rec)
                {
                    fnType = new FunctionType(rec.Fields.Select(kv => (kv.Key, kv.Value, false)).ToArray(), rec);
                }
            }
        }

        if (fnType is null) return null;

        var paramInfos = fnType.Parameters
            .Select(p => new LspParameterInformation($"{p.Name}{(p.Optional ? "?" : "")}: {p.Type}"))
            .ToArray();
        string sigLabel = $"{displayName}({string.Join(", ", paramInfos.Select(p => p.Label))}): {fnType.ReturnType}";
        string? docText = ResolveSymbolDocumentation(doc.Catalog, calleeExpr)
                          ?? ResolveSymbolDocumentation(doc.Catalog, displayName.TrimStart('@'));

        var sig = new LspSignatureInformation(sigLabel, MakeDoc(docText), paramInfos);
        int clampedParam = paramInfos.Length == 0 ? 0 : Math.Min(activeParam, paramInfos.Length - 1);
        return new LspSignatureHelp([sig], 0, clampedParam);
    }

    private static int CountTopLevelCommas(string text)
    {
        int commas = 0, p = 0, b = 0, c = 0;
        bool inStr = false;
        char q = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inStr)
            {
                if (ch == q && (i == 0 || text[i - 1] != '\\')) inStr = false;
                continue;
            }
            if (ch is '"' or '\'' or '`') { inStr = true; q = ch; continue; }
            if (ch == '(') p++;
            else if (ch == ')') p = Math.Max(0, p - 1);
            else if (ch == '[') b++;
            else if (ch == ']') b = Math.Max(0, b - 1);
            else if (ch == '{') c++;
            else if (ch == '}') c = Math.Max(0, c - 1);
            else if (ch == ',' && p == 0 && b == 0 && c == 0) commas++;
        }

        return commas;
    }

    // =========================================================================
    // 6. Document Symbols (Outline)
    // =========================================================================

    public IReadOnlyList<LspDocumentSymbol> GetDocumentSymbols(AnalyzedDocument doc)
    {
        var ast = doc.CompileResult.Ast;
        if (ast is null) return [];

        var symbols = new List<LspDocumentSymbol>();
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn:
                    var fnRange = SpanToRange(fn.Span, doc.Lines);
                    string detail = doc.CompileResult.TypeInfo?.Functions.TryGetValue(fn.Name, out var ft) == true
                        ? ft.ToString()
                        : $"({string.Join(", ", fn.Parameters.Select(p => p.Name))})";
                    symbols.Add(new LspDocumentSymbol(
                        fn.Name,
                        detail,
                        doc.FileKind == EraFileKind.Kojo ? LspSymbolKind.Event : LspSymbolKind.Function,
                        fnRange,
                        fnRange));
                    break;

                case ClassDecl cls:
                    var clsRange = SpanToRange(cls.Span, doc.Lines);
                    var children = new List<LspDocumentSymbol>();
                    foreach (var cp in cls.PrimaryCtorParams)
                    {
                        if (cp.AccessModifier is null) continue;
                        var r = SpanToRange(cp.Span, doc.Lines);
                        children.Add(new LspDocumentSymbol(cp.Name, cp.Type is not null ? FormatTypeRef(cp.Type) : null, LspSymbolKind.Field, r, r));
                    }

                    foreach (var m in cls.Members)
                    {
                        var mr = SpanToRange(m.Span, doc.Lines);
                        switch (m)
                        {
                            case ClassFieldMember f:
                                children.Add(new LspDocumentSymbol(f.Name, f.Type is not null ? FormatTypeRef(f.Type) : null, LspSymbolKind.Field, mr, mr));
                                break;
                            case ClassPropertyMember p:
                                children.Add(new LspDocumentSymbol(p.Name, p.Type is not null ? FormatTypeRef(p.Type) : null, LspSymbolKind.Property, mr, mr));
                                break;
                            case ClassMethodMember mm:
                                children.Add(new LspDocumentSymbol(mm.Name, $"({string.Join(", ", mm.Parameters.Select(p => p.Name))})", LspSymbolKind.Method, mr, mr));
                                break;
                        }
                    }

                    symbols.Add(new LspDocumentSymbol(
                        cls.Name,
                        cls.IsPartial ? "partial class" : "class",
                        LspSymbolKind.Class,
                        clsRange,
                        clsRange,
                        children));
                    break;

                case RecordDecl rec:
                    var recRange = SpanToRange(rec.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol(rec.Name, "record", LspSymbolKind.Struct, recRange, recRange));
                    break;

                case InterfaceDecl iface:
                    var ifRange = SpanToRange(iface.Span, doc.Lines);
                    var ifChildren = iface.Methods
                        .Select(m =>
                        {
                            var r = SpanToRange(m.Span, doc.Lines);
                            return new LspDocumentSymbol(m.Name, null, LspSymbolKind.Method, r, r);
                        }).ToList();
                    symbols.Add(new LspDocumentSymbol(iface.Name, "interface", LspSymbolKind.Interface, ifRange, ifRange, ifChildren));
                    break;

                case EnumDecl en:
                    var enRange = SpanToRange(en.Span, doc.Lines);
                    var enChildren = en.Members
                        .Select(m =>
                        {
                            var r = SpanToRange(m.Span, doc.Lines);
                            return new LspDocumentSymbol(m.Name, null, LspSymbolKind.EnumMember, r, r);
                        }).ToList();
                    symbols.Add(new LspDocumentSymbol(en.Name, "enum", LspSymbolKind.Enum, enRange, enRange, enChildren));
                    break;

                case IncludeDecl inc:
                    var incRange = SpanToRange(inc.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol($"includes(\"{inc.Path}\")", "includes", LspSymbolKind.Module, incRange, incRange));
                    break;

                case DefaultsDecl def:
                    var defFullRange = SpanToRange(def.Span, doc.Lines);
                    int defHeadLine = defFullRange.Start.Line;
                    var defSelRange = new LspRange(
                        defFullRange.Start,
                        new LspPosition(defHeadLine, doc.Lines.Length > defHeadLine ? doc.Lines[defHeadLine].Length : defFullRange.End.Character));
                    string defLabel = def.ResetInherited
                        ? "no_auto_defaults()"
                        : string.IsNullOrEmpty(def.TargetKind) ? "defaults()" : $"defaults(\"{def.TargetKind}\")";
                    symbols.Add(new LspDocumentSymbol(defLabel, "defaults", LspSymbolKind.Namespace, defFullRange, defSelRange));
                    break;

                case ConfigDecl cfg:
                    var cfgFullRange = SpanToRange(cfg.Span, doc.Lines);
                    int cfgHeadLine = cfgFullRange.Start.Line;
                    var cfgSelRange = new LspRange(
                        cfgFullRange.Start,
                        new LspPosition(cfgHeadLine, doc.Lines.Length > cfgHeadLine ? doc.Lines[cfgHeadLine].Length : cfgFullRange.End.Character));
                    string label = string.IsNullOrEmpty(cfg.Key) ? $"{cfg.Kind}()" : $"{cfg.Kind}(\"{cfg.Key}\")";
                    symbols.Add(new LspDocumentSymbol(label, cfg.Kind, LspSymbolKind.Object, cfgFullRange, cfgSelRange));
                    break;

                case TopLevelStmtDecl { Statement: VarDeclStmt v }:
                    var vRange = SpanToRange(v.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol(v.Name, v.IsConst ? "const" : "let", v.IsConst ? LspSymbolKind.Constant : LspSymbolKind.Variable, vRange, vRange));
                    break;
            }
        }

        return symbols;
    }

    // =========================================================================
    // 7. Inlay Hints
    // =========================================================================

    public IReadOnlyList<LspInlayHint> GetInlayHints(AnalyzedDocument doc, LspRange? requestedRange)
    {
        if (!_workspace.EnableInlayHints || doc.FileKind != EraFileKind.Script) return [];
        var typeInfo = doc.CompileResult.TypeInfo;
        if (typeInfo is null || typeInfo.TypeHints.Count == 0) return [];

        var hints = new List<LspInlayHint>();
        var usedPositions = new HashSet<(int Line, int Col)>();

        foreach (var h in typeInfo.TypeHints)
        {
            if (h.Kind != TypeHintKind.Variable) continue;
            if (h.InferredType == EraType.Any || h.InferredType == EraType.Void) continue;
            if (h.Name.StartsWith("__", StringComparison.Ordinal)) continue;

            int lineIdx = h.Span.Line - 1;
            if (lineIdx < 0 || lineIdx >= doc.Lines.Length) continue;
            if (requestedRange is not null &&
                (lineIdx < requestedRange.Start.Line || lineIdx > requestedRange.End.Line))
            {
                continue;
            }

            string lineText = doc.Lines[lineIdx];
            var m = Regex.Match(lineText, $@"\b(?:const|let|local)\s+({Regex.Escape(h.Name)})\b(?!\s*:)");
            if (!m.Success) continue;

            int insertCol = m.Groups[1].Index + m.Groups[1].Length;
            if (!usedPositions.Add((lineIdx, insertCol))) continue;

            string typeStr = h.InferredType.ToString();
            if (typeStr.Length > 40) typeStr = typeStr[..37] + "...";

            hints.Add(new LspInlayHint(
                new LspPosition(lineIdx, insertCol),
                $": {typeStr}",
                LspInlayHintKind.Type,
                PaddingLeft: false,
                PaddingRight: true));
        }

        return hints;
    }

    // =========================================================================
    // 8. Semantic Tokens (full)
    // =========================================================================

    public LspSemanticTokens GetSemanticTokens(AnalyzedDocument doc)
    {
        if (doc.FileKind == EraFileKind.Kojo)
        {
            return new LspSemanticTokens([]);
        }

        var (tokens, _) = EraLexer.Tokenize(doc.Text, doc.FilePath, customConfigKindAliases: doc.Catalog.CustomConfigKindAliases);
        if (tokens.Count == 0) return new LspSemanticTokens([]);

        var knownTypes = CollectAllKnownTypes(doc);
        var typeInfo = doc.CompileResult.TypeInfo;
        var ast = doc.CompileResult.Ast;

        var funcNames = new HashSet<string>(StringComparer.Ordinal);
        var constNames = new HashSet<string>(StringComparer.Ordinal);
        var paramNames = new HashSet<string>(StringComparer.Ordinal);

        if (typeInfo is not null)
        {
            foreach (string fn in typeInfo.Functions.Keys) funcNames.Add(fn);
        }

        if (ast is not null)
        {
            CollectSemanticNameHints(ast, funcNames, constNames, paramNames);
        }

        var rawTokens = new List<(int Line, int Col, int Len, int Type, int Mods)>(tokens.Count / 2);

        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Span.Line < 1 || tok.Span.Column < 1 || tok.Span.Length <= 0) continue;

            int line = tok.Span.Line - 1;
            int col = tok.Span.Column - 1;
            int len = tok.Span.Length;
            EraTokenKind? prev = i > 0 ? tokens[i - 1].Kind : null;
            EraTokenKind? next = i + 1 < tokens.Count ? tokens[i + 1].Kind : null;

            if (tok.Kind is EraTokenKind.HashAssert or EraTokenKind.HashRun or EraTokenKind.HashComplete or EraTokenKind.HashThrough)
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeMacro, 0));
                continue;
            }

            if (tok.Kind != EraTokenKind.Identifier) continue;

            if (prev == EraTokenKind.At)
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeDecorator, 0));
                continue;
            }

            if (prev is EraTokenKind.Dot or EraTokenKind.QuestionDot)
            {
                int mType = next == EraTokenKind.LParen
                    ? LspSemanticTokenLegend.TypeMethod
                    : LspSemanticTokenLegend.TypeProperty;
                rawTokens.Add((line, col, len, mType, 0));
                continue;
            }

            if (knownTypes.TryGetValue(tok.Text, out var kt))
            {
                int semType = kt switch
                {
                    ClassType => LspSemanticTokenLegend.TypeClass,
                    EnumType => LspSemanticTokenLegend.TypeEnum,
                    InterfaceType => LspSemanticTokenLegend.TypeInterface,
                    RecordType => LspSemanticTokenLegend.TypeStruct,
                    _ => LspSemanticTokenLegend.TypeType,
                };
                int mods = tok.Text is "StringBuilder" or "Chara" or "World" ? LspSemanticTokenLegend.ModDefaultLibrary : 0;
                rawTokens.Add((line, col, len, semType, mods));
                continue;
            }

            if (next == EraTokenKind.LParen || funcNames.Contains(tok.Text))
            {
                int mods = prev == EraTokenKind.Function ? LspSemanticTokenLegend.ModDeclaration : 0;
                if (doc.Catalog.Globals.ContainsKey(tok.Text)) mods |= LspSemanticTokenLegend.ModDefaultLibrary;
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeFunction, mods));
                continue;
            }

            if (doc.Catalog.Globals.TryGetValue(tok.Text, out var gt))
            {
                int st = gt is HostObjectType { IsCharacter: false }
                    ? LspSemanticTokenLegend.TypeNamespace
                    : LspSemanticTokenLegend.TypeVariable;
                rawTokens.Add((line, col, len, st, LspSemanticTokenLegend.ModReadonly | LspSemanticTokenLegend.ModDefaultLibrary));
                continue;
            }

            if (paramNames.Contains(tok.Text))
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeParameter, 0));
                continue;
            }

            if (constNames.Contains(tok.Text))
            {
                rawTokens.Add((line, col, len, LspSemanticTokenLegend.TypeVariable, LspSemanticTokenLegend.ModReadonly));
            }
        }

        rawTokens.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Col.CompareTo(b.Col));

        var data = new int[rawTokens.Count * 5];
        int prevLine = 0;
        int prevCol = 0;
        for (int i = 0; i < rawTokens.Count; i++)
        {
            var t = rawTokens[i];
            int dLine = t.Line - prevLine;
            int dCol = dLine == 0 ? t.Col - prevCol : t.Col;
            data[i * 5 + 0] = dLine;
            data[i * 5 + 1] = dCol;
            data[i * 5 + 2] = t.Len;
            data[i * 5 + 3] = t.Type;
            data[i * 5 + 4] = t.Mods;
            prevLine = t.Line;
            prevCol = t.Col;
        }

        return new LspSemanticTokens(data);
    }

}
