using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private EraType CheckMember(MemberExpr mem, EraType targetType)
    {
        if (targetType is NullableType nt)
        {
            if (!mem.IsOptional)
            {
                Report("ERA203", DiagnosticSeverity.Error, $"不能直接访问可空类型 '{targetType}' 的成员 '{mem.MemberName}'，请使用 '?.' 或先判空。", mem.Span);
            }

            return ResolveMemberType(nt.Inner, mem.MemberName, true, mem.Span, emitErrors: true).MakeNullable();
        }

        var resolved = ResolveMemberType(targetType, mem.MemberName, mem.IsOptional, mem.Span, emitErrors: true);
        return mem.IsOptional ? resolved.MakeNullable() : resolved;
    }

    private EraType ResolveMemberType(EraType targetType, string memberName, bool isOptional, SourceSpan span, bool emitErrors)
    {
        if (targetType == EraType.Any) return EraType.Any;

        // 泛型参数若带有接口/类约束，直接透传约束成员的静态类型！
        if (targetType is TypeParamType tp)
        {
            return tp.Constraint is not null
                ? ResolveMemberType(tp.Constraint, memberName, isOptional, span, emitErrors)
                : EraType.Any;
        }

        if (targetType is ArrayType arr)
            return BuiltInMembers.Resolve(arr, memberName) ?? EraType.Any;

        if (targetType is MapType)
        {
            return memberName == "length" ? EraType.Int : EraType.Any;
        }

        if (targetType is ResultType resType)
            return BuiltInMembers.Resolve(resType, memberName)
                   ?? HandleUnknownResultMember(resType, memberName, span, emitErrors);

        if (targetType == EraType.String && memberName == "length") return EraType.Int;

        if (targetType is ObjectShapeType shape)
        {
            if (shape.Fields.TryGetValue(memberName, out var sf)) return sf;
            if (emitErrors && shape.Fields.Count > 0)
            {
                string known = string.Join(", ", shape.Fields.Keys);
                Report("ERA214", DiagnosticSeverity.Warning, $"对象未声明属性 '{memberName}'（已知属性: {known}）。", span);
            }

            return EraType.Any;
        }

        if (targetType is InterfaceType iface)
        {
            if (iface.Methods.TryGetValue(memberName, out var im)) return im;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"接口 '{iface}' 不存在方法 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is EnumType en)
        {
            if (en.Members.ContainsKey(memberName)) return en;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"枚举 '{en.Name}' 不存在成员 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is RecordType rec)
        {
            if (rec.Fields.TryGetValue(memberName, out var ft)) return ft;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is ClassType cls)
        {
            if (cls.Members.TryGetValue(memberName, out var info))
            {
                if (info.IsPrivate && _currentClass?.Name != cls.Name)
                {
                    if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"成员 '{cls}.{memberName}' 为 private，禁止外部访问。", span);
                }

                return info.Type;
            }

            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"类 '{cls}' 不存在成员 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is HostObjectType host)
        {
            if (host.Members.TryGetValue(memberName, out var mt)) return mt;

            if (host.Name == "TalentBag" && HasTalentDefinitions())
            {
                if (!TryResolveTalent(memberName, out var talentDef))
                {
                    if (emitErrors)
                    {
                        Report("ERA207", DiagnosticSeverity.Error, $"未知素質 '{memberName}'（未在 TalentKey 白名单中注册）。", span);
                    }

                    return EraType.Bool;
                }

                return talentDef.ValueType;
            }

            if (host.Name == "FlagBag")
            {
                Reads?.UsesFlags = true;
                if (_catalog.FlagDefinitions.TryGetValue(memberName, out var flagDef)) return flagDef.ValueType;
            }

            if (host.IsCharacter && host.AllowedExpressions is not null)
            {
                if (host.AllowedExpressions.Contains(memberName))
                {
                    return new FunctionType([("text", EraType.String, false), ("args", EraType.Any, true)], EraType.Void);
                }

                if (emitErrors)
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"角色 '{host.Name}' 不存在属性或表情 '{memberName}'。", span);
                }

                return EraType.Any;
            }

            if (host.AllowDynamicMembers) return EraType.Any;

            if (emitErrors)
            {
                Report("ERA206", DiagnosticSeverity.Error, $"宿主类型 '{host.Name}' 不存在成员 '{memberName}'。", span);
            }
        }

        return EraType.Any;
    }

    private EraType CheckIndex(IndexExpr idx, Scope scope)
    {
        var t = CheckExpr(idx.Target, scope).UnwrapNullable();
        var k = CheckExpr(idx.Index, scope);
        if (t is ArrayType arr) return arr.Element;
        if (t is MapType map)
        {
            if (map.KeyType != EraType.Any && k != EraType.Any && !k.IsAssignableTo(map.KeyType))
            {
                Report("ERA204", DiagnosticSeverity.Error, $"Map 索引键类型 '{k}' 与声明键类型 '{map.KeyType}' 不匹配。", idx.Index.Span);
            }

            return map.ValueType;
        }

        if (t is ObjectShapeType shape && idx.Index is StringLiteralExpr keyLit &&
            shape.Fields.TryGetValue(keyLit.Value, out var ft))
        {
            return ft;
        }

        return EraType.Any;
    }

    private EraType CheckSlice(SliceExpr slice, Scope scope)
    {
        var t = CheckExpr(slice.Target, scope);
        if (slice.Start is not null) CheckExpr(slice.Start, scope);
        if (slice.End is not null) CheckExpr(slice.End, scope);
        return t;
    }

    private EraType HandleUnknownResultMember(ResultType resType, string memberName, SourceSpan span, bool emitErrors)
    {
        if (emitErrors)
        {
            Report("ERA207", DiagnosticSeverity.Error, $"结果类型 '{resType}' 上不存在成员 '{memberName}'。", span);
        }

        return EraType.Any;
    }
}
