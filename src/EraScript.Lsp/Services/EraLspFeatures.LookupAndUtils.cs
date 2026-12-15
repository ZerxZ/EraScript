using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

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

    private static bool TryGetWordRangeAt(string line, int col, out string word, out int start, out int end)
    {
        col = Math.Clamp(col, 0, line.Length);
        if (col == line.Length && col > 0 && IsIdentChar(line[col - 1])) col--;
        else if (col > 0 && col < line.Length && !IsIdentChar(line[col]) && IsIdentChar(line[col - 1])) col--;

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
