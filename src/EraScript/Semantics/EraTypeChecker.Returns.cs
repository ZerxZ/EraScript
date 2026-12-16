using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    // 分支和循环沿用外层的返回上下文。函数、匿名函数和块表达式各自创建一个。
    private sealed class ReturnContext(EraType? expected)
    {
        public EraType? Expected { get; } = expected;
        private EraType? _inferred;

        public void Include(EraType type) =>
            _inferred = _inferred is null ? type : MergeTypes(_inferred, type);

        public EraType Result(EraType fallback) => Expected ?? _inferred ?? fallback;
    }

    private void CheckReturn(ReturnContext? returns, EraType actual, SourceSpan span)
    {
        if (returns is null) return;
        if (returns.Expected is not { } expected)
        {
            returns.Include(actual);
            return;
        }

        if (expected != EraType.Void && !actual.IsAssignableTo(expected))
        {
            Report("ERA204", DiagnosticSeverity.Error, $"返回值类型 '{actual}' 与声明的返回类型 '{expected}' 不匹配。", span);
        }
    }

    private EraType CheckFunctionBody(BlockStmt body, Scope scope, EraType? expected)
    {
        var returns = new ReturnContext(expected);
        CheckBlock(body, scope, new StatementContext(returns));
        return returns.Result(EraType.Void);
    }

    private EraType CheckBlockAsExpr(BlockStmt block, Scope scope)
    {
        var returns = new ReturnContext(expected: null);
        var context = new StatementContext(returns);
        EraType last = EraType.Void;
        for (int i = 0; i < block.Statements.Count; i++)
        {
            var statement = block.Statements[i];
            if (i == block.Statements.Count - 1 && statement is ExprStmt tail)
                last = CheckExpr(tail.Expression, scope);
            else
                CheckStmt(statement, scope, context);
        }

        // 只有没有显式 return 时，末尾表达式才决定这个块的类型。
        return returns.Result(last);
    }
}
