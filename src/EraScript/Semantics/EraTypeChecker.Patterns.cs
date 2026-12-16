using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private void CheckPattern(EraPattern pattern, Scope scope)
    {
        switch (pattern)
        {
            case ConstantPattern c:
                CheckExpr(c.Value, scope);
                break;
            case RelationalPattern r:
                CheckExpr(r.Value, scope);
                break;
            case RangePattern rp:
                CheckExpr(rp.Start, scope);
                CheckExpr(rp.End, scope);
                break;
            case EnumPattern ep:
                if (!_enums.TryGetValue(ep.EnumName, out var en))
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"未找到枚举类型 '{ep.EnumName}'。", ep.Span);
                }
                else if (!en.Members.ContainsKey(ep.MemberName))
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"枚举 '{ep.EnumName}' 不存在成员 '{ep.MemberName}'。", ep.Span);
                }

                break;
            case OrPattern op:
                foreach (var sub in op.Patterns) CheckPattern(sub, scope);
                break;
            case PropertyPattern pp:
                foreach (var e in pp.Entries) CheckPattern(e.Pattern, scope);
                break;
        }
    }

    private void CheckSwitchExhaustiveness(
        EraType subjectType,
        bool isComplete,
        IEnumerable<(EraPattern Pattern, EraExpr? Guard)> branches,
        bool warnMissingWildcard,
        SourceSpan span)
    {
        bool hasWildcard = false;
        var coveredEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        var unwrapped = subjectType.UnwrapNullable();

        void Collect(EraPattern pat)
        {
            switch (pat)
            {
                case WildcardPattern:
                    hasWildcard = true;
                    break;
                case EnumPattern ep when unwrapped is EnumType et && ep.EnumName == et.Name:
                    coveredEnumMembers.Add(ep.MemberName);
                    break;
                case OrPattern op:
                    foreach (var p in op.Patterns) Collect(p);
                    break;
            }
        }

        foreach (var (pat, guard) in branches)
        {
            if (guard is null) Collect(pat);
        }

        if (unwrapped is EnumType enumType)
        {
            var missing = enumType.Members.Keys.Where(m => !coveredEnumMembers.Contains(m)).ToList();
            if (isComplete && !hasWildcard && missing.Count > 0)
            {
                Report("ERA212", DiagnosticSeverity.Error,
                    $"#complete 匹配未覆盖枚举 '{enumType.Name}' 的成员: {string.Join(", ", missing)}。", span);
                return;
            }

            if (missing.Count == 0)
            {
                return;
            }
        }
        else if (isComplete)
        {
            Report("ERA212", DiagnosticSeverity.Error, $"#complete 仅支持用于枚举类型（当前类型为 '{subjectType}'）。", span);
            return;
        }

        if (warnMissingWildcard && !hasWildcard)
        {
            Report("ERA208", DiagnosticSeverity.Warning, "switch 表达式缺少通配分支 '_'，可能导致未匹配返回 null。", span);
        }
    }
}
