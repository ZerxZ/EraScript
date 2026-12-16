using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    internal static (EraExpr? Expr, IReadOnlyList<EraDiagnostic> Diagnostics) ParseExpressionSnippet(
        string source, string filePath, int startLine = 1) =>
        ParseSnippet(ExprParser, "表达式", source, filePath, startLine);

    internal static (EraStmt? Stmt, IReadOnlyList<EraDiagnostic> Diagnostics) ParseStatementSnippet(
        string source, string filePath, int startLine = 1) =>
        ParseSnippet(StmtParser, "语句", source, filePath, startLine);

    internal static (IReadOnlyList<EraAttribute>? Attributes, IReadOnlyList<EraDiagnostic> Diagnostics) ParseAttributesSnippet(
        string source, string filePath, int startLine = 1) =>
        ParseSnippet(AttributesParser, "特性", source, filePath, startLine);

    private static (T? Value, IReadOnlyList<EraDiagnostic> Diagnostics) ParseSnippet<T>(
        Parser<EraToken, T> parser, string label, string source, string filePath, int startLine) where T : class
    {
        var (tokens, errors) = EraLexer.Tokenize(source, filePath, startLine);
        if (errors.Count > 0) return (null, errors);

        var result = parser.Before(End).Parse(tokens);
        if (result.Success) return (result.Value, []);

        var error = result.Error!;
        var span = error.Unexpected.HasValue ? error.Unexpected.Value.Span
            : tokens.Count > 0 ? tokens[^1].Span : new SourceSpan(filePath, startLine, 1, 0);
        return (null, [new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
            $"{label}语法错误: {error.RenderErrorMessage()}", span)]);
    }
}
