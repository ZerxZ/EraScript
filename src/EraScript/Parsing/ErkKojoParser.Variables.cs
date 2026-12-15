using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    internal static bool TryReadLocal(EraKojoCatalog rules, string line, out bool declaration, out string source)
    {
        declaration = rules.TryStripDirective(line, EraKojoDirectiveKind.LocalDeclaration, out source, allowEmptyTail: true);
        return declaration || rules.TryStripDirective(line, EraKojoDirectiveKind.LocalAssignment, out source, allowEmptyTail: true);
    }

    // 复用脚本语法和原始列号。这里只允许单变量声明和赋值，宿主写操作保留给 @DO。
    internal static EraStmt? ReadLocalStatement(bool declaration, string source, SourceSpan span,
        List<EraDiagnostic> diagnostics)
    {
        string prefix = declaration ? " let " : "     ";
        var (stmt, errors) = EraParser.ParseStatementSnippet(new string(' ', span.Column - 1) + prefix + source,
            span.FilePath, span.Line);
        if (declaration && stmt is VarDeclStmt { IsConst: false } variable && source.Contains('=')) return variable;
        if (!declaration && stmt is ExprStmt { Expression: AssignExpr { Target: IdentExpr, Operator: "=" } }) return stmt;
        if (errors.Count != 0 && source.Length != 0) diagnostics.AddRange(errors);
        else diagnostics.Add(new EraDiagnostic("ERA240", DiagnosticSeverity.Error, declaration
            ? "声明需要变量名和初始值，例如 @LET cups = 1。"
            : "只能给剧本局部变量赋值，例如 @SET cups = cups + 1。修改宿主状态请用 @DO。", span));
        return null;
    }

    private sealed class LocalScope : IDisposable
    {
        private readonly ParserState _state;
        private readonly LocalScope? _parent;
        private readonly IReadOnlySet<string>? _inherited;
        private HashSet<string>? _visible;
        private readonly Dictionary<string, SourceSpan> _declared = new(StringComparer.Ordinal);

        internal LocalScope(ParserState state)
        {
            _state = state;
            _parent = state.Locals;
            _inherited = state.ParameterNames;
            state.Locals = this;
        }

        private bool Contains(string name) => _declared.ContainsKey(name) || _parent?.Contains(name) == true;

        internal EraStmt? Parse(SourceLine line, bool declaration, string source)
        {
            var span = _state.LineSpan(line);
            EraStmt? Error(string message)
            {
                _state.Diagnostics.Add(new EraDiagnostic("ERA240", DiagnosticSeverity.Error, message, span));
                return null;
            }

            if (_state.SectionLine == 0) return Error("@LET 和 @SET 只能写在段落或片段中。");
            var stmt = ReadLocalStatement(declaration, source, span, _state.Diagnostics);
            if (stmt is VarDeclStmt variable)
            {
                string name = variable.Name;
                if (_state.StateNames.Contains(name)) return Error($"局部变量 {name} 与 @STATE 同名。");
                if (name.StartsWith("__erk_", StringComparison.Ordinal))
                    return Error($"局部变量 {name} 使用了剧本保留前缀 __erk_。");
                if (_parent == null && _state.Labels is { HasBoundary: true })
                    return Error("请将段落级 @LET 放在第一个 @LABEL 或段内跳转之前，避免跳过初始化。");
                if (_declared.ContainsKey(name) || _parent == null && _inherited?.Contains(name) == true)
                    return Error($"当前作用域已声明 {name}。修改变量请用 @SET。");
                int offset = line.Raw.LastIndexOf(source, StringComparison.Ordinal);
                int column = line.Raw.IndexOf(name, Math.Max(0, offset), StringComparison.Ordinal) + 1;
                _declared.Add(name, new SourceSpan(span.FilePath, span.Line, column, name.Length));
                _visible ??= _inherited?.ToHashSet(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
                _visible.Add(name);
                _state.ParameterNames = _visible;
            }
            if (stmt is ExprStmt { Expression: AssignExpr { Target: IdentExpr id } assign } write)
            {
                if (_state.StateNames.Contains(id.Name))
                    return write with { Expression = assign with { IsStoryStateWrite = true } };
                if (!Contains(id.Name))
                    return Error($"@SET 找不到可见的 @LET 或 @STATE 变量 {id.Name}。段落参数和宿主状态不能直接写入。");
            }
            return stmt;
        }

        public void Dispose()
        {
            int end = _state.Eof ? _state.Lines.Count : _state.Current.LineNumber - 1;
            foreach (var (name, at) in _declared)
                _state.LocalSites.Add(new KojoLocal(name, at, end, _state.SectionLine));
            _state.Locals = _parent;
            _state.ParameterNames = _inherited;
        }
    }
}
