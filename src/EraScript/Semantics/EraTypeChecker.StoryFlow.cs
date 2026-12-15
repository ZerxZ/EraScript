using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    // 仅收集段首顺序执行的直接调用。条件、选项、循环与标签调度可能提前离开，不推测其结果。
    private void CheckStoryFlow(EraScriptFile file)
    {
        var graph = new KojoFlowGraph();
        var locals = file.KojoLocals.ToLookup(v => v.Name, StringComparer.Ordinal);
        foreach (var section in file.Declarations.OfType<FunctionDecl>())
        {
            foreach (var statement in section.Body.Statements)
            {
                var call = statement switch
                {
                    ExprStmt { Expression: CallExpr expression } => expression,
                    ReturnStmt { Value: CallExpr jump } => jump,
                    _ => null
                };
                if (call is { Callee: IdentExpr id, KojoTransfer: { } at })
                {
                    bool shadowed = section.Parameters.Any(p => p.Name == id.Name) ||
                        locals[id.Name].Any(v => v.VisibleAt(at.Line));
                    if (section.IsPreset && (shadowed || !_functionDecls.TryGetValue(id.Name, out var target) || !target.IsPreset))
                        Report("ERA242", DiagnosticSeverity.Error, $"预设只能调用其他 @PRESET，无法使用 {id.Name}。", at);
                    else if (!shadowed && !call.IsOptional)
                        graph.Connect(section.Name, id.Name, at);
                }
                if (statement is not (ExprStmt or VarDeclStmt)) break;
            }
        }

        foreach (var (source, route, span) in graph.Cycles())
        {
            if (_functionDecls[source].IsPreset)
                Report("ERA242", DiagnosticSeverity.Error, $"预设不可递归组合：{route}。", span);
            else
                Report("ERA244", DiagnosticSeverity.Warning, $"段落无条件循环调用：{route}。请在调用前添加退出条件。", span);
        }
    }
}
