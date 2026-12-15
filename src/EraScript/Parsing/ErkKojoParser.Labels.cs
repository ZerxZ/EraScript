using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    // 标签只属于一段正文。用现有循环节点表达跳转，统一保留各 Lua 目标的沙箱计步。
    private sealed class SectionLabels(int indent)
    {
        private const string Position = "__erk_label";
        private const string LeavingLoop = "__erk_leave_loop";
        private readonly List<(string Name, int Index, SourceSpan Span)> _labels = [];
        private readonly List<(string Name, SourceSpan Span)> _jumps = [];
        private int _firstJump = int.MaxValue;
        private bool _nested;

        internal int Indent => indent;
        internal int RootIndex { get; set; }
        internal int JumpCount => _jumps.Count;
        internal bool HasBoundary => _labels.Count != 0 || _jumps.Count != 0;

        internal void Declare(string name, SourceSpan span, List<EraDiagnostic> diagnostics)
        {
            if (!IsSimpleIdent(name) || _labels.Any(item => item.Name == name))
            {
                diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"标签名无效或重复声明 {name}。", span));
                return;
            }
            _labels.Add((name, RootIndex, span));
        }

        internal void CollectSites(List<KojoLabelSite> sites, int sectionLine)
        {
            foreach (var (name, _, span) in _labels) sites.Add(new(name, sectionLine, true, span));
            foreach (var (name, span) in _jumps) sites.Add(new(name, sectionLine, false, span));
        }

        private static ExprStmt Set(string name, EraExpr value, SourceSpan at) =>
            new(new AssignExpr("=", new IdentExpr(name, at), value, at), at);

        internal BlockStmt Jump(string name, SourceSpan span, int loopDepth)
        {
            _jumps.Add((name, span));
            _firstJump = Math.Min(_firstJump, RootIndex);
            var select = Set(Position, new StringLiteralExpr(name, span), span);
            if (loopDepth == 0) return new([select, new BreakStmt(span)], span);
            _nested = true;
            return new([select, Set(LeavingLoop, new BoolLiteralExpr(true, span), span), new BreakStmt(span)], span);
        }

        // 从用户的 @WHILE 内跳出时，逐层退出到段落调度循环，普通 @BREAK 不会触发跳转。
        internal static BlockStmt Propagate(WhileStmt loop)
        {
            var at = loop.Span;
            return new([loop, new IfStmt(new IdentExpr(LeavingLoop, at), new BreakStmt(at), null, at)], at);
        }

        // 降级前区分直接跳转和分支中的跳转。只有顺序执行到下一标签才连接自然落下的边。
        private void CheckCycles(IReadOnlyList<EraStmt> body, List<EraDiagnostic> diagnostics)
        {
            var graph = new KojoFlowGraph();
            var jumps = _jumps.ToDictionary(jump => jump.Span, jump => jump.Name);
            for (int i = 0; i < _labels.Count; i++)
            {
                var (name, index, _) = _labels[i];
                int end = i + 1 < _labels.Count ? _labels[i + 1].Index : body.Count;
                while (index < end && body[index] is ExprStmt or VarDeclStmt) index++;
                if (index == end)
                {
                    if (i + 1 < _labels.Count)
                        graph.Connect(name, _labels[i + 1].Name, _labels[i + 1].Span);
                }
                else if (body[index] is BlockStmt jump && jumps.TryGetValue(jump.Span, out string? target))
                    graph.Connect(name, target, jump.Span);
            }
            foreach (var (_, route, at) in graph.Cycles())
                diagnostics.Add(new EraDiagnostic("ERA244", DiagnosticSeverity.Warning,
                    $"标签无条件循环跳转：{route}。请在跳转前添加退出条件。", at));
        }

        internal List<EraStmt> Lower(List<EraStmt> body, List<EraDiagnostic> diagnostics, SourceSpan span)
        {
            if (_jumps.Count == 0) return body;
            CheckCycles(body, diagnostics);
            foreach (var (name, at) in _jumps)
                if (!_labels.Any(label => label.Name == name))
                    diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"当前段落没有标签 {name}。", at));

            // 公共初始化只运行一次，其局部变量对所有标签可见。
            int start = _labels.Count == 0 ? _firstJump : Math.Min(_firstJump, _labels[0].Index);
            var result = body.GetRange(0, start);
            if (_labels.Count == 0 || start < _labels[0].Index) _labels.Insert(0, ("", start, span));
            result.Add(new VarDeclStmt(false, Position, null, new StringLiteralExpr(_labels[0].Name, span), span));
            var cursor = new IdentExpr(Position, span);
            var loop = new List<EraStmt>();
            if (_nested) loop.Add(new VarDeclStmt(false, LeavingLoop, null, new BoolLiteralExpr(false, span), span));
            EraStmt? dispatch = null;
            const string done = "#";
            for (int i = _labels.Count - 1; i >= 0; i--)
            {
                var (name, index, at) = _labels[i];
                int end = i + 1 == _labels.Count ? body.Count : _labels[i + 1].Index;
                string next = i + 1 == _labels.Count ? done : _labels[i + 1].Name;
                var statements = body.GetRange(index, end - index);
                statements.Insert(0, Set(Position, new StringLiteralExpr(next, at), at));
                var match = new BinaryExpr("==", cursor, new StringLiteralExpr(name, at), at);
                dispatch = new IfStmt(match, new BlockStmt(statements, at), dispatch, at);
            }
            // 单次执行的内层循环让跳转统一使用 break，避免跨作用域的 goto 清理外层局部变量。
            var pass = new BlockStmt([dispatch!, new BreakStmt(span)], span);
            loop.Add(new WhileStmt(new BoolLiteralExpr(true, span), pass, span));
            var running = new BinaryExpr("!=", cursor, new StringLiteralExpr(done, span), span);
            result.Add(new WhileStmt(running, new BlockStmt(loop, span), span));
            return result;
        }
    }
}
