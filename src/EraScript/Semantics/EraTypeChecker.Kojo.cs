using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Kojo;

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

    private void CheckSpeakerGroup(CallExpr call, Scope scope)
    {
        if (call.Callee is MemberExpr voice && call.Arguments.Count == 2 &&
            call.Arguments[1].Value is ObjectLiteralExpr options && KojoSpeakerGroup.Read(options) is { } group)
        {
            // 首位角色走普通成员调用检查，其他已登记角色也必须支持同一个表情。
            foreach (string name in group.Split(',').Skip(1))
            {
                if (!_catalog.Globals.TryGetValue(name, out var type)) continue;
                if (type is HostObjectType { IsCharacter: true })
                    ResolveMemberType(type, voice.MemberName, false, call.Span, emitErrors: true);
                else Report("ERA206", DiagnosticSeverity.Error, $"'{name}' 不是可发言的角色。", call.Span);
            }
        }
    }

    private void CheckChoiceArguments(CallExpr call)
    {
        // 实参已经过普通调用检查，避免重复检查条件及其嵌套调用。
        if (_suppressDiagnostics) return;
        if (call.Callee is IdentExpr { Name: "ask" } &&
            call.Arguments.Count > 0 &&
            call.Arguments[0].Value is ArrayLiteralExpr askArr)
        {
            foreach (var elem in askArr.Elements)
            {
                if (elem.Expression is not ObjectLiteralExpr optObj) continue;
                foreach (var entry in optObj.Entries)
                {
                    if (entry.IsSpread || entry.Key is null) continue;
                    if (!_exprTypes.TryGetValue(entry.Value, out var valType)) continue;
                    if (call.IsKojoChoice && entry.Key is "when" or "lock")
                    {
                        // 保留选项元数据原有的 ERA204，仅在一处检查布尔类型。
                        var condition = new KojoCondition($"@CHOICE {entry.Key.ToUpperInvariant()}", entry.Value, optObj.Span);
                        CheckCondition(condition, entry.Value, "ERA204");
                        continue;
                    }
                    if (valType == EraType.Any) continue;
                    if (entry.Key is "when" or "lock" && valType != EraType.Bool)
                    {
                        Report("ERA204", DiagnosticSeverity.Error,
                            $"选项条件 '{entry.Key.ToUpperInvariant()}' 期望 bool，实际为 '{valType}'。",
                            entry.Value.Span);
                    }
                    else if (entry.Key is "reason" or "label" or "id" && valType != EraType.String)
                    {
                        Report("ERA204", DiagnosticSeverity.Error,
                            $"选项字段 '{entry.Key.ToUpperInvariant()}' 期望 string，实际为 '{valType}'。",
                            entry.Value.Span);
                    }
                }
            }
        }
    }

    private bool IsDialogueCall(EraExpr callee) => callee switch
    {
        IdentExpr { Name: var name } when name is "nar" or "say" || _catalog.LocalizationFunctions.Contains(name) => true,
        IdentExpr id when _usingBindings.TryGetValue(id, out var ub) && ub.IsCharacterExpression => true,
        MemberExpr mem when _exprTypes.TryGetValue(mem.Target, out var t) && t is HostObjectType { IsCharacter: true } => true,
        _ => false,
    };
}
