using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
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
