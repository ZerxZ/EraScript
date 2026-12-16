using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private TypeParameterScope? _typeParameters;

    // 即使声明触发 ERA223，后续诊断和编辑器查询仍需区分类和方法中的同名类型参数。
    private sealed class TypeParameterScope(EraTypeChecker checker) : IDisposable
    {
        private readonly TypeParameterScope? _outer = checker._typeParameters;
        private readonly Dictionary<string, TypeParamType> _names = new(StringComparer.Ordinal);
        private readonly List<TypeParamType> _parameters = [];

        public IReadOnlyList<TypeParamType> Parameters => _parameters;

        public TypeParamType? Lookup(string name) =>
            _names.TryGetValue(name, out var type) ? type : _outer?.Lookup(name);

        public void Bind(IReadOnlyList<EraTypeParam> declarations)
        {
            // 先登记全部名称，让约束可以引用自身和同一列表中稍后声明的参数。
            foreach (var parameter in declarations)
                _names[parameter.Name] = new TypeParamType(parameter.Name);

            foreach (var parameter in declarations)
            {
                var constraint = parameter.Constraint is null ? null : checker.ResolveTypeRef(parameter.Constraint);
                var type = new TypeParamType(parameter.Name, constraint);
                _names[parameter.Name] = type;
                _parameters.Add(type);
            }
        }

        public void Dispose() => checker._typeParameters = _outer;
    }

    private TypeParameterScope? EnterTypeParameters(IReadOnlyList<EraTypeParam>? declarations)
    {
        if (declarations is not { Count: > 0 }) return null;

        var scope = new TypeParameterScope(this);
        _typeParameters = scope;
        try
        {
            scope.Bind(declarations);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private EraType ResolveTypeRef(EraTypeRef? typeRef, EraType? fallback = null)
    {
        if (typeRef is null) return fallback ?? EraType.Any;
        return typeRef switch
        {
            NullableTypeRef n => ResolveTypeRef(n.Inner).MakeNullable(),
            ArrayTypeRef a => new ArrayType(ResolveTypeRef(a.Element)),
            FunctionTypeRef f => new FunctionType(
                f.ParameterTypes.Select((pt, idx) => ($"p{idx}", ResolveTypeRef(pt), false)).ToArray(),
                ResolveTypeRef(f.ReturnType)),
            GenericTypeRef g => ResolveGenericTypeRef(g),
            SimpleTypeRef s => _typeParameters?.Lookup(s.Name) is { } tp ? tp
                : _classes.TryGetValue(s.Name, out var c) ? c
                : _records.TryGetValue(s.Name, out var r) ? r
                : _interfaces.TryGetValue(s.Name, out var i) ? i
                : _enums.TryGetValue(s.Name, out var en) ? en
                : _catalog.NamedTypes.TryGetValue(s.Name, out var h) ? h
                : EraType.Any,
            _ => EraType.Any,
        };
    }

    private EraType ResolveGenericTypeRef(GenericTypeRef g)
    {
        var args = g.TypeArguments.Select(a => ResolveTypeRef(a)).ToArray();

        // 内建容器：Map<K, V> 与一等结果类型 Result<T> / Result<T, E>
        if (g.Name == "Map")
        {
            if (args.Length != 2)
            {
                Report("ERA215", DiagnosticSeverity.Error, $"内建容器 Map<K, V> 需要 2 个类型实参，实际传入 {args.Length} 个。", g.Span);
                return EraType.Any;
            }

            return new MapType(args[0], args[1]);
        }

        if (g.Name == "Result")
        {
            if (args.Length is < 1 or > 2)
            {
                Report("ERA215", DiagnosticSeverity.Error, $"内建类型 Result<T, E> 需要 1 或 2 个类型实参，实际传入 {args.Length} 个。", g.Span);
                return EraType.Any;
            }

            return new ResultType(args[0], args.Length == 2 ? args[1] : EraType.String);
        }

        Report("ERA223", DiagnosticSeverity.Error,
            $"EraScript 仅保留内建容器 'Map<K, V>'、'Result<T, E>' 与数组 'T[]'，禁止自定义泛型类型引用 '{g.Name}<...>'。",
            g.Span);
        return EraType.Any;
    }
}
