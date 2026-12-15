using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Lsp.Services.Kojo;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    public LspLocation? GetDefinition(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (string.IsNullOrEmpty(line)) return null;

        if (KojoTextSymbols.At(doc, pos) is { } textKey) return KojoTextSymbols.Definition(doc, textKey.Key);
        if (KojoLabelSymbols.Definition(doc, pos) is { } label) return label;
        if (KojoSymbols.AliasAt(doc, pos) is { } alias)
        {
            var story = doc.CompileResult.Ast!;
            if (alias.Declaration && _workspace.Characters.TryGetValue(story.KojoSpeakerAliases[alias.Name], out var actor))
                return ToLocation(actor.FilePath, actor.Span);
            var declared = story.KojoAliases.First(site => site.Declaration && site.Name == alias.Name);
            return new(doc.Uri, KojoSymbols.AliasRange(declared));
        }
        if (KojoSectionSymbols.At(doc, pos) is { } site && _sections.Resolve(doc, site) is { } section)
            return section.Location;
        if (KojoLocalSymbols.At(doc, pos) is { } local) return new(doc.Uri, KojoLocalSymbols.Declaration(local));
        var entities = _workspace.Entities;
        if (entities.At(doc.FilePath, pos) is { } key) return entities.Definition(key);

        // 1. 字符串路径跳转：import ... from "./models.ers" / "../lua/plain_utils.lua" / includes("../base_defaults.erc")
        if (TryGetStringLiteralAt(line, pos.Character, out string strVal))
        {
            string? resolved = _workspace.ResolvePath(doc, strVal);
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
                var recvType = _types.ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr)?.UnwrapNullable();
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

    public IReadOnlyList<LspDocumentSymbol> GetDocumentSymbols(AnalyzedDocument doc)
    {
        var ast = doc.CompileResult.Ast;
        if (ast is null) return [];

        // 调用的 Span 可能只覆盖函数名。大纲的完整范围必须包含用户点击时选中的键或段名。
        LspRange HeaderRange(SourceSpan span)
        {
            var start = SpanToRange(span, doc.Lines).Start;
            return new(start, new(start.Line, doc.Lines[start.Line].Length));
        }

        var symbols = new List<LspDocumentSymbol>();
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case KojoTextDecl text:
                    var header = HeaderRange(text.Span);
                    symbols.Add(new LspDocumentSymbol(text.Key, "@TEXT", LspSymbolKind.Constant,
                        header, KojoTextSymbols.KeyRange(text, doc.Lines)));
                    break;

                case KojoStateDecl state:
                    var stateRange = SpanToRange(state.Span, doc.Lines);
                    symbols.Add(new LspDocumentSymbol(state.Name, "@STATE", LspSymbolKind.Variable, stateRange, stateRange));
                    break;

                case FunctionDecl fn:
                    var fnRange = doc.FileKind == EraFileKind.Kojo ? HeaderRange(fn.Span) : SpanToRange(fn.Span, doc.Lines);
                    string detail = doc.CompileResult.TypeInfo?.Functions.TryGetValue(fn.Name, out var ft) == true
                        ? ft.ToString()
                        : $"({string.Join(", ", fn.Parameters.Select(p => p.Name))})";
                    symbols.Add(new LspDocumentSymbol(
                        fn.Name,
                        detail,
                        doc.FileKind == EraFileKind.Kojo ? LspSymbolKind.Event : LspSymbolKind.Function,
                        fnRange,
                        ast.KojoSections.FirstOrDefault(s => s.Declaration && s.Span.Line == fn.Span.Line) is { } headerSite
                            ? KojoSectionSymbols.Range(headerSite) : fnRange));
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
                    var defFullRange = HeaderRange(def.Span);
                    string defLabel = def.ResetInherited
                        ? "no_auto_defaults()"
                        : string.IsNullOrEmpty(def.TargetKind) ? "defaults()" : $"defaults(\"{def.TargetKind}\")";
                    symbols.Add(new LspDocumentSymbol(defLabel, "defaults", LspSymbolKind.Namespace, defFullRange, defFullRange));
                    break;

                case ConfigDecl cfg:
                    var cfgFullRange = HeaderRange(cfg.Span);
                    var cfgSelRange = cfg.KeySpan is { } key && key.Line == cfg.Span.Line
                        ? SpanToRange(key, doc.Lines) : cfgFullRange;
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

        var knownTypes = _types.CollectAllKnownTypes(doc);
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
