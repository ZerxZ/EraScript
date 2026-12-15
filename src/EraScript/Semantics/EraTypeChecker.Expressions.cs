using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private EraType CheckExpr(EraExpr expr, Scope scope)
    {
        EraType result = expr switch
        {
            IntLiteralExpr => EraType.Int,
            FloatLiteralExpr => EraType.Float,
            BoolLiteralExpr or EventTagCheckExpr => EraType.Bool,
            StringLiteralExpr => EraType.String,
            NullLiteralExpr => EraType.Null,
            ThisExpr => _currentClass ?? EraType.Any,
            TemplateStringExpr tpl => CheckTemplateString(tpl, scope),
            IdentExpr id => ResolveIdent(id, scope),
            ComptimeRunExpr run => CheckComptimeRun(run, scope),
            ArrayLiteralExpr arr => CheckArrayLiteral(arr, scope),
            ObjectLiteralExpr obj => CheckObjectLiteral(obj, scope),
            ListCompExpr comp => CheckListComp(comp, scope),
            UnaryExpr u => CheckUnary(u, scope),
            BinaryExpr b => CheckBinary(b, scope),
            ChainedComparisonExpr cc => CheckChainedComparison(cc, scope),
            InExpr inExpr => CheckInExpr(inExpr, scope),
            IsNullExpr isNull => CheckIsNull(isNull, scope),
            PipeExpr pipe => CheckPipe(pipe, scope),
            AssignExpr assign => CheckAssign(assign, scope),
            ConditionalExpr cond => CheckConditional(cond, scope),
            IfExpr ifExpr => CheckIfExpr(ifExpr, scope),
            SwitchExpr sw => CheckSwitch(sw, scope),
            WithCopyExpr withCopy => CheckWithCopy(withCopy, scope),
            MemberExpr mem => CheckMember(mem, scope),
            IndexExpr idx => CheckIndex(idx, scope),
            SliceExpr slice => CheckSlice(slice, scope),
            CallExpr call => CheckCall(call, scope),
            NewExpr n => CheckNew(n, scope),
            ArrowFnExpr arrow => CheckArrow(arrow, scope),
            _ => EraType.Any,
        };

        if (!_suppressDiagnostics)
        {
            _exprTypes[expr] = result;
        }

        return result;
    }

    private EraType ResolveIdent(IdentExpr id, Scope scope)
    {
        if (scope.Lookup(id.Name) is { } sym)
        {
            return sym.Type;
        }

        // Jai 风格 using：在当前作用域引入的 using 目标中静态解析成员（若多目标重名报 ERA209 歧义错误）
        var matches = new List<(UsingStmt Stmt, EraType MemberType, bool IsCharaExpr)>();
        foreach (var (uStmt, targetType) in scope.EnumerateUsings())
        {
            if (TryResolveUsingMember(targetType, id.Name, out var memberType, out bool isCharaExpr))
            {
                matches.Add((uStmt, memberType, isCharaExpr));
            }
        }

        if (matches.Count == 1)
        {
            var m = matches[0];
            if (!_suppressDiagnostics)
            {
                _usingBindings[id] = new UsingBindingInfo(m.Stmt, m.IsCharaExpr);
            }

            return m.MemberType;
        }

        if (matches.Count > 1)
        {
            Report("ERA209", DiagnosticSeverity.Error, $"using 成员 '{id.Name}' 在多个作用域目标间存在歧义，请显式限定接收者。", id.Span);
            return matches[0].MemberType;
        }

        if (_sectionLocals?.Contains(id.Name) == true)
            Report("ERA240", DiagnosticSeverity.Error, $"剧本局部变量 {id.Name} 在这里尚未声明或已离开作用域。", id.Span);
        return EraType.Any;
    }

    private static bool TryResolveUsingMember(EraType targetType, string memberName, out EraType memberType, out bool isCharaExpr)
    {
        isCharaExpr = false;
        memberType = EraType.Any;

        switch (targetType)
        {
            case HostObjectType host:
                if (host.Members.TryGetValue(memberName, out var hm))
                {
                    memberType = hm;
                    return true;
                }

                if (host.IsCharacter && host.AllowedExpressions is not null && host.AllowedExpressions.Contains(memberName))
                {
                    memberType = new FunctionType([("text", EraType.String, false), ("args", EraType.Any, true)], EraType.Void);
                    isCharaExpr = true;
                    return true;
                }

                return false;

            case ClassType cls:
                if (cls.Members.TryGetValue(memberName, out var cm) && !cm.IsPrivate)
                {
                    memberType = cm.Type;
                    return true;
                }

                return false;

            case RecordType rec:
                if (rec.Fields.TryGetValue(memberName, out var rf))
                {
                    memberType = rf;
                    return true;
                }

                return false;

            case ObjectShapeType shape:
                if (shape.Fields.TryGetValue(memberName, out var sf))
                {
                    memberType = sf;
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    private EraType CheckComptimeRun(ComptimeRunExpr run, Scope scope)
    {
        var inferred = CheckExpr(run.Expression, scope);
        if (!_suppressDiagnostics)
        {
            if (!_comptime.TryEvaluate(run.Expression, out var val))
            {
                Report("ERA211", DiagnosticSeverity.Error, "#run 表达式无法在编译期求值。", run.Span);
                return inferred;
            }

            _comptimeValues[run] = val;
            return val switch
            {
                long => EraType.Int,
                double => EraType.Float,
                bool => EraType.Bool,
                string => EraType.String,
                null => EraType.Null,
                IReadOnlyList<object?> => new ArrayType(EraType.Any),
                _ => inferred,
            };
        }

        return inferred;
    }

    private EraType CheckTemplateString(TemplateStringExpr tpl, Scope scope)
    {
        foreach (var p in tpl.Parts)
        {
            if (p.IsExpression && p.Expression is not null) CheckExpr(p.Expression, scope);
        }

        return EraType.String;
    }

    private EraType CheckArrayLiteral(ArrayLiteralExpr arr, Scope scope)
    {
        EraType? elem = null;
        foreach (var item in arr.Elements)
        {
            var t = CheckExpr(item.Expression, scope);
            if (item.IsSpread && t is ArrayType at) t = at.Element;
            elem = elem is null ? t : MergeTypes(elem, t);
        }

        return new ArrayType(elem ?? EraType.Any);
    }

    private EraType CheckObjectLiteral(ObjectLiteralExpr obj, Scope scope)
    {
        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var e in obj.Entries)
        {
            var valType = CheckExpr(e.Value, scope);
            if (e.IsSpread)
            {
                if (valType is ObjectShapeType spreadShape)
                {
                    foreach (var (k, v) in spreadShape.Fields) fields[k] = v;
                }
                else if (valType is RecordType spreadRec)
                {
                    foreach (var (k, v) in spreadRec.Fields) fields[k] = v;
                }
            }
            else if (e.Key is not null)
            {
                fields[e.Key] = valType;
            }
        }

        return new ObjectShapeType(fields);
    }

    private EraType CheckListComp(ListCompExpr comp, Scope scope)
    {
        var iterType = CheckExpr(comp.Iterable, scope);
        var elemType = iterType is ArrayType at ? at.Element : EraType.Any;
        var compScope = new Scope(scope);
        compScope.Define(comp.VarName, elemType);
        if (comp.Condition is not null) CheckExpr(comp.Condition, compScope);
        var projType = CheckExpr(comp.Projection, compScope);
        return new ArrayType(projType);
    }

    private EraType CheckUnary(UnaryExpr u, Scope scope)
    {
        var t = CheckExpr(u.Operand, scope);
        if (u.Operator == "#")
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 长度运算符 '#'（合法但不推荐）；在 EraScript 中推荐使用 '.length'。", u.Span);
        }

        return u.Operator switch
        {
            "!" => EraType.Bool,
            "#" => EraType.Int,
            _ => t,
        };
    }

    private EraType CheckBinary(BinaryExpr b, Scope scope)
    {
        var l = CheckExpr(b.Left, scope);
        var r = CheckExpr(b.Right, scope);
        if (b.Operator == "..")
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 字符串拼接运算符 '..'（合法但不推荐）；在 EraScript 中推荐使用模板字符串或 '+'。", b.Span);
        }

        return b.Operator switch
        {
            "==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||" => EraType.Bool,
            "??" => MergeTypes(l.UnwrapNullable(), r),
            ".." => EraType.String,
            "+" when l == EraType.String || r == EraType.String => EraType.String,
            "+" when l == EraType.Any && r == EraType.Any => EraType.Any,
            "+" or "-" or "*" or "/" or "%" => (l == EraType.Float || r == EraType.Float) ? EraType.Float : EraType.Int,
            _ => EraType.Any,
        };
    }

    private EraType CheckChainedComparison(ChainedComparisonExpr cc, Scope scope)
    {
        foreach (var op in cc.Operands) CheckExpr(op, scope);
        return EraType.Bool;
    }

    private EraType CheckInExpr(InExpr inExpr, Scope scope)
    {
        CheckExpr(inExpr.Item, scope);
        CheckExpr(inExpr.Collection, scope);
        return EraType.Bool;
    }

    private EraType CheckIsNull(IsNullExpr isNull, Scope scope)
    {
        CheckExpr(isNull.Target, scope);
        return EraType.Bool;
    }

    private EraType CheckPipe(PipeExpr pipe, Scope scope)
    {
        var inputType = CheckExpr(pipe.Input, scope);
        if (pipe.Target is CallExpr call)
        {
            if (call.Callee is IdentExpr { Name: "filter" or "sort_by" or "take" or "map" or "find" or "some" or "every" } helper)
            {
                EraType? elemType = inputType is ArrayType at ? at.Element : null;
                EraType? mapRet = null;
                foreach (var arg in call.Arguments)
                {
                    if (elemType is not null && arg.Value is ArrowFnExpr arrow)
                    {
                        mapRet = CheckContextualArrow(arrow, [elemType], scope);
                    }
                    else
                    {
                        CheckExpr(arg.Value, scope);
                    }
                }

                return helper.Name switch
                {
                    "filter" or "sort_by" or "take" => inputType,
                    "map" => new ArrayType(mapRet ?? EraType.Any),
                    "find" => (elemType ?? EraType.Any).MakeNullable(),
                    "some" or "every" => EraType.Bool,
                    _ => EraType.Any,
                };
            }

            var calleeType = CheckExpr(call.Callee, scope);
            var argTypes = new List<EraType> { inputType };
            foreach (var arg in call.Arguments) argTypes.Add(CheckExpr(arg.Value, scope));

            if (calleeType is FunctionType ft)
            {
                if (ft.TypeParameters is { Count: > 0 })
                {
                    var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                    for (int i = 0; i < Math.Min(ft.Parameters.Count, argTypes.Count); i++)
                    {
                        UnifyType(ft.Parameters[i].Type, argTypes[i], bindings);
                    }

                    var resolvedArgs = ft.TypeParameters.Select(tp => bindings.GetValueOrDefault(tp.Name, EraType.Any)).ToArray();
                    return ft.Instantiate(resolvedArgs).ReturnType;
                }

                if (call.Callee is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                    ShouldSpeculativelyInfer(fnDecl))
                {
                    return TryInferUntypedCallReturn(fnDecl, argTypes) ?? ft.ReturnType;
                }

                return ft.ReturnType;
            }

            return EraType.Any;
        }

        if (pipe.Target is ArrowFnExpr pipeArrow)
        {
            return CheckContextualArrow(pipeArrow, [inputType], scope);
        }

        var targetType = CheckExpr(pipe.Target, scope);
        if (targetType is FunctionType directFn)
        {
            if (directFn.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (directFn.Parameters.Count > 0) UnifyType(directFn.Parameters[0].Type, inputType, bindings);
                var resolvedArgs = directFn.TypeParameters.Select(tp => bindings.GetValueOrDefault(tp.Name, EraType.Any)).ToArray();
                return directFn.Instantiate(resolvedArgs).ReturnType;
            }

            if (pipe.Target is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                ShouldSpeculativelyInfer(fnDecl))
            {
                return TryInferUntypedCallReturn(fnDecl, [inputType]) ?? directFn.ReturnType;
            }

            return directFn.ReturnType;
        }

        return EraType.Any;
    }

    private EraType CheckAssign(AssignExpr assign, Scope scope)
    {
        if (assign.Target is IdentExpr id)
        {
            var sym = scope.Lookup(id.Name);
            if (sym is { IsConst: true })
            {
                Report("ERA201", DiagnosticSeverity.Error, $"不能对常量 '{id.Name}' 重新赋值。", assign.Span);
            }
        }
        else if (assign.Target is MemberExpr mem)
        {
            var targetType = CheckExpr(mem.Target, scope);
            if (targetType is ClassType cls && cls.Members.TryGetValue(mem.MemberName, out var info) && info.IsReadOnly)
            {
                Report("ERA202", DiagnosticSeverity.Error, $"不能修改只读成员 '{cls.Name}.{mem.MemberName}'。", assign.Span);
            }

            // 动态语言优势 + 静态提示：给对象字面量动态添加新属性时，自动扩展该变量的 ObjectShapeType！
            if (targetType is ObjectShapeType shape && assign.Operator == "=" && !shape.Fields.ContainsKey(mem.MemberName))
            {
                var rhsNew = CheckExpr(assign.Value, scope);
                if (mem.Target is IdentExpr objId)
                {
                    scope.UpdateExisting(objId.Name, shape.WithField(mem.MemberName, rhsNew));
                }

                if (!_suppressDiagnostics)
                {
                    _exprTypes[mem] = rhsNew;
                }

                return rhsNew;
            }
        }

        var lhs = CheckExpr(assign.Target, scope);
        var rhs = CheckExpr(assign.Value, scope);
        if (assign.Operator == "=" && lhs != EraType.Any && !rhs.IsAssignableTo(lhs))
        {
            Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{rhs}' 赋值给 '{lhs}'。", assign.Span);
        }

        return lhs;
    }

    private EraType CheckConditional(ConditionalExpr cond, Scope scope)
    {
        CheckExpr(cond.Condition, scope);
        var t = CheckExpr(cond.WhenTrue, scope);
        var f = CheckExpr(cond.WhenFalse, scope);
        return MergeTypes(t, f);
    }

    private EraType CheckIfExpr(IfExpr ifExpr, Scope scope)
    {
        CheckExpr(ifExpr.Condition, scope);
        var t = CheckBlockAsExpr(ifExpr.ThenBranch, new Scope(scope));
        var f = CheckBlockAsExpr(ifExpr.ElseBranch, new Scope(scope));
        return MergeTypes(t, f);
    }

    private EraType CheckBlockAsExpr(BlockStmt block, Scope scope)
    {
        var returns = new List<EraType>();
        _returnTypeCollectors.Push(returns);
        EraType last = EraType.Void;
        try
        {
            for (int i = 0; i < block.Statements.Count; i++)
            {
                var s = block.Statements[i];
                if (i == block.Statements.Count - 1 && s is ExprStmt es)
                {
                    last = CheckExpr(es.Expression, scope);
                }
                else
                {
                    CheckStmt(s, scope, null);
                }
            }
        }
        finally
        {
            _returnTypeCollectors.Pop();
        }

        if (returns.Count > 0)
        {
            return MergeReturnTypes(returns);
        }

        return last;
    }

    private EraType CheckSwitch(SwitchExpr sw, Scope scope)
    {
        var subjectType = CheckExpr(sw.Subject, scope);
        EraType? result = null;

        foreach (var arm in sw.Arms)
        {
            CheckPattern(arm.Pattern, scope);
            if (arm.Guard is not null) CheckExpr(arm.Guard, scope);
            var armType = CheckExpr(arm.Result, scope);
            result = result is null ? armType : MergeTypes(result, armType);
        }

        CheckSwitchExhaustiveness(
            subjectType,
            sw.IsComplete,
            sw.Arms.Select(a => (a.Pattern, a.Guard)),
            warnMissingWildcard: true,
            sw.Span);

        return result ?? EraType.Any;
    }


    private EraType CheckWithCopy(WithCopyExpr withCopy, Scope scope)
    {
        var srcType = CheckExpr(withCopy.Source, scope);
        if (srcType is ObjectShapeType shape)
        {
            var updated = new Dictionary<string, EraType>(shape.Fields, StringComparer.Ordinal);
            foreach (var o in withCopy.Overrides)
            {
                var vt = CheckExpr(o.Value, scope);
                if (o.IsSpread)
                {
                    if (vt is ObjectShapeType spreadShape)
                    {
                        foreach (var (k, v) in spreadShape.Fields) updated[k] = v;
                    }
                    else if (vt is RecordType spreadRec)
                    {
                        foreach (var (k, v) in spreadRec.Fields) updated[k] = v;
                    }
                }
                else if (o.Key is not null)
                {
                    updated[o.Key] = vt;
                }
            }

            return new ObjectShapeType(updated);
        }

        if (srcType is RecordType rec)
        {
            foreach (var o in withCopy.Overrides)
            {
                var vt = CheckExpr(o.Value, scope);
                if (o.IsSpread)
                {
                    IReadOnlyDictionary<string, EraType>? spreadFields = vt switch
                    {
                        ObjectShapeType spreadShape => spreadShape.Fields,
                        RecordType spreadRec => spreadRec.Fields,
                        _ => null,
                    };
                    if (spreadFields is not null)
                    {
                        foreach (var (k, v) in spreadFields)
                        {
                            if (!rec.Fields.TryGetValue(k, out var expectedFieldType))
                            {
                                Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{k}'。", o.Span);
                            }
                            else if (!v.IsAssignableTo(expectedFieldType))
                            {
                                Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{v}' 赋值给字段 '{rec}.{k}'（期望 '{expectedFieldType}'）。", o.Span);
                            }
                        }
                    }
                }
                else if (o.Key is not null)
                {
                    if (!rec.Fields.TryGetValue(o.Key, out var expectedFieldType))
                    {
                        Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{o.Key}'。", o.Span);
                    }
                    else if (!vt.IsAssignableTo(expectedFieldType))
                    {
                        Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{vt}' 赋值给字段 '{rec}.{o.Key}'（期望 '{expectedFieldType}'）。", o.Span);
                    }
                }
            }

            return rec;
        }

        foreach (var o in withCopy.Overrides) CheckExpr(o.Value, scope);
        return srcType;
    }

}
