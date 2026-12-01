using System.Globalization;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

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
                        $"函数 '{h.Name.Text}' 缺少闭合花括号 '}}'。");
                }

                var endSpan = closeBraceIdx >= 0 ? tokens[closeBraceIdx].Span : h.OpenBrace.Span;
                var block = new BlockStmt(bodyStmts, h.OpenBrace.Span.Merge(endSpan));
                decls.Add(new FunctionDecl(
                    h.Attrs,
                    h.IsExport,
                    h.Name.Text,
                    h.Params,
                    h.ReturnType,
                    block,
                    h.Name.Span.Merge(endSpan),
                    h.TypeParams));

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
            or EraTokenKind.HashAssert or EraTokenKind.HashRun
        || (tok.Kind == EraTokenKind.Identifier &&
            (tok.Text is "include" or "defaults" || IsActiveConfigKind(tok.Text)));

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

    internal static (EraExpr? Expr, IReadOnlyList<EraDiagnostic> Diagnostics) ParseExpressionSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = ExprParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"表达式语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    internal static (EraStmt? Stmt, IReadOnlyList<EraDiagnostic> Diagnostics) ParseStatementSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = StmtParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"语句语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    internal static (IReadOnlyList<EraAttribute>? Attributes, IReadOnlyList<EraDiagnostic> Diagnostics) ParseAttributesSnippet(
        string source,
        string filePath,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKinds);
        if (lexDiags.Count > 0) return (null, lexDiags);

        var result = AttributesParser.Before(End).Parse(tokens);
        if (!result.Success)
        {
            var err = result.Error!;
            var span = err.Unexpected.HasValue
                ? err.Unexpected.Value.Span
                : (tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0));
            return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"特性语法错误: {err.RenderErrorMessage()}", span)]);
        }

        return (result.Value, []);
    }

    private static Parser<EraToken, EraTypeRef> BuildTypeRefParser()
    {
        Parser<EraToken, EraTypeRef>? typeRef = null;
        var lazyType = Rec(() => typeRef!);

        // 函数类型参数：支持 (x: T, y: int) => R 或 (T, int) => R 或 () => void
        var fnParamType = OneOf(
            Try(Tok(EraTokenKind.Identifier).Before(Tok(EraTokenKind.Colon)).Then(lazyType)),
            lazyType);

        var fnType = Try(Map(
            (open, ps, _, _, ret) => (EraTypeRef)new FunctionTypeRef(ps.ToArray(), ret, open.Span.Merge(ret.Span)),
            Tok(EraTokenKind.LParen),
            fnParamType.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RParen),
            Tok(EraTokenKind.Arrow),
            lazyType));

        // 泛型或基础类型：Box<int> / Map<string, Pair<int, string>> / Chara
        var genericArgs = Try(
            lazyType.SeparatedAtLeastOnce(Tok(EraTokenKind.Comma))
                .Between(Tok(EraTokenKind.Less), Tok(EraTokenKind.Greater)));

        var namedType = Map(
            (id, targs) => targs.HasValue
                ? (EraTypeRef)new GenericTypeRef(id.Text, targs.Value.ToArray(), id.Span)
                : new SimpleTypeRef(id.Text, id.Span),
            Tok(EraTokenKind.Identifier),
            genericArgs.Optional());

        var baseType = OneOf(fnType, namedType);

        var suffix = OneOf(
            Tok(EraTokenKind.Question).Select(q => (Func<EraTypeRef, EraTypeRef>)(inner => new NullableTypeRef(inner, inner.Span.Merge(q.Span)))),
            Try(Tok(EraTokenKind.LBracket).Then(Tok(EraTokenKind.RBracket)))
                .Select(rb => (Func<EraTypeRef, EraTypeRef>)(inner => new ArrayTypeRef(inner, inner.Span.Merge(rb.Span)))));

        typeRef = baseType.Then(suffix.Many(), (head, ops) =>
        {
            var cur = head;
            foreach (var op in ops) cur = op(cur);
            return cur;
        });

        return typeRef;
    }

    private static Parser<EraToken, EraParam> BuildParamParser(Parser<EraToken, EraExpr> lazyExpr, bool allowAccessModifier)
    {
        var access = allowAccessModifier
            ? OneOf(Tok(EraTokenKind.Public), Tok(EraTokenKind.Private)).Optional()
            : Return(Maybe.Nothing<EraToken>());

        var ro = allowAccessModifier
            ? Tok(EraTokenKind.ReadOnly).Optional()
            : Return(Maybe.Nothing<EraToken>());

        var spreadOpt = allowAccessModifier
            ? Return(Maybe.Nothing<EraToken>())
            : Tok(EraTokenKind.Spread).Optional();

        // 统一参数与字段语法（对齐 function / record / class / interface）：
        // [public|private] [readonly] [...]name[: Type] [= default]
        return Map(
            (acc, r, spread, name, typeOpt, defOpt) => new EraParam(
                name.Text,
                typeOpt.GetValueOrDefault(),
                defOpt.GetValueOrDefault(),
                acc.HasValue ? acc.Value.Text : null,
                r.HasValue,
                spread.HasValue ? spread.Value.Span.Merge(name.Span) : name.Span,
                IsParams: spread.HasValue),
            access,
            ro,
            spreadOpt,
            ExprIdent,
            Tok(EraTokenKind.Colon).Then(TypeRefParser).Optional(),
            Tok(EraTokenKind.Assign).Then(lazyExpr).Optional());
    }

    private static long ParseInt(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(text[2..], 16)
            : long.Parse(text, CultureInfo.InvariantCulture);

    private static EraExpr ParseTemplateString(EraToken token)
    {
        var parts = new List<TemplatePart>();
        string raw = token.Text;
        int pos = 0;

        while (pos < raw.Length)
        {
            int idx = raw.IndexOf("${", pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                if (pos < raw.Length) parts.Add(new TemplatePart(false, raw[pos..], null));
                break;
            }

            if (idx > pos)
            {
                parts.Add(new TemplatePart(false, raw[pos..idx], null));
            }

            int depth = 1;
            int cursor = idx + 2;
            while (cursor < raw.Length && depth > 0)
            {
                if (raw[cursor] == '{') depth++;
                else if (raw[cursor] == '}') depth--;
                cursor++;
            }

            string exprSrc = raw[(idx + 2)..(cursor - 1)];
            var (exprTokens, _) = EraLexer.Tokenize(exprSrc, token.Span.FilePath);
            var parsed = ExprParser.Before(End).Parse(exprTokens);
            parts.Add(new TemplatePart(true, exprSrc, parsed.Success ? parsed.Value : new StringLiteralExpr($"${{{exprSrc}}}", token.Span)));
            pos = cursor;
        }

        return new TemplateStringExpr(parts, token.Span);
    }
}
