namespace EraScript.Semantics;

/// <summary>编译器和编辑器共用的内置成员类型。未知成员的诊断策略由调用方决定。</summary>
internal static class BuiltInMembers
{
    private static readonly Dictionary<string, Func<ArrayType, EraType>> ArrayMembers = new(StringComparer.Ordinal)
    {
        ["length"] = _ => EraType.Int,
        ["push"] = array => new FunctionType([("item", array.Element, false)], EraType.Void),
        ["filter"] = array => Callback(array),
        ["sort_by"] = array => Callback(array),
        ["map"] = _ => Callback(new ArrayType(EraType.Any)),
        ["find"] = array => Callback(array.Element.MakeNullable()),
        ["some"] = _ => Callback(EraType.Bool),
        ["every"] = _ => Callback(EraType.Bool),
        ["count"] = _ => Callback(EraType.Int, optional: true),
    };

    private static readonly Dictionary<string, Func<ResultType, EraType>> ResultMembers = new(StringComparer.Ordinal)
    {
        ["is_ok"] = _ => EraType.Bool,
        ["is_err"] = _ => EraType.Bool,
        ["value"] = result => result.OkType.MakeNullable(),
        ["error"] = result => result.ErrType.MakeNullable(),
        ["unwrap"] = result => new FunctionType([], result.OkType),
        ["unwrap_or"] = result => new FunctionType([("fallback", result.OkType, false)], result.OkType),
        ["map"] = result => Callback(new ResultType(EraType.Any, result.ErrType)),
        ["map_err"] = result => Callback(new ResultType(result.OkType, EraType.Any)),
        ["and_then"] = result => Callback(new ResultType(EraType.Any, result.ErrType)),
    };

    private static FunctionType Callback(EraType returns, bool optional = false) =>
        new([("fn", EraType.Any, optional)], returns);

    internal static IEnumerable<string> ArrayNames => ArrayMembers.Keys;
    internal static IEnumerable<string> ResultNames => ResultMembers.Keys;

    internal static EraType? Resolve(ArrayType array, string name) =>
        ArrayMembers.GetValueOrDefault(name)?.Invoke(array);

    internal static EraType? Resolve(ResultType result, string name) =>
        ResultMembers.GetValueOrDefault(name)?.Invoke(result);
}
