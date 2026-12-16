using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private EraType CheckFunctionCall(CallExpr call, FunctionType ft, Scope scope)
    {
        // 若是 Lua 冒号调用 obj:method(args) 且函数签名首参为 self，则跳过隐式 self 形参
        if (call.IsColonCall && ft.Parameters.Count > 0 && ft.Parameters[0].Name == "self")
        {
            ft = new FunctionType(ft.Parameters.Skip(1).ToArray(), ft.ReturnType, ft.TypeParameters);
        }

        var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
        BindExplicitTypeArguments(call, ft, bindings);
        var argTypes = InferArguments(call, ft, scope, bindings);
        var effectiveFn = InstantiateFunction(call, ft, bindings);
        ValidateArguments(call, effectiveFn, argTypes);

        // 无返回标注的函数可按本次实参推导更精确的返回类型。
        EraType ret = effectiveFn.ReturnType;
        if (ft.TypeParameters is not { Count: > 0 } && call.Callee is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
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

    private void BindExplicitTypeArguments(CallExpr call, FunctionType ft, Dictionary<string, EraType> bindings)
    {
        if (call.TypeArguments is not { Count: > 0 }) return;
        if (ft.TypeParameters is not { Count: > 0 })
        {
            Report("ERA215", DiagnosticSeverity.Error, $"目标函数不是泛型，不能传入 {call.TypeArguments.Count} 个类型实参。", call.Span);
        }
        else if (call.TypeArguments.Count != ft.TypeParameters.Count)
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

    private EraType[] InferArguments(
        CallExpr call, FunctionType ft, Scope scope, Dictionary<string, EraType> bindings)
    {
        var argTypes = new EraType[call.Arguments.Count];
        bool inferTypes = ft.TypeParameters is { Count: > 0 } && call.TypeArguments is null;
        // 第一遍：先推导非箭头参数，并做泛型类型参数合一（Unification）
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (call.Arguments[i].Value is ArrowFnExpr) continue;
            var at = CheckExpr(call.Arguments[i].Value, scope);
            argTypes[i] = at;

            if (inferTypes)
            {
                var paramType = GetTargetParamType(ft, call.Arguments[i], i);
                if (paramType is not null)
                {
                    UnifyType(paramType, at, bindings);
                }
            }
        }

        // 第二遍：结合已推导出的泛型绑定，为箭头函数参数提供上下文类型推导，再反向合一返回类型。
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

                if (inferTypes && paramType is FunctionType rawArrowParam)
                {
                    UnifyType(rawArrowParam.ReturnType, actualArrowRet, bindings);
                }
            }
            else
            {
                argTypes[i] = CheckExpr(arrow, scope);
            }
        }

        return argTypes;
    }

    private FunctionType InstantiateFunction(CallExpr call, FunctionType ft, Dictionary<string, EraType> bindings)
    {
        if (ft.TypeParameters is not { Count: > 0 }) return ft;
        var resolvedTypeArgs = new EraType[ft.TypeParameters.Count];
        for (int i = 0; i < ft.TypeParameters.Count; i++)
        {
            var tp = ft.TypeParameters[i];
            var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
            resolvedTypeArgs[i] = concrete;
            ValidateTypeParamConstraint(tp, concrete, call.Span);
        }

        var effectiveFn = ft.Instantiate(resolvedTypeArgs);
        string callName = call.Callee switch
        {
            IdentExpr cid => cid.Name,
            MemberExpr cm => cm.MemberName,
            _ => "<call>",
        };
        RecordHint(callName, effectiveFn, TypeHintKind.GenericCall, call.Span);
        return effectiveFn;
    }

    private void ValidateArguments(CallExpr call, FunctionType effectiveFn, IReadOnlyList<EraType> argTypes)
    {
        // 校验实参类型与形参类型匹配（跳过打包为单个 opts 表的全命名参数调用）
        bool isNamedOptionsBagCall = call.Arguments.Count > 0 &&
            call.Arguments.All(a => a.Name is not null) &&
            effectiveFn.Parameters.Count == 1 &&
            effectiveFn.Parameters[0].Type == EraType.Any;
        if (isNamedOptionsBagCall) return;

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
}
