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
    // Definition Lookup Helpers
    // =========================================================================

    private LspLocation? FindTopLevelDeclarationLocation(AnalyzedDocument doc, string name)
    {
        if (doc.CompileResult.Ast is { } ast)
        {
            var localDecl = FindDeclSpanInAst(ast, name);
            if (localDecl is not null) return ToLocation(doc.FilePath, localDecl.Value);
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            if (targetPath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            {
                var luaLoc = FindSymbolInLuaFile(targetPath, name);
                if (luaLoc is not null) return luaLoc;
                continue;
            }

            var targetAst = _workspace.GetParsedAst(targetPath);
            if (targetAst is null) continue;
            var span = FindDeclSpanInAst(targetAst, name);
            if (span is not null) return ToLocation(targetPath, span.Value);
        }

        return null;
    }

    private LspLocation? FindSymbolInLuaFile(string luaFilePath, string symbolName)
    {
        string? src = _workspace.GetDocumentText(luaFilePath);
        if (string.IsNullOrEmpty(src)) return null;

        string[] lines = EraLspWorkspace.SplitLines(src);
        string escaped = Regex.Escape(symbolName);
        var pattern = new Regex($@"(?:\bfunction\s+(?:[A-Za-z_][A-Za-z0-9_]*[.:])?{escaped}\b|\b[A-Za-z_][A-Za-z0-9_]*\.{escaped}\s*=|\blocal\s+{escaped}\s*=)");
        for (int i = 0; i < lines.Length; i++)
        {
            var m = pattern.Match(lines[i]);
            if (m.Success)
            {
                return new LspLocation(
                    EraLspWorkspace.FilePathToUri(luaFilePath),
                    new LspRange(new LspPosition(i, m.Index), new LspPosition(i, m.Index + m.Length)));
            }
        }

        return null;
    }

    private LspLocation? FindClassMemberDefinition(AnalyzedDocument doc, string className, string memberName)
    {
        static SourceSpan? SearchAst(EraScriptFile ast, string clsName, string memName)
        {
            foreach (var d in ast.Declarations)
            {
                if (d is not ClassDecl cls || cls.Name != clsName) continue;
                foreach (var cp in cls.PrimaryCtorParams)
                {
                    if (cp.Name == memName) return cp.Span;
                }

                foreach (var m in cls.Members)
                {
                    switch (m)
                    {
                        case ClassFieldMember f when f.Name == memName: return f.Span;
                        case ClassPropertyMember p when p.Name == memName: return p.Span;
                        case ClassMethodMember mm when mm.Name == memName: return mm.Span;
                    }
                }
            }

            return null;
        }

        if (doc.CompileResult.Ast is { } ast)
        {
            var s = SearchAst(ast, className, memberName);
            if (s is not null) return ToLocation(doc.FilePath, s.Value);
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            var tAst = _workspace.GetParsedAst(targetPath);
            if (tAst is null) continue;
            var s = SearchAst(tAst, className, memberName);
            if (s is not null) return ToLocation(targetPath, s.Value);
        }

        return null;
    }

    private ClassDecl? FindClassDeclInDocOrImports(AnalyzedDocument doc, string className)
    {
        if (doc.CompileResult.Ast is { } ast)
        {
            var found = ast.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            var tAst = _workspace.GetParsedAst(targetPath);
            var found = tAst?.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        return null;
    }

    private static SourceSpan? FindDeclSpanInAst(EraScriptFile ast, string name)
    {
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn when fn.Name == name: return fn.Span;
                case ClassDecl cls when cls.Name == name: return cls.Span;
                case RecordDecl rec when rec.Name == name: return rec.Span;
                case InterfaceDecl iface when iface.Name == name: return iface.Span;
                case EnumDecl en when en.Name == name: return en.Span;
                case ConfigDecl cfg when cfg.Key == name: return cfg.Span;
                case TopLevelStmtDecl { Statement: VarDeclStmt v } when v.Name == name: return v.Span;
            }
        }

        return null;
    }

    private static SourceSpan? FindLocalDeclarationSpan(EraScriptFile ast, int cursorLine1, string name)
    {
        SourceSpan? best = null;

        void WalkBlock(BlockStmt blk)
        {
            foreach (var st in blk.Statements)
            {
                if (st.Span.Line > cursorLine1) break;
                switch (st)
                {
                    case VarDeclStmt v when v.Name == name:
                        best = v.Span;
                        break;
                    case ForOfStmt fof when fof.Span.Line <= cursorLine1:
                        if (fof.VarName == name || fof.IndexVarName == name) best = fof.Span;
                        WalkBlock(fof.Body);
                        break;
                    case ForRangeStmt fr when fr.Span.Line <= cursorLine1:
                        if (fr.VarName == name || fr.IndexVarName == name) best = fr.Span;
                        WalkBlock(fr.Body);
                        break;
                    case IfStmt ifs:
                        if (ifs.ThenBranch is BlockStmt tb) WalkBlock(tb);
                        if (ifs.ElseBranch is BlockStmt eb) WalkBlock(eb);
                        break;
                    case WhileStmt ws:
                        WalkBlock(ws.Body);
                        break;
                    case BlockStmt inner:
                        WalkBlock(inner);
                        break;
                }
            }
        }

        foreach (var decl in ast.Declarations)
        {
            if (decl is FunctionDecl fn && fn.Span.Line <= cursorLine1)
            {
                foreach (var p in fn.Parameters)
                {
                    if (p.Name == name) best = p.Span;
                }

                WalkBlock(fn.Body);
            }
            else if (decl is ClassDecl cls && cls.Span.Line <= cursorLine1)
            {
                foreach (var m in cls.Members.OfType<ClassMethodMember>())
                {
                    if (m.Span.Line <= cursorLine1)
                    {
                        foreach (var p in m.Parameters)
                        {
                            if (p.Name == name) best = p.Span;
                        }

                        WalkBlock(m.Body);
                    }
                }
            }
        }

        return best;
    }

    private LspLocation ToLocation(string filePath, SourceSpan span)
    {
        string? text = _workspace.GetDocumentText(filePath);
        string[] lines = text is not null ? EraLspWorkspace.SplitLines(text) : [];
        return new LspLocation(EraLspWorkspace.FilePathToUri(filePath), SpanToRange(span, lines));
    }

    private bool TryFindErcEntity(string key, out ErcEntityInfo? info)
    {
        if (_workspace.Characters.TryGetValue(key, out info)) return true;
        if (_workspace.Talents.TryGetValue(key, out info)) return true;
        if (_workspace.Flags.TryGetValue(key, out info)) return true;
        if (_workspace.Items.TryGetValue(key, out info)) return true;
        if (_workspace.Locations.TryGetValue(key, out info)) return true;
        if (_workspace.Games.TryGetValue(key, out info)) return true;
        info = null;
        return false;
    }

    // =========================================================================
    // Import / Path / Text Parsing Utilities
    // =========================================================================

    private List<LspCompletionItem> CompleteRelativePaths(AnalyzedDocument doc, string partialPath)
    {
        string? baseDir = Path.GetDirectoryName(doc.FilePath);
        if (string.IsNullOrEmpty(baseDir)) return [];

        string dirPart = "";
        int lastSlash = partialPath.LastIndexOf('/');
        if (lastSlash >= 0) dirPart = partialPath[..(lastSlash + 1)];

        string searchDir = string.IsNullOrEmpty(dirPart)
            ? baseDir
            : Path.GetFullPath(Path.Combine(baseDir, dirPart));
        if (!Directory.Exists(searchDir)) return [];

        var items = new List<LspCompletionItem>();
        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(searchDir))
            {
                string name = Path.GetFileName(subDir);
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules") continue;
                items.Add(new LspCompletionItem(name + "/", LspCompletionItemKind.File, "目录"));
            }

            foreach (string file in Directory.EnumerateFiles(searchDir))
            {
                if (PathEquals(file, doc.FilePath)) continue;
                string ext = Path.GetExtension(file);
                if (ext.Equals(".ers", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".erc", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".erk", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".lua", StringComparison.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    string label = ext.Equals(".lua", StringComparison.OrdinalIgnoreCase) ? "原生 Lua 模块 (.lua)" : $"EraScript 文件 ({ext})";
                    items.Add(new LspCompletionItem(name, LspCompletionItemKind.File, label));
                }
            }
        }
        catch
        {
            // 忽略文件系统访问异常
        }

        return items;
    }

    private List<LspCompletionItem> CompleteImportSymbols(AnalyzedDocument doc, string modulePath)
    {
        string? resolved = EraLspWorkspace.ResolveRelativeModulePath(Path.GetDirectoryName(doc.FilePath), modulePath);
        if (resolved is null) return [];

        EraModuleExports? exports = _workspace.GetModuleExportsForPath(resolved);
        if (exports is null) return [];

        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in exports.NamedTypes)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        foreach (var (k, v) in exports.Values)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        return items;
    }

    private static bool TryGetPathCompletionContext(string prefix, out string partialPath)
    {
        var m = Regex.Match(prefix, @"(?:\b(?:from|FROM|includes)\s*\(?\s*)""([^""]*)$");
        if (m.Success)
        {
            partialPath = m.Groups[1].Value;
            return true;
        }

        partialPath = "";
        return false;
    }

    private static bool TryGetImportSymbolsContext(string line, int col, out string? modulePath)
    {
        var m = Regex.Match(line, @"\b(?:import|@IMPORT)\s*\{([^}]*)\}\s*(?:from|FROM)\s*""([^""]+)""");
        if (m.Success)
        {
            int braceStart = m.Groups[1].Index;
            int braceEnd = braceStart + m.Groups[1].Length;
            if (col >= braceStart && col <= braceEnd)
            {
                modulePath = m.Groups[2].Value;
                return true;
            }
        }

        modulePath = null;
        return false;
    }

    private static bool TryStripKojoScriptPrefix(string trimmedPrefix, out string scriptPrefix)
    {
        foreach (string kw in new[] { "@ELSEIF ", "@ELSE IF ", "@DO ", "@IF ", "@RETURN " })
        {
            if (trimmedPrefix.StartsWith(kw, StringComparison.Ordinal))
            {
                scriptPrefix = trimmedPrefix[kw.Length..];
                return true;
            }
        }

        scriptPrefix = "";
        return false;
    }

    private static bool IsTypeAnnotationPosition(string prefix)
    {
        // 匹配 `x: |` / `foo(a: |` / `function f(): |` / `let x: |`，但排除对象字面量 `{ key: val }` 与 `switch` / `? :`
        if (Regex.IsMatch(prefix, @"\b(?:let|const|public|private|readonly|static)\s+[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"\)\s*:\s*[A-Za-z0-9_]*$"))
        {
            return true;
        }

        if (Regex.IsMatch(prefix, @"(?:\(|,)\s*(?:public\s+|private\s+|readonly\s+)*[A-Za-z_][A-Za-z0-9_]*\s*:\s*[A-Za-z0-9_]*$") &&
            !prefix.Contains('{'))
        {
            return true;
        }

        return false;
    }

    private static bool TryExtractMemberAccessReceiverMultiline(string[] lines, int lineIdx, string prefix, out string receiverExpr)
    {
        if (TryExtractMemberAccessReceiver(prefix, out receiverExpr))
        {
            return true;
        }

        // 支持多行链式调用：`sb.append_line("x")\n  .indent()\n  .` 或 `  .app|`
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;
        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        string beforeDot = prefix[..(end - 1)].TrimEnd('?').Trim();
        if (!string.IsNullOrEmpty(beforeDot))
        {
            return false;
        }

        // 向上拼接延续链条，直到遇到不是以 `.` 开头的首行接收者
        var parts = new Stack<string>();
        int startPrev = Math.Min(lineIdx - 1, lines.Length - 1);
        for (int i = startPrev; i >= Math.Max(0, startPrev - 20); i--)
        {
            string prevTrimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(prevTrimmed) || prevTrimmed.StartsWith("//", StringComparison.Ordinal))
            {
                break;
            }

            if (prevTrimmed.StartsWith('.') || prevTrimmed.StartsWith("?.", StringComparison.Ordinal))
            {
                parts.Push(prevTrimmed);
                continue;
            }

            // 首行可能是 `sb.append_line(...)` 或 `const x = sb.append(...)`
            string head = ExtractReceiverBeforeDot(prevTrimmed + ".");
            if (!string.IsNullOrEmpty(head))
            {
                parts.Push(head);
            }

            break;
        }

        if (parts.Count == 0)
        {
            receiverExpr = "";
            return false;
        }

        receiverExpr = string.Concat(parts);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    private static bool TryExtractMemberAccessReceiver(string prefix, out string receiverExpr)
    {
        int end = prefix.Length;
        while (end > 0 && IsIdentChar(prefix[end - 1])) end--;

        if (end <= 0 || prefix[end - 1] != '.')
        {
            receiverExpr = "";
            return false;
        }

        string beforeDot = prefix[..end];
        receiverExpr = ExtractReceiverBeforeDot(beforeDot);
        return !string.IsNullOrEmpty(receiverExpr);
    }

    private static string ExtractReceiverBeforeDot(string beforeDot)
    {
        int i = beforeDot.Length;
        if (i > 0 && beforeDot[i - 1] == '.') i--;
        if (i > 0 && beforeDot[i - 1] == '?') i--;
        while (i > 0 && char.IsWhiteSpace(beforeDot[i - 1])) i--;

        int end = i;
        int parenDepth = 0;
        int bracketDepth = 0;

        while (i > 0)
        {
            char c = beforeDot[i - 1];
            if (c == ')') { parenDepth++; i--; continue; }
            if (c == '(')
            {
                if (parenDepth == 0) break;
                parenDepth--;
                i--;
                continue;
            }

            if (c == ']') { bracketDepth++; i--; continue; }
            if (c == '[')
            {
                if (bracketDepth == 0) break;
                bracketDepth--;
                i--;
                continue;
            }

            if (parenDepth > 0 || bracketDepth > 0)
            {
                i--;
                continue;
            }

            if (IsIdentChar(c) || c == '.' || c == '?')
            {
                i--;
                continue;
            }

            break;
        }

        string raw = beforeDot[i..end].Trim();
        string before = beforeDot[..i].TrimEnd();
        if (before.EndsWith("new", StringComparison.Ordinal) &&
            (before.Length == 3 || !IsIdentChar(before[^4])))
        {
            raw = "new " + raw;
        }

        return raw;
    }

    private static bool TryExtractCallContext(string prefix, out string calleeExpr, out int activeParam)
    {
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;
        int commas = 0;
        bool inString = false;
        char quote = '\0';

        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            char c = prefix[i];
            if (inString)
            {
                if (c == quote && (i == 0 || prefix[i - 1] != '\\')) inString = false;
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == ')') parenDepth++;
            else if (c == ']') bracketDepth++;
            else if (c == '}') braceDepth++;
            else if (c == '[' && bracketDepth > 0) bracketDepth--;
            else if (c == '{' && braceDepth > 0) braceDepth--;
            else if (c == ',')
            {
                if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0) commas++;
            }
            else if (c == '(')
            {
                if (parenDepth == 0)
                {
                    string beforeParen = prefix[..i].TrimEnd();
                    string recv = ExtractReceiverBeforeDot(beforeParen + ".");
                    if (!string.IsNullOrEmpty(recv))
                    {
                        calleeExpr = recv;
                        activeParam = commas;
                        return true;
                    }

                    break;
                }

                parenDepth--;
            }
        }

        calleeExpr = "";
        activeParam = 0;
        return false;
    }

    private static List<string> SplitMemberChain(string expr)
    {
        var list = new List<string>();
        int start = 0;
        int pDepth = 0;
        int bDepth = 0;
        bool inStr = false;
        char quote = '\0';

        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (inStr)
            {
                if (c == quote && (i == 0 || expr[i - 1] != '\\')) inStr = false;
                continue;
            }

            if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
            if (c == '(') pDepth++;
            else if (c == ')') pDepth = Math.Max(0, pDepth - 1);
            else if (c == '[') bDepth++;
            else if (c == ']') bDepth = Math.Max(0, bDepth - 1);
            else if (c == '.' && pDepth == 0 && bDepth == 0)
            {
                string seg = expr[start..i].Trim().TrimEnd('?');
                if (!string.IsNullOrEmpty(seg)) list.Add(seg);
                start = i + 1;
            }
        }

        string tail = expr[start..].Trim().TrimEnd('?');
        if (!string.IsNullOrEmpty(tail)) list.Add(tail);
        return list;
    }

    private static string ExtractLeadingIdent(string seg)
    {
        int i = 0;
        while (i < seg.Length && IsIdentChar(seg[i])) i++;
        return seg[..i];
    }

    private static string? DetectActiveConfigBlockKind(
        string[] lines,
        int cursorLine,
        HostTypeCatalog? catalog = null)
    {
        for (int i = Math.Min(cursorLine, lines.Length - 1); i >= 0; i--)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^[\p{L}_][\p{L}\p{Nd}_]*_end\s*\(\s*\)$") ||
                Regex.IsMatch(trimmed, @"^(?:includes|no_auto_defaults)\s*\("))
            {
                return null;
            }

            var defMatch = Regex.Match(trimmed, @"^defaults\s*\(\s*(?:""([^""]+)""|([\p{L}_][\p{L}\p{Nd}_]*))?\s*\)");
            if (defMatch.Success)
            {
                string? target = defMatch.Groups[1].Success
                    ? defMatch.Groups[1].Value
                    : defMatch.Groups[2].Success
                        ? defMatch.Groups[2].Value
                        : null;
                if (target is not null &&
                    catalog is not null &&
                    catalog.CustomConfigKindAliases.TryGetValue(target, out string? canonicalTarget))
                {
                    return canonicalTarget;
                }

                return target ?? "defaults";
            }

            var m = Regex.Match(trimmed, @"^([\p{L}_][\p{L}\p{Nd}_]*)\s*\(");
            if (m.Success)
            {
                string head = m.Groups[1].Value;
                if (catalog is not null && catalog.CustomConfigKindAliases.TryGetValue(head, out string? canonicalHead))
                {
                    return canonicalHead;
                }

                if (EraLexer.BuiltInConfigKinds.Contains(head) ||
                    head == "mod" ||
                    (catalog?.ConfigDesugarCatalog.IsConfigKind(head) ?? false) ||
                    (catalog?.CustomConfigKinds.Contains(head) ?? false))
                {
                    return head;
                }
            }
        }

        return null;
    }

    private static bool IsInsideMultilineDoBlock(string[] lines, int cursorLine)
    {
        int depth = 0;
        bool insideDo = false;
        for (int i = 0; i <= Math.Min(cursorLine, lines.Length - 1); i++)
        {
            string trimmed = lines[i].Trim();
            if (!insideDo && Regex.IsMatch(trimmed, @"^@DO\s*\{"))
            {
                insideDo = true;
                depth = 0;
            }

            if (insideDo)
            {
                foreach (char c in lines[i])
                {
                    if (c == '{') depth++;
                    else if (c == '}') depth--;
                }

                if (i < cursorLine && depth <= 0) insideDo = false;
            }
        }

        return insideDo && depth > 0;
    }

    private static bool TryGetWordRangeAt(string line, int col, out string word, out int start, out int end)
    {
        col = Math.Clamp(col, 0, line.Length);
        if (col == line.Length && col > 0 && IsIdentChar(line[col - 1])) col--;
        else if (col > 0 && !IsIdentChar(line[col]) && IsIdentChar(line[col - 1])) col--;

        if (col >= line.Length || !IsIdentChar(line[col]))
        {
            word = "";
            start = end = col;
            return false;
        }

        start = col;
        while (start > 0 && IsIdentChar(line[start - 1])) start--;
        end = col + 1;
        while (end < line.Length && IsIdentChar(line[end])) end++;
        word = line[start..end];
        return word.Length > 0;
    }

    private static bool TryGetStringLiteralAt(string line, int col, out string value)
    {
        bool inStr = false;
        int start = -1;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                if (!inStr)
                {
                    inStr = true;
                    start = i + 1;
                }
                else
                {
                    if (col >= start && col <= i)
                    {
                        value = line[start..i];
                        return true;
                    }

                    inStr = false;
                }
            }
        }

        value = "";
        return false;
    }

    private static bool IsCursorInsideBlock(string[] lines, int startLine1, int cursorLine1, bool isIndentBased)
    {
        if (cursorLine1 < startLine1) return false;
        if (isIndentBased) return true;

        int startIdx = Math.Max(0, startLine1 - 1);
        int cursorIdx = Math.Clamp(cursorLine1 - 1, 0, Math.Max(0, lines.Length - 1));
        int depth = 0;
        bool sawOpen = false;
        bool inStr = false;
        char quote = '\0';

        for (int i = startIdx; i < lines.Length; i++)
        {
            string l = lines[i];
            for (int cIdx = 0; cIdx < l.Length; cIdx++)
            {
                char c = l[cIdx];
                if (!inStr && c == '/' && cIdx + 1 < l.Length && l[cIdx + 1] == '/') break;
                if (inStr)
                {
                    if (c == quote && (cIdx == 0 || l[cIdx - 1] != '\\')) inStr = false;
                    continue;
                }

                if (c is '"' or '\'' or '`') { inStr = true; quote = c; continue; }
                if (c == '{') { depth++; sawOpen = true; }
                else if (c == '}')
                {
                    depth--;
                    if (sawOpen && depth <= 0)
                    {
                        // 块的结束行就是 i
                        return cursorIdx <= i;
                    }
                }
            }

            if (i >= cursorIdx && sawOpen && depth > 0)
            {
                return true;
            }
        }

        return sawOpen && depth > 0;
    }

    private static void CollectSemanticNameHints(
        EraScriptFile ast,
        HashSet<string> funcNames,
        HashSet<string> constNames,
        HashSet<string> paramNames)
    {
        void WalkBlock(BlockStmt blk)
        {
            foreach (var st in blk.Statements)
            {
                switch (st)
                {
                    case VarDeclStmt { IsConst: true } v:
                        constNames.Add(v.Name);
                        break;
                    case IfStmt ifs:
                        if (ifs.ThenBranch is BlockStmt tb) WalkBlock(tb);
                        if (ifs.ElseBranch is BlockStmt eb) WalkBlock(eb);
                        break;
                    case WhileStmt ws:
                        WalkBlock(ws.Body);
                        break;
                    case ForOfStmt fof:
                        WalkBlock(fof.Body);
                        break;
                    case ForRangeStmt fr:
                        WalkBlock(fr.Body);
                        break;
                }
            }
        }

        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl fn:
                    funcNames.Add(fn.Name);
                    foreach (var p in fn.Parameters) paramNames.Add(p.Name);
                    WalkBlock(fn.Body);
                    break;
                case ClassDecl cls:
                    foreach (var cp in cls.PrimaryCtorParams) paramNames.Add(cp.Name);
                    foreach (var mm in cls.Members.OfType<ClassMethodMember>())
                    {
                        foreach (var p in mm.Parameters) paramNames.Add(p.Name);
                        WalkBlock(mm.Body);
                    }

                    break;
                case TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v }:
                    constNames.Add(v.Name);
                    break;
            }
        }
    }

    private static string BuildCallSnippet(string name, FunctionType fn)
    {
        var reqParams = fn.Parameters.Where(p => !p.Optional).ToArray();
        if (reqParams.Length == 0)
        {
            return fn.Parameters.Count == 0 ? $"{name}()" : $"{name}($0)";
        }

        var parts = reqParams.Select((p, idx) => $"${{{idx + 1}:{p.Name}}}");
        return $"{name}({string.Join(", ", parts)})";
    }

    private static int TypeToCompletionKind(EraType type) => type switch
    {
        FunctionType => LspCompletionItemKind.Function,
        ClassType => LspCompletionItemKind.Class,
        InterfaceType => LspCompletionItemKind.Interface,
        EnumType => LspCompletionItemKind.Enum,
        RecordType => LspCompletionItemKind.Struct,
        HostObjectType { IsCharacter: false } => LspCompletionItemKind.Module,
        _ => LspCompletionItemKind.Variable,
    };

    private static string FormatTypeRef(EraTypeRef tr) => tr switch
    {
        SimpleTypeRef s => s.Name,
        NullableTypeRef n => FormatTypeRef(n.Inner) + "?",
        ArrayTypeRef a => FormatTypeRef(a.Element) + "[]",
        GenericTypeRef g => $"{g.Name}<{string.Join(", ", g.TypeArguments.Select(FormatTypeRef))}>",
        FunctionTypeRef f => $"({string.Join(", ", f.ParameterTypes.Select(FormatTypeRef))}) => {FormatTypeRef(f.ReturnType)}",
        _ => "any",
    };

    private static string FormatErcEntityDoc(ErcEntityInfo info)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(info.DisplayName))
        {
            sb.Append($"**{info.DisplayName}** (`{info.Key}`)");
        }
        else
        {
            sb.Append($"`{info.Kind}(\"{info.Key}\")`");
        }

        if (!string.IsNullOrWhiteSpace(info.Description))
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append(info.Description);
        }

        if (info.TalentDefinition is { } td)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append($"形态: `{td.Kind}`");
            if (td.Kind == EraTalentKind.Graded && (td.Min.HasValue || td.Max.HasValue))
            {
                sb.Append($" (`{td.Min}..{td.Max}`)");
            }
            else if (td.Kind == EraTalentKind.Enum && td.AllowedValues is { Count: > 0 })
            {
                sb.Append($" (`{string.Join(" | ", td.AllowedValues)}`)");
            }
        }

        sb.AppendLine();
        sb.AppendLine();
        sb.Append($"*定义于 `{Path.GetFileName(info.FilePath)}:{info.Span.Line}`*");
        return sb.ToString();
    }

    private static LspMarkupContent? MakeDoc(string? markdown) =>
        string.IsNullOrWhiteSpace(markdown) ? null : new LspMarkupContent("markdown", markdown);

    private static LspRange SpanToRange(SourceSpan span, string[] lines)
    {
        int line = Math.Clamp(span.Line - 1, 0, Math.Max(0, lines.Length - 1));
        int lineLen = lines.Length > 0 ? lines[line].Length : 0;
        int startCol = Math.Clamp(span.Column - 1, 0, lineLen);
        int endCol = Math.Clamp(startCol + Math.Max(1, span.Length), startCol, Math.Max(startCol, lineLen));
        return new LspRange(new LspPosition(line, startCol), new LspPosition(line, endCol));
    }

    private static string GetLine(string[] lines, int lineIdx) =>
        lineIdx >= 0 && lineIdx < lines.Length ? lines[lineIdx] : "";

    private static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
