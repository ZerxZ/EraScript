using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private void ValidateTypeParamConstraint(TypeParamType tp, EraType concrete, SourceSpan span)
    {
        if (tp.Constraint is null || concrete == EraType.Any || concrete is TypeParamType) return;
        if (!concrete.IsAssignableTo(tp.Constraint))
        {
            Report("ERA216", DiagnosticSeverity.Error,
                $"泛型实参 '{concrete}' 不满足类型参数 '{tp.Name}' 的约束 '{tp.Constraint}'。", span);
        }
    }

    private static void UnifyType(EraType pattern, EraType actual, Dictionary<string, EraType> bindings)
    {
        if (actual == EraType.Any) return;

        switch (pattern)
        {
            case TypeParamType tp:
                if (actual == EraType.Null) return;
                bindings[tp.Name] = bindings.TryGetValue(tp.Name, out var existing)
                    ? MergeTypes(existing, actual)
                    : actual;
                break;

            case NullableType np:
                UnifyType(np.Inner, actual.UnwrapNullable(), bindings);
                break;

            case ArrayType ap when actual is ArrayType aa:
                UnifyType(ap.Element, aa.Element, bindings);
                break;

            case MapType mp when actual is MapType ma:
                UnifyType(mp.KeyType, ma.KeyType, bindings);
                UnifyType(mp.ValueType, ma.ValueType, bindings);
                break;

            case RecordType rp when actual is RecordType ra && rp.Name == ra.Name:
                if (rp.TypeArguments is not null && ra.TypeArguments is not null)
                {
                    for (int i = 0; i < Math.Min(rp.TypeArguments.Count, ra.TypeArguments.Count); i++)
                    {
                        UnifyType(rp.TypeArguments[i], ra.TypeArguments[i], bindings);
                    }
                }
                else
                {
                    foreach (var (k, v) in rp.Fields)
                    {
                        if (ra.Fields.TryGetValue(k, out var av)) UnifyType(v, av, bindings);
                    }
                }

                break;

            case ClassType cp when actual is ClassType ca && cp.Name == ca.Name:
                if (cp.TypeArguments is not null && ca.TypeArguments is not null)
                {
                    for (int i = 0; i < Math.Min(cp.TypeArguments.Count, ca.TypeArguments.Count); i++)
                    {
                        UnifyType(cp.TypeArguments[i], ca.TypeArguments[i], bindings);
                    }
                }

                break;

            case FunctionType fp when actual is FunctionType fa:
                for (int i = 0; i < Math.Min(fp.Parameters.Count, fa.Parameters.Count); i++)
                {
                    UnifyType(fp.Parameters[i].Type, fa.Parameters[i].Type, bindings);
                }

                UnifyType(fp.ReturnType, fa.ReturnType, bindings);
                break;
        }
    }

    private static bool ShouldSpeculativelyInfer(FunctionDecl fn) =>
        fn.ReturnType is null;

    private EraType? TryInferUntypedCallReturn(FunctionDecl fn, IReadOnlyList<EraType> argTypes)
    {
        if (!_speculativeCallStack.Add(fn.Name)) return null;
        bool prevSuppress = _suppressDiagnostics;
        _suppressDiagnostics = true;
        try
        {
            var simScope = new Scope(_globalScope);
            for (int i = 0; i < fn.Parameters.Count; i++)
            {
                var p = fn.Parameters[i];
                EraType pt = i < argTypes.Count && argTypes[i] != EraType.Any
                    ? argTypes[i]
                    : ResolveParamType(p, _globalScope);
                simScope.Define(p.Name, pt);
            }

            return CheckFunctionBody(fn.Body, simScope, expected: null);
        }
        finally
        {
            _suppressDiagnostics = prevSuppress;
            _speculativeCallStack.Remove(fn.Name);
        }
    }

    private EraType InferSpeculativeExpr(EraExpr expr, Scope scope)
    {
        bool prevSuppress = _suppressDiagnostics;
        _suppressDiagnostics = true;
        try
        {
            return CheckExpr(expr, scope);
        }
        finally
        {
            _suppressDiagnostics = prevSuppress;
        }
    }

    private static EraType MergeTypes(EraType a, EraType b)
    {
        if (a.Equals(b)) return a;
        if (a == EraType.Null) return b.MakeNullable();
        if (b == EraType.Null) return a.MakeNullable();
        if (a.IsNumeric && b.IsNumeric) return EraType.Float;
        if (a.IsAssignableTo(b)) return b;
        if (b.IsAssignableTo(a)) return a;
        if (a is ObjectShapeType os1 && b is ObjectShapeType os2)
        {
            var common = new Dictionary<string, EraType>(StringComparer.Ordinal);
            foreach (var (k, v1) in os1.Fields)
            {
                if (os2.Fields.TryGetValue(k, out var v2)) common[k] = MergeTypes(v1, v2);
            }

            return new ObjectShapeType(common);
        }

        return EraType.Any;
    }
}
