using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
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
}
