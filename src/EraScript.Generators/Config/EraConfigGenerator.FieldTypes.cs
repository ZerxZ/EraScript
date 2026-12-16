using Microsoft.CodeAnalysis;

namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    private const string EraInt = "global::EraScript.Semantics.EraType.Int";
    private const string EraFloat = "global::EraScript.Semantics.EraType.Float";
    private const string EraBool = "global::EraScript.Semantics.EraType.Bool";
    private const string EraString = "global::EraScript.Semantics.EraType.String";
    private const string EraAny = "global::EraScript.Semantics.EraType.Any";
    private const string AstReader = "global::EraScript.Config.EraConfigAstReader.";

    // 标量、数组元素、映射值共用这一份类型映射，校验和水合也调用同一个读取器。
    private static (string EraType, string Reader) ClassifyScalar(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_String => (EraString, "TryReadString"),
        SpecialType.System_Int32 => (EraInt, "TryReadInt"),
        SpecialType.System_UInt16 => (EraInt, "TryReadUShort"),
        SpecialType.System_UInt32 => (EraInt, "TryReadUInt"),
        SpecialType.System_Int64 => (EraInt, "TryReadLong"),
        SpecialType.System_UInt64 => (EraInt, "TryReadUlong"),
        SpecialType.System_Single => (EraFloat, "TryReadSingle"),
        SpecialType.System_Double => (EraFloat, "TryReadDouble"),
        SpecialType.System_Boolean => (EraBool, "TryReadBool"),
        _ => (EraAny, ""),
    };

    private readonly record struct FieldShape(FieldHydrationKind Hydration, string EraTypeExpr, bool IsArray, bool IsMap,
        string MapValEraTypeExpr, string ElemCsType, string Reader)
    {
        public bool Collection => IsArray || IsMap;
        public bool Numeric => (IsMap ? MapValEraTypeExpr : EraTypeExpr) is EraInt or EraFloat;
        public bool Text => Reader == "TryReadString";
    }

    private static FieldShape ClassifyFieldType(ITypeSymbol type)
    {
        var named = type as INamedTypeSymbol;
        bool nullable = named?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        var scalar = nullable ? named!.TypeArguments[0] : type;
        var (eraType, reader) = ClassifyScalar(scalar);
        if (reader.Length > 0)
            return new(FieldHydrationKind.Scalar, eraType, false, false, EraAny, "", reader);
        if (scalar.SpecialType == SpecialType.System_Object)
            return new(FieldHydrationKind.ScalarObject, EraAny, false, false, EraAny, "", "");
        if (scalar.TypeKind == TypeKind.Enum)
            return new(nullable ? FieldHydrationKind.None : FieldHydrationKind.Enum, EraString, false, false, EraAny, "", "");

        string? defName = named?.ConstructedFrom.ToDisplayString();
        bool isCollection = defName is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>"
            or "System.Collections.Generic.ICollection<T>" or "System.Collections.Generic.IList<T>";
        bool isMap = defName is ("System.Collections.Generic.Dictionary<TKey, TValue>" or "System.Collections.Generic.IDictionary<TKey, TValue>")
            && named!.TypeArguments[0].SpecialType == SpecialType.System_String;

        ITypeSymbol? element = type is IArrayTypeSymbol { Rank: 1 } array ? array.ElementType
            : isCollection ? named!.TypeArguments[0]
            : isMap ? named!.TypeArguments[1] : null;
        if (element is not null)
        {
            string elemName = element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var (elementType, elementReader) = ClassifyScalar(element);
            if (isMap)
            {
                var kind = element.SpecialType == SpecialType.System_Object ? FieldHydrationKind.ObjectMap
                    : elementReader.Length == 0 ? FieldHydrationKind.None : FieldHydrationKind.Map;
                return new(kind, EraAny, false, true, elementType, elemName, elementReader);
            }

            if (elementReader.Length > 0)
            {
                var kind = isCollection ? FieldHydrationKind.Collection : FieldHydrationKind.Array;
                return new(kind, elementType, true, false, EraAny, elemName, elementReader);
            }

            if (isCollection && element is INamedTypeSymbol elemNamed &&
                elemNamed.InstanceConstructors.Any(c =>
                    c.DeclaredAccessibility == Accessibility.Public &&
                    c.Parameters.Length >= 1 &&
                    c.Parameters[0].Type.SpecialType == SpecialType.System_String &&
                    c.Parameters.Skip(1).All(p => p.IsOptional)))
            {
                return new(FieldHydrationKind.StringConstructibleCollection, EraString, true, false, EraAny, elemName, "");
            }
        }

        return new(FieldHydrationKind.None, EraAny, false, false, EraAny, "", "");
    }
}
