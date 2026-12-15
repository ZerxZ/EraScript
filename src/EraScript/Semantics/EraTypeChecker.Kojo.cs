using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private HashSet<string>? _sectionLocals;

    // 仅检查剧本作者写下的条件。复用已推导的类型，宿主动态字段保留到运行时解析。
    private void CheckCondition(KojoCondition condition, EraExpr expr, string typeCode = "ERA241")
    {
        if (ReferenceEquals(condition.Value, expr) && HasAssignment(expr))
        {
            Report("ERA241", DiagnosticSeverity.Error, $"{condition.Directive} 条件中不能赋值。比较请使用 ==。", condition.Span);
            return;
        }
        switch (expr)
        {
            case BinaryExpr { Operator: "&&" or "||" } logical:
                CheckCondition(condition, logical.Left);
                CheckCondition(condition, logical.Right);
                break;
            case UnaryExpr { Operator: "!" } negation:
                CheckCondition(condition, negation.Operand);
                break;
            default:
                if (_exprTypes.TryGetValue(expr, out var type) && type != EraType.Bool && type != EraType.Any)
                    Report(typeCode, DiagnosticSeverity.Error,
                        $"{condition.Directive} 需要布尔条件，实际为 {type}。请显式比较，例如 count > 0。", condition.Span);
                break;
        }
    }

    // 比较的结果总是 bool，仍要检查比较两端和实参中的误写。函数体由各自的作用域检查。
    private static bool HasAssignment(EraExpr expr) => expr switch
    {
        AssignExpr => true,
        UnaryExpr unary => HasAssignment(unary.Operand),
        BinaryExpr binary => HasAssignment(binary.Left) || HasAssignment(binary.Right),
        ChainedComparisonExpr chain => chain.Operands.Any(HasAssignment),
        IsNullExpr test => HasAssignment(test.Target),
        InExpr item => HasAssignment(item.Item) || HasAssignment(item.Collection),
        ConditionalExpr test => HasAssignment(test.Condition) || HasAssignment(test.WhenTrue) || HasAssignment(test.WhenFalse),
        CallExpr call => HasAssignment(call.Callee) || call.Arguments.Any(arg => HasAssignment(arg.Value)),
        MemberExpr member => HasAssignment(member.Target),
        IndexExpr index => HasAssignment(index.Target) || HasAssignment(index.Index),
        ArrayLiteralExpr array => array.Elements.Any(item => HasAssignment(item.Expression)),
        ObjectLiteralExpr obj => obj.Entries.Any(entry => HasAssignment(entry.Value)),
        _ => false
    };
}
