using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private EraType CheckMember(MemberExpr mem, Scope scope)
    {
        var targetType = CheckExpr(mem.Target, scope);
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

    private EraType CheckCall(CallExpr call, Scope scope)
    {
        if (call.Callee is IdentExpr target && _importedFragments.TryGetValue(target.Name, out var signature) &&
            ReferenceEquals(scope.Lookup(target.Name), _globalScope.Lookup(target.Name)))
        {
            if (ErkKojoParser.BindArguments(signature, call.Arguments, call.Span, out var arguments) is { } error)
                Report("ERA100", DiagnosticSeverity.Error, $"片段 {target.Name} {error}", call.Span);
            else
            {
                _fragmentArguments[call] = arguments;
                call = call with { Arguments = arguments };
            }
        }

        if (call.TypeArguments is { Count: > 0 })
        {
            Report("ERA223", DiagnosticSeverity.Error,
                "EraScript 禁止调用点显式泛型实参 '<...>' 等类型操作语法，请直接传参并依赖自动类型推导。",
                call.Span);
        }

        if (call.Callee is IdentExpr forbiddenCallee && ForbiddenTypeOrMetaOps.Contains(forbiddenCallee.Name))
        {
            Report("ERA223", DiagnosticSeverity.Error,
                $"EraScript 禁止底层元表或类型反射操作 '{forbiddenCallee.Name}(...)'，以保障游戏脚本的可读性与安全边界。",
                call.Span);
        }

        // 0. 一等 Result<T, E> 构造器 Ok(v) / Err(e) 精准泛型推导
        if (call.Callee is IdentExpr { Name: "Ok" or "Err" } resCtor && call.Arguments.Count == 1)
        {
            _ = CheckExpr(call.Callee, scope);
            var argType = CheckExpr(call.Arguments[0].Value, scope);
            return resCtor.Name == "Ok"
                ? new ResultType(argType, EraType.Any)
                : new ResultType(EraType.Any, argType);
        }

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

        // 0.2. ask([...]) 选项数组元数据字段静态类型校验（when/lock 须为 bool，reason/label/id 须为 string）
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
                    var valType = CheckExpr(entry.Value, scope);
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

        // 0.5. Result<T, E> 链式高阶方法上下文推导（map / map_err / and_then）
        if (call.Callee is MemberExpr { MemberName: "map" or "map_err" or "and_then" } resMem)
        {
            var recvType = CheckExpr(resMem.Target, scope).UnwrapNullable();
            if (recvType is ResultType res)
            {
                _ = CheckExpr(call.Callee, scope);
                EraType? callbackRet = null;
                EraType paramInput = resMem.MemberName == "map_err" ? res.ErrType : res.OkType;
                foreach (var arg in call.Arguments)
                {
                    if (arg.Value is ArrowFnExpr arrow)
                    {
                        callbackRet = CheckContextualArrow(arrow, [paramInput], scope);
                    }
                    else
                    {
                        var argT = CheckExpr(arg.Value, scope);
                        if (argT is FunctionType argFn) callbackRet = argFn.ReturnType;
                    }
                }

                EraType resultOut = resMem.MemberName switch
                {
                    "map" => new ResultType(callbackRet ?? EraType.Any, res.ErrType),
                    "map_err" => new ResultType(res.OkType, callbackRet ?? EraType.Any),
                    "and_then" => callbackRet is ResultType chained
                        ? new ResultType(chained.OkType, chained.ErrType == EraType.Any ? res.ErrType : chained.ErrType)
                        : new ResultType(EraType.Any, res.ErrType),
                    _ => res,
                };
                return call.IsOptional ? resultOut.MakeNullable() : resultOut;
            }
        }

        // 1. 数组内建高阶方法（上下文推导回调参数类型）
        EraType? contextualArrayElem = null;
        if (call.Callee is MemberExpr { MemberName: "filter" or "map" or "find" or "some" or "every" or "sort_by" or "count" } mCall)
        {
            var recvType = CheckExpr(mCall.Target, scope).UnwrapNullable();
            if (recvType is ArrayType arr) contextualArrayElem = arr.Element;
        }

        var calleeType = CheckExpr(call.Callee, scope);

        if (call.IsColonCall)
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 冒号方法调用 'obj:method()'（合法但不推荐）；在 EraScript 中推荐使用点号调用 'obj.method()'。", call.Span);
        }

        // 本地化守卫：台词演出调用内不建议使用反引号模板字符串
        if (IsDialogueCall(call.Callee) && call.Arguments.Count > 0 && call.Arguments[0].Value is TemplateStringExpr tpl &&
            tpl.Parts.Any(p => p.IsExpression && !p.IsKojoParameter))
        {
            Report("ERA301", DiagnosticSeverity.Warning, "台词演出建议使用双引号 + '{placeholder}' 命名占位符以支持 ParaTranz 提取，不建议使用反引号模板字符串。", tpl.Span);
        }

        var unwrapped = calleeType.UnwrapNullable();

        // 2. 数组链式高阶方法特化路径
        if (contextualArrayElem is not null && call.Callee is MemberExpr arrMem)
        {
            EraType? mapReturnElem = null;
            foreach (var arg in call.Arguments)
            {
                if (arg.Value is ArrowFnExpr arrow)
                {
                    mapReturnElem = CheckContextualArrow(arrow, [contextualArrayElem], scope);
                }
                else
                {
                    CheckExpr(arg.Value, scope);
                }
            }

            if (arrMem.MemberName == "map" && mapReturnElem is not null)
            {
                var mapped = new ArrayType(mapReturnElem);
                return call.IsOptional ? mapped.MakeNullable() : mapped;
            }

            var arrRet = unwrapped is FunctionType aft ? aft.ReturnType : EraType.Any;
            return call.IsOptional ? arrRet.MakeNullable() : arrRet;
        }

        // 3. 泛型函数 / 泛型记录构造器 / 普通函数调用（支持显式 <T> 与全自动实参类型推导 + 回调上下文推导）
        if (unwrapped is FunctionType ft)
        {
            // 若是 Lua 冒号调用 obj:method(args) 且函数签名首参为 self，则跳过隐式 self 形参
            if (call.IsColonCall && ft.Parameters.Count > 0 && ft.Parameters[0].Name == "self")
            {
                ft = new FunctionType(ft.Parameters.Skip(1).ToArray(), ft.ReturnType, ft.TypeParameters);
            }

            FunctionType effectiveFn = ft;
            var argTypes = new EraType[call.Arguments.Count];
            var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
            bool hasTypeParams = ft.TypeParameters is { Count: > 0 };

            if (call.TypeArguments is { Count: > 0 })
            {
                if (!hasTypeParams)
                {
                    Report("ERA215", DiagnosticSeverity.Error, $"目标函数不是泛型，不能传入 {call.TypeArguments.Count} 个类型实参。", call.Span);
                }
                else if (call.TypeArguments.Count != ft.TypeParameters!.Count)
                {
                    Report("ERA215", DiagnosticSeverity.Error,
                        $"泛型类型实参数量不匹配：期望 {ft.TypeParameters.Count} 个，实际传入 {call.TypeArguments.Count} 个。", call.Span);
                }
                else
                {
                    for (int i = 0; i < ft.TypeParameters.Count; i++)
                    {
                        var concrete = ResolveTypeRef(call.TypeArguments[i]);
                        bindings[ft.TypeParameters[i].Name] = concrete;
                    }
                }
            }

            // 第一遍：先推导非箭头参数，并做泛型类型参数合一（Unification）
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (call.Arguments[i].Value is ArrowFnExpr) continue;
                var at = CheckExpr(call.Arguments[i].Value, scope);
                argTypes[i] = at;

                if (hasTypeParams && call.TypeArguments is null)
                {
                    var paramType = GetTargetParamType(ft, call.Arguments[i], i);
                    if (paramType is not null)
                    {
                        UnifyType(paramType, at, bindings);
                    }
                }
            }

            // 第二遍：结合已推导出的泛型绑定，为箭头函数参数提供上下文类型推导，再反向合一返回类型（例如 R）！
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (call.Arguments[i].Value is not ArrowFnExpr arrow) continue;

                var paramType = GetTargetParamType(ft, call.Arguments[i], i);
                var substitutedParam = paramType?.Substitute(bindings);
                if (substitutedParam is FunctionType expectedArrow)
                {
                    var expectedParamTypes = expectedArrow.Parameters.Select(p => p.Type).ToArray();
                    var actualArrowRet = CheckContextualArrow(arrow, expectedParamTypes, scope);
                    var actualArrowFn = new FunctionType(
                        arrow.Parameters.Select((p, idx) => (p.Name, idx < expectedParamTypes.Length ? expectedParamTypes[idx] : EraType.Any, p.DefaultValue is not null)).ToArray(),
                        actualArrowRet);
                    argTypes[i] = actualArrowFn;

                    if (hasTypeParams && call.TypeArguments is null && paramType is FunctionType rawArrowParam)
                    {
                        UnifyType(rawArrowParam.ReturnType, actualArrowRet, bindings);
                    }
                }
                else
                {
                    argTypes[i] = CheckExpr(arrow, scope);
                }
            }

            // 校验泛型约束并实例化
            if (hasTypeParams)
            {
                var resolvedTypeArgs = new EraType[ft.TypeParameters!.Count];
                for (int i = 0; i < ft.TypeParameters.Count; i++)
                {
                    var tp = ft.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedTypeArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, call.Span);
                }

                effectiveFn = ft.Instantiate(resolvedTypeArgs);
                string callName = call.Callee switch
                {
                    IdentExpr cid => cid.Name,
                    MemberExpr cm => cm.MemberName,
                    _ => "<call>",
                };
                RecordHint(callName, effectiveFn, TypeHintKind.GenericCall, call.Span);
            }

            // 校验实参类型与形参类型匹配（跳过打包为单个 opts 表的全命名参数调用）
            bool isNamedOptionsBagCall = call.Arguments.Count > 0 &&
                call.Arguments.All(a => a.Name is not null) &&
                effectiveFn.Parameters.Count == 1 &&
                effectiveFn.Parameters[0].Type == EraType.Any;

            if (!isNamedOptionsBagCall)
            {
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    if (call.Arguments[i].UseDefault) continue;
                    var targetParamType = GetTargetParamType(effectiveFn, call.Arguments[i], i);
                    if (targetParamType is not null && targetParamType != EraType.Any && argTypes[i] != EraType.Any &&
                        !argTypes[i].IsAssignableTo(targetParamType))
                    {
                        Report("ERA204", DiagnosticSeverity.Error,
                            $"参数类型不匹配：无法将 '{argTypes[i]}' 传入期望 '{targetParamType}' 的参数。",
                            call.Arguments[i].Span);
                    }
                }
            }

            // 动态语言级调用点特化推导：对无类型标注的普通函数（如 function wrap(x) { return { v: x } }），按实参类型推导精准返回类型！
            EraType ret = effectiveFn.ReturnType;
            if (!hasTypeParams && call.Callee is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                ShouldSpeculativelyInfer(fnDecl))
            {
                var specialized = TryInferUntypedCallReturn(fnDecl, argTypes);
                if (specialized is not null && specialized != EraType.Any)
                {
                    ret = specialized;
                }
            }

            return call.IsOptional ? ret.MakeNullable() : ret;
        }

        // 非函数已知类型（如 dynamic/any）：照常检查全部实参
        foreach (var arg in call.Arguments) CheckExpr(arg.Value, scope);
        return EraType.Any;
    }

    private static EraType? GetTargetParamType(FunctionType ft, EraCallArg arg, int index)
    {
        if (arg.Name is not null)
        {
            foreach (var p in ft.Parameters)
            {
                if (p.Name == arg.Name) return p.Type;
            }

            return null;
        }

        if (ft.VariadicElementType is not null && ft.Parameters.Count > 0 && index >= ft.Parameters.Count - 1)
        {
            return ft.VariadicElementType;
        }

        return index < ft.Parameters.Count ? ft.Parameters[index].Type : null;
    }

    private EraType CheckContextualArrow(ArrowFnExpr arrow, IReadOnlyList<EraType> expectedParamTypes, Scope scope)
    {
        var arrowScope = new Scope(scope);
        var ps = new List<(string, EraType, bool)>(arrow.Parameters.Count);
        for (int i = 0; i < arrow.Parameters.Count; i++)
        {
            var p = arrow.Parameters[i];
            EraType pt = p.Type is not null
                ? ResolveTypeRef(p.Type)
                : (i < expectedParamTypes.Count ? expectedParamTypes[i] : EraType.Any);
            arrowScope.Define(p.Name, pt);
            ps.Add((p.Name, pt, p.DefaultValue is not null));
            if (p.Type is null && pt != EraType.Any)
            {
                RecordHint(p.Name, pt, TypeHintKind.Parameter, p.Span);
            }
        }

        EraType bodyType = arrow.ExpressionBody is not null
            ? CheckExpr(arrow.ExpressionBody, arrowScope)
            : CheckBlockAsExpr(arrow.BlockBody!, arrowScope);

        if (!_suppressDiagnostics)
        {
            _exprTypes[arrow] = new FunctionType(ps, bodyType);
        }

        return bodyType;
    }

    private bool IsDialogueCall(EraExpr callee) => callee switch
    {
        IdentExpr { Name: var name } when name is "nar" or "say" || _catalog.LocalizationFunctions.Contains(name) => true,
        IdentExpr id when _usingBindings.TryGetValue(id, out var ub) && ub.IsCharacterExpression => true,
        MemberExpr mem when _exprTypes.TryGetValue(mem.Target, out var t) && t is HostObjectType { IsCharacter: true } => true,
        _ => false,
    };

    private EraType CheckNew(NewExpr n, Scope scope)
    {
        if (n.TypeArguments is { Count: > 0 })
        {
            Report("ERA223", DiagnosticSeverity.Error,
                $"EraScript 禁止泛型构造语法 'new {n.TypeName}<...>(...)'，请使用具体类型 'new {n.TypeName}(...)'。",
                n.Span);
        }

        var argTypes = new EraType[n.Arguments.Count];
        for (int i = 0; i < n.Arguments.Count; i++)
        {
            argTypes[i] = CheckExpr(n.Arguments[i].Value, scope);
        }

        if (_classes.TryGetValue(n.TypeName, out var cls))
        {
            if (cls.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (n.TypeArguments is { Count: > 0 })
                {
                    if (n.TypeArguments.Count != cls.TypeParameters.Count)
                    {
                        Report("ERA215", DiagnosticSeverity.Error,
                            $"泛型类 '{cls.Name}' 期望 {cls.TypeParameters.Count} 个类型实参，实际传入 {n.TypeArguments.Count} 个。", n.Span);
                    }
                    else
                    {
                        for (int i = 0; i < cls.TypeParameters.Count; i++)
                        {
                            bindings[cls.TypeParameters[i].Name] = ResolveTypeRef(n.TypeArguments[i]);
                        }
                    }
                }
                else if (_classDecls.TryGetValue(cls.Name, out var clsDecl))
                {
                    // 省略 <T> 时，自动从主构造函数实参推导泛型实参（如 new Box(42) -> Box<int>）！
                    for (int i = 0; i < Math.Min(clsDecl.PrimaryCtorParams.Count, argTypes.Length); i++)
                    {
                        var p = clsDecl.PrimaryCtorParams[i];
                        if (cls.Members.TryGetValue(p.Name, out var mem))
                        {
                            UnifyType(mem.Type, argTypes[i], bindings);
                        }
                    }
                }

                var resolvedArgs = new EraType[cls.TypeParameters.Count];
                for (int i = 0; i < cls.TypeParameters.Count; i++)
                {
                    var tp = cls.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, n.Span);
                }

                var instantiated = cls.Instantiate(resolvedArgs);
                RecordHint($"new {cls.Name}", instantiated, TypeHintKind.GenericCall, n.Span);
                return instantiated;
            }

            if (n.TypeArguments is { Count: > 0 })
            {
                Report("ERA215", DiagnosticSeverity.Error, $"类 '{cls.Name}' 不是泛型类，不能传入类型实参。", n.Span);
            }

            return cls;
        }

        if (_records.TryGetValue(n.TypeName, out var rec))
        {
            if (rec.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (n.TypeArguments is { Count: > 0 })
                {
                    if (n.TypeArguments.Count != rec.TypeParameters.Count)
                    {
                        Report("ERA215", DiagnosticSeverity.Error,
                            $"泛型记录 '{rec.Name}' 期望 {rec.TypeParameters.Count} 个类型实参，实际传入 {n.TypeArguments.Count} 个。", n.Span);
                    }
                    else
                    {
                        for (int i = 0; i < rec.TypeParameters.Count; i++)
                        {
                            bindings[rec.TypeParameters[i].Name] = ResolveTypeRef(n.TypeArguments[i]);
                        }
                    }
                }
                else
                {
                    int i = 0;
                    foreach (var ft in rec.Fields.Values)
                    {
                        if (i < argTypes.Length) UnifyType(ft, argTypes[i], bindings);
                        i++;
                    }
                }

                var resolvedArgs = new EraType[rec.TypeParameters.Count];
                for (int i = 0; i < rec.TypeParameters.Count; i++)
                {
                    var tp = rec.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, n.Span);
                }

                return rec.Instantiate(resolvedArgs);
            }

            return rec;
        }

        Report("ERA206", DiagnosticSeverity.Error, $"未找到类型 '{n.TypeName}'。", n.Span);
        return EraType.Any;
    }

    private EraType CheckArrow(ArrowFnExpr arrow, Scope scope)
    {
        var arrowScope = new Scope(scope);
        var ps = new List<(string, EraType, bool)>();
        foreach (var p in arrow.Parameters)
        {
            var pt = ResolveParamType(p, scope);
            arrowScope.Define(p.Name, pt);
            ps.Add((p.Name, pt, p.DefaultValue is not null || p.IsParams));
        }

        var arrowVarElem = ExtractVariadicElementType(arrow.Parameters, ps, validatePosition: true);
        EraType ret = arrow.ExpressionBody is not null
            ? CheckExpr(arrow.ExpressionBody, arrowScope)
            : CheckBlockAsExpr(arrow.BlockBody!, arrowScope);
        return new FunctionType(ps, ret, VariadicElementType: arrowVarElem);
    }

}
