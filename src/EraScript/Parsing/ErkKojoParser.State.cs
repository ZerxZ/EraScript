using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Semantics;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    internal static bool TryReadState(EraKojoCatalog rules, string line, out string source) =>
        rules.TryStripDirective(line, EraKojoDirectiveKind.StoryState, out source, allowEmptyTail: true);

    private static void ReadState(ParserState state, SourceLine line, string source, List<EraDecl> declarations)
    {
        void Error(string message) => state.Diagnostics.Add(new("ERA243", DiagnosticSeverity.Error,
            message, state.LineSpan(line)));
        if (line.Indent != 0 || declarations.Any(d => d is not (KojoStateDecl or KojoTextDecl or ImportDecl)))
        {
            Error("@STATE 必须在文件开头、首个段落或演出之前声明。");
            return;
        }
        int offset = line.Raw.LastIndexOf(source, StringComparison.Ordinal);
        var (stmt, errors) = EraParser.ParseStatementSnippet(new string(' ', Math.Max(0, offset - 4)) + "let " + source,
            state.FilePath, line.LineNumber);
        if (errors.Count != 0 || stmt is not VarDeclStmt { Type: null } variable ||
            !source.Contains('=') || !IsScalarLiteral(variable.Initializer) ||
            !new ComptimeEvaluator().TryEvaluate(variable.Initializer, out var value) || value is null)
        {
            Error("@STATE 需要名称和标量初值，例如 @STATE visits = 0。仅允许数字、字符串和布尔字面量。");
            return;
        }
        string name = variable.Name;
        if (name.StartsWith("__", StringComparison.Ordinal) || !state.StateNames.Add(name))
        {
            Error($"状态 {name} 重复声明或使用了保留前缀 __。");
            return;
        }
        var span = new SourceSpan(state.FilePath, line.LineNumber, offset + 1, name.Length);
        declarations.Add(new KojoStateDecl(name, variable.Initializer, value, span));
        state.LocalSites.Add(new KojoLocal(name, span, state.Lines.Count, 0));
    }

    private static bool IsScalarLiteral(EraExpr expr) => expr is StringLiteralExpr or BoolLiteralExpr or
        IntLiteralExpr or FloatLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr or FloatLiteralExpr };
}
