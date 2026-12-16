using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private EraType CheckCall(CallExpr call, Scope scope)
    {
        call = BindImportedFragment(call, scope);
        ValidateCallSyntax(call);

        if (call.Callee is IdentExpr { Name: "Ok" or "Err" } resCtor && call.Arguments.Count == 1)
        {
            _ = CheckExpr(call.Callee, scope);
            var argType = CheckExpr(call.Arguments[0].Value, scope);
            return resCtor.Name == "Ok"
                ? new ResultType(argType, EraType.Any)
                : new ResultType(EraType.Any, argType);
        }

        CheckSpeakerGroup(call, scope);
        var (callee, receiver) = CheckCallee(call.Callee, scope);
        if (receiver is ResultType result &&
            call.Callee is MemberExpr { MemberName: "map" or "map_err" or "and_then" } method)
        {
            return CheckResultMethod(call, method.MemberName, result, scope);
        }

        CheckCallStyle(call);
        var unwrapped = callee.UnwrapNullable();
        if (receiver is ArrayType array &&
            call.Callee is MemberExpr { MemberName: "filter" or "map" or "find" or "some" or "every" or "sort_by" or "count" } member)
        {
            return CheckArrayMethod(call, member.MemberName, array.Element, unwrapped, scope);
        }

        var returnType = unwrapped is FunctionType function
            ? CheckFunctionCall(call, function, scope)
            : CheckDynamicCall(call, scope);
        CheckChoiceArguments(call);
        return returnType;
    }

    private CallExpr BindImportedFragment(CallExpr call, Scope scope)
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

        return call;
    }

    private void ValidateCallSyntax(CallExpr call)
    {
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
    }

    private (EraType Callee, EraType? Receiver) CheckCallee(EraExpr callee, Scope scope)
    {
        if (callee is not MemberExpr member) return (CheckExpr(callee, scope), null);

        // 每层只访问一次接收对象，避免在 map 链中重复遍历前面的整棵表达式树。
        var target = CheckExpr(member.Target, scope);
        var type = CheckMember(member, target);
        return (RecordExpressionType(member, type), target.UnwrapNullable());
    }

    private void CheckCallStyle(CallExpr call)
    {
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
    }

    private EraType CheckDynamicCall(CallExpr call, Scope scope)
    {
        foreach (var arg in call.Arguments) CheckExpr(arg.Value, scope);
        return EraType.Any;
    }

    private EraType CheckResultMethod(CallExpr call, string method, ResultType res, Scope scope)
    {
        EraType? callbackRet = null;
        EraType paramInput = method == "map_err" ? res.ErrType : res.OkType;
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

        EraType resultOut = method switch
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

    private EraType CheckArrayMethod(CallExpr call, string method, EraType element, EraType callee, Scope scope)
    {
        EraType? mapReturnElem = null;
        foreach (var arg in call.Arguments)
        {
            if (arg.Value is ArrowFnExpr arrow)
            {
                mapReturnElem = CheckContextualArrow(arrow, [element], scope);
            }
            else
            {
                CheckExpr(arg.Value, scope);
            }
        }

        if (method == "map" && mapReturnElem is not null)
        {
            var mapped = new ArrayType(mapReturnElem);
            return call.IsOptional ? mapped.MakeNullable() : mapped;
        }

        var arrRet = callee is FunctionType aft ? aft.ReturnType : EraType.Any;
        return call.IsOptional ? arrRet.MakeNullable() : arrRet;
    }
}
