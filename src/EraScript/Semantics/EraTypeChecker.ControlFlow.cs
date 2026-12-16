using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    // 分支共享返回类型收集器。进入新的函数体时重新确定 #through 的合法范围。
    private readonly record struct StatementContext(ReturnContext? Returns, bool InSwitchCase = false);

    private void CheckBlock(BlockStmt block, Scope scope, StatementContext context)
    {
        foreach (var stmt in block.Statements)
        {
            CheckStmt(stmt, scope, context);

            // 判空分支提前退出后，后续语句只能走非空路径。
            if (stmt is IfStmt ifNull && AlwaysExits(ifNull.ThenBranch))
            {
                ApplyEarlyReturnNullNarrowing(ifNull.Condition, scope);
            }
        }
    }

    private static bool AlwaysExits(EraStmt stmt) => stmt switch
    {
        ReturnStmt or BreakStmt or ContinueStmt => true,
        BlockStmt { Statements.Count: > 0 } b => AlwaysExits(b.Statements[^1]),
        _ => false,
    };

    private static void ApplyEarlyReturnNullNarrowing(EraExpr condition, Scope scope)
    {
        if (condition is BinaryExpr { Operator: "||" } either)
        {
            ApplyEarlyReturnNullNarrowing(either.Left, scope);
            ApplyEarlyReturnNullNarrowing(either.Right, scope);
            return;
        }

        NarrowNullTest(condition, scope, whenTrue: false);
    }

    private static void NarrowNullTest(EraExpr condition, Scope scope, bool whenTrue)
    {
        var name = condition switch
        {
            IsNullExpr { Target: IdentExpr id } test when test.Negated == whenTrue => id.Name,
            BinaryExpr { Operator: "!=", Left: IdentExpr id, Right: NullLiteralExpr } when whenTrue => id.Name,
            BinaryExpr { Operator: "==", Left: IdentExpr id, Right: NullLiteralExpr } when !whenTrue => id.Name,
            _ => null,
        };
        if (name is not null && scope.Lookup(name) is { Type: NullableType nullable } symbol)
            scope.Define(name, nullable.Inner, symbol.IsConst);
    }

    private void CheckIfStatement(IfStmt branch, Scope scope, StatementContext context)
    {
        // 迭代访问 else if，避免长分支链耗尽调用栈。
        while (true)
        {
            if (branch.IsLuaStyle)
            {
                Report("ERA401", DiagnosticSeverity.Info,
                    "检测到原生 Lua 风格 'if ... then ... end' 语句（合法但不推荐）；建议优先使用 EraScript 的 'if (...) { ... }'。", branch.Span);
            }

            CheckExpr(branch.Condition, scope);
            var thenScope = new Scope(scope);
            NarrowNullTest(branch.Condition, thenScope, whenTrue: true);
            CheckStmt(branch.ThenBranch, thenScope, context);
            if (branch.ElseBranch is null) return;

            var elseScope = new Scope(scope);
            NarrowNullTest(branch.Condition, elseScope, whenTrue: false);
            if (branch.ElseBranch is not IfStmt next)
            {
                CheckStmt(branch.ElseBranch, elseScope, context);
                return;
            }

            branch = next;
            scope = elseScope;
        }
    }

    private void CheckSwitchStatement(SwitchStmt statement, Scope scope, StatementContext context)
    {
        var subjectType = CheckExpr(statement.Subject, scope);
        var caseContext = context with { InSwitchCase = true };
        foreach (var branch in statement.Cases)
        {
            CheckPattern(branch.Pattern, scope);
            if (branch.Guard is not null) CheckExpr(branch.Guard, scope);

            var caseScope = new Scope(scope);
            foreach (var child in branch.Statements)
                CheckStmt(child, caseScope, caseContext);
        }

        CheckSwitchExhaustiveness(
            subjectType,
            statement.IsComplete,
            statement.Cases.Select(c => (c.Pattern, c.Guard)),
            warnMissingWildcard: false,
            statement.Span);
    }
}
