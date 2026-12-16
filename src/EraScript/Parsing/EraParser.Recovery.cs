using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using Pidgin;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private const int MaxRecoveredErrors = 32;

    private static (List<EraDecl> Decls, List<EraDiagnostic> Diagnostics) ParseDeclsWithRecovery(
        EraToken[] tokens,
        string filePath,
        int startLine,
        ParseError<EraToken> initialError)
    {
        var decls = new List<EraDecl>();
        var diagnostics = new List<EraDiagnostic>();
        var seenLocations = new HashSet<(int Line, int Col)>();
        int pos = 0;

        while (pos < tokens.Length && diagnostics.Count < MaxRecoveredErrors)
        {
            var slice = tokens.AsSpan(pos);
            var declResult = SingleTopLevelDeclParser.Parse(slice);
            if (declResult.Success && declResult.Value.EndOffset > 0)
            {
                decls.Add(declResult.Value.Decl);
                pos += declResult.Value.EndOffset;
                continue;
            }

            // 若当前位置是函数头 + `{`，深入函数体执行语句级错误恢复，保留有效语句并收集函数内所有语法错误
            var fnHdrResult = FunctionHeaderBeforeBraceParser.Parse(slice);
            if (fnHdrResult.Success && fnHdrResult.Value.BodyStartOffset > 0)
            {
                var h = fnHdrResult.Value;
                int openBraceIdx = pos + h.BodyStartOffset - 1;
                int bodyStart = pos + h.BodyStartOffset;
                int closeBraceIdx = FindMatchingCloseBrace(tokens, openBraceIdx);
                int bodyEnd = closeBraceIdx >= 0 ? closeBraceIdx : tokens.Length;

                var bodyStmts = ParseStatementsWithRecovery(
                    tokens, bodyStart, bodyEnd, filePath, startLine, diagnostics, seenLocations);

                if (closeBraceIdx < 0)
                {
                    var eofSpan = tokens.Length > 0
                        ? tokens[^1].Span
                        : new SourceSpan(filePath, startLine, 1, 0);
                    AddUniqueSyntaxError(
                        diagnostics,
                        seenLocations,
                        eofSpan,
                        $"函数 '{h.Signature.Name.Text}' 缺少闭合花括号 '}}'。");
                }

                var endSpan = closeBraceIdx >= 0 ? tokens[closeBraceIdx].Span : h.OpenBrace.Span;
                var block = new BlockStmt(bodyStmts, h.OpenBrace.Span.Merge(endSpan));
                decls.Add(h.Signature.Bind(h.Attributes, h.IsExport, block));

                pos = closeBraceIdx >= 0 ? closeBraceIdx + 1 : tokens.Length;
                continue;
            }

            // 顶层声明或顶层语句失败：记录精确诊断并同步跳转到下一个顶层声明边界
            var err = declResult.Error ?? initialError;
            var errSpan = ResolveErrorSpan(err, tokens, pos, tokens.Length, filePath, startLine);
            AddUniqueSyntaxError(diagnostics, seenLocations, errSpan, $"语法错误: {err.RenderErrorMessage()}");

            int nextPos = AdvanceToNextTopLevelSync(tokens, pos);
            pos = nextPos > pos ? nextPos : pos + 1;
        }

        if (diagnostics.Count == 0)
        {
            var fallbackSpan = ResolveErrorSpan(initialError, tokens, 0, tokens.Length, filePath, startLine);
            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"语法错误: {initialError.RenderErrorMessage()}", fallbackSpan));
        }

        return (decls, diagnostics);
    }

    private static List<EraStmt> ParseStatementsWithRecovery(
        EraToken[] tokens,
        int start,
        int end,
        string filePath,
        int startLine,
        List<EraDiagnostic> diagnostics,
        HashSet<(int Line, int Col)> seenLocations)
    {
        var stmts = new List<EraStmt>();
        int cur = start;

        while (cur < end && diagnostics.Count < MaxRecoveredErrors)
        {
            // 跳过孤立分号
            if (tokens[cur].Kind == EraTokenKind.Semicolon)
            {
                cur++;
                continue;
            }

            var slice = tokens.AsSpan(cur, end - cur);
            var stmtResult = SingleStmtWithOffsetParser.Parse(slice);
            if (stmtResult.Success && stmtResult.Value.EndOffset > 0)
            {
                stmts.Add(stmtResult.Value.Stmt);
                cur += stmtResult.Value.EndOffset;
                continue;
            }

            var err = stmtResult.Error!;
            var errSpan = ResolveErrorSpan(err, tokens, cur, end, filePath, startLine);
            AddUniqueSyntaxError(diagnostics, seenLocations, errSpan, $"语法错误: {err.RenderErrorMessage()}");

            int nextCur = AdvanceToNextStatementSync(tokens, cur, end);
            cur = nextCur > cur ? nextCur : cur + 1;
        }

        return stmts;
    }

    private static int FindMatchingCloseBrace(EraToken[] tokens, int openBraceIdx)
    {
        int depth = 1;
        for (int i = openBraceIdx + 1; i < tokens.Length; i++)
        {
            if (tokens[i].Kind == EraTokenKind.LBrace) depth++;
            else if (tokens[i].Kind == EraTokenKind.RBrace)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static int AdvanceToNextTopLevelSync(EraToken[] tokens, int start)
    {
        if (start >= tokens.Length) return tokens.Length;

        int startLine = tokens[start].Span.Line;
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;

        if (tokens[start].Kind == EraTokenKind.LBrace) braceDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LParen) parenDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LBracket) bracketDepth = 1;
        else if (tokens[start].Kind is EraTokenKind.RBrace or EraTokenKind.Semicolon) return start + 1;

        for (int i = start + 1; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            int totalDepth = braceDepth + parenDepth + bracketDepth;

            if (totalDepth == 0)
            {
                if (tok.Kind == EraTokenKind.Semicolon) return i + 1;
                if (tok.Kind == EraTokenKind.RBrace) return i + 1;
                if (IsTopLevelDeclarationStarter(tok) && tok.Span.Line > startLine) return i;
                if (tok.Span.Line > startLine) return i;
            }

            switch (tok.Kind)
            {
                case EraTokenKind.LBrace:
                    braceDepth++;
                    break;
                case EraTokenKind.RBrace:
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0) return i + 1;
                    }
                    break;
                case EraTokenKind.LParen:
                    parenDepth++;
                    break;
                case EraTokenKind.RParen:
                    if (parenDepth > 0) parenDepth--;
                    break;
                case EraTokenKind.LBracket:
                    bracketDepth++;
                    break;
                case EraTokenKind.RBracket:
                    if (bracketDepth > 0) bracketDepth--;
                    break;
            }
        }

        return tokens.Length;
    }

    private static int AdvanceToNextStatementSync(EraToken[] tokens, int start, int end)
    {
        if (start >= end) return end;

        int startLine = tokens[start].Span.Line;
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;

        if (tokens[start].Kind == EraTokenKind.LBrace) braceDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LParen) parenDepth = 1;
        else if (tokens[start].Kind == EraTokenKind.LBracket) bracketDepth = 1;
        else if (tokens[start].Kind is EraTokenKind.RBrace or EraTokenKind.Semicolon) return start + 1;

        for (int i = start + 1; i < end; i++)
        {
            var tok = tokens[i];
            int totalDepth = braceDepth + parenDepth + bracketDepth;

            if (totalDepth == 0)
            {
                if (tok.Kind == EraTokenKind.Semicolon) return i + 1;
                if (tok.Kind == EraTokenKind.RBrace) return i + 1;
                if (IsStatementStarter(tok.Kind) && tok.Span.Line > startLine) return i;
                if (tok.Span.Line > startLine) return i;
            }

            switch (tok.Kind)
            {
                case EraTokenKind.LBrace:
                    braceDepth++;
                    break;
                case EraTokenKind.RBrace:
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0) return i + 1;
                    }
                    break;
                case EraTokenKind.LParen:
                    parenDepth++;
                    break;
                case EraTokenKind.RParen:
                    if (parenDepth > 0) parenDepth--;
                    break;
                case EraTokenKind.LBracket:
                    bracketDepth++;
                    break;
                case EraTokenKind.RBracket:
                    if (bracketDepth > 0) bracketDepth--;
                    break;
            }
        }

        return end;
    }

    private static bool IsTopLevelDeclarationStarter(EraToken tok) =>
        tok.Kind is EraTokenKind.At or EraTokenKind.Export or EraTokenKind.Import
            or EraTokenKind.Function or EraTokenKind.Record or EraTokenKind.Class or EraTokenKind.Partial
            or EraTokenKind.Interface or EraTokenKind.Enum
            or EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local
            or EraTokenKind.If or EraTokenKind.For or EraTokenKind.While or EraTokenKind.Repeat
            or EraTokenKind.Return or EraTokenKind.Defer or EraTokenKind.Using
            or EraTokenKind.HashAssert or EraTokenKind.HashRun;

    private static bool IsStatementStarter(EraTokenKind kind) => kind is
        EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local or EraTokenKind.Static
        or EraTokenKind.If or EraTokenKind.For or EraTokenKind.While or EraTokenKind.Repeat
        or EraTokenKind.Return or EraTokenKind.Break or EraTokenKind.Continue
        or EraTokenKind.Defer or EraTokenKind.Using or EraTokenKind.Switch
        or EraTokenKind.HashAssert or EraTokenKind.HashRun or EraTokenKind.Function;

    private static SourceSpan ResolveErrorSpan(
        ParseError<EraToken> err,
        EraToken[] tokens,
        int sliceStart,
        int sliceEnd,
        string filePath,
        int startLine)
    {
        if (err.Unexpected.HasValue)
        {
            return err.Unexpected.Value.Span;
        }

        if (sliceEnd > sliceStart && sliceEnd <= tokens.Length)
        {
            return tokens[sliceEnd - 1].Span;
        }

        return tokens.Length > 0
            ? tokens[^1].Span
            : new SourceSpan(filePath, startLine, 1, 0);
    }

    private static void AddUniqueSyntaxError(
        List<EraDiagnostic> diagnostics,
        HashSet<(int Line, int Col)> seenLocations,
        SourceSpan span,
        string message)
    {
        if (seenLocations.Add((span.Line, span.Column)))
        {
            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, message, span));
        }
    }
}
