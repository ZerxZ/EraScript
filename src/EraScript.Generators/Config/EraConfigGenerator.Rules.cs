using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static EraScript.Generators.GeneratorSymbols;

namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    internal static void CheckRules(IPropertySymbol property, Action<AttributeData, string> report) =>
        ReadRules(property, ClassifyFieldType(property.Type), report);

    // 诊断和发射共用属性解析。增量模型只保存生成的初始化器，不持有 Roslyn 符号。
    private static (string Initializers, string? Choices) ReadRules(IPropertySymbol property, FieldShape shape, Action<AttributeData, string>? report = null)
    {
        var rules = new List<string>();
        string? choices = null;
        if (shape.IsMap) rules.Add("MapValueType = " + shape.MapValEraTypeExpr);
        bool reserved = FindAttribute(property, "ConfigKey") is not null ||
            (FirstString(FindAttribute(property, "Name")) ?? ToSnakeCase(property.Name)) == "extends";
        var targets = new HashSet<string>();
        foreach (var attribute in property.GetAttributes())
        {
            void Error(string message) => report?.Invoke(attribute, message);
            string? initializer = attribute.AttributeClass?.ToDisplayString() switch
            {
                Prefix + "RequiredAttribute" => "Required = true",
                Prefix + "LengthAttribute" => Bounds("Length", attribute, shape, Error),
                Prefix + "RangeAttribute" => Bounds("Range", attribute, shape, Error),
                Prefix + "ElementRangeAttribute" => Bounds("ElementRange", attribute, shape, Error),
                Prefix + "AllowedValuesAttribute" => Options(attribute, shape, Error, out choices),
                Prefix + "ReferenceAttribute" => Reference(attribute, shape, targets, Error),
                _ => null
            };
            if (initializer == null) continue;
            if (reserved) Error("实体键和 extends 不接受字段约束。");
            else rules.Add(initializer);
        }
        return (string.Join(", ", rules), choices);
    }

    private static string? Bounds(string rule, AttributeData attribute, FieldShape shape, Action<string> error)
    {
        var args = attribute.ConstructorArguments;
        if (args.Length != 2 || args[0].Value is null || args[1].Value is null) return null;
        long min = Convert.ToInt64(args[0].Value);
        long max = Convert.ToInt64(args[1].Value);
        if (min > max) error($"Era{rule} 的下限不能大于上限。");
        else if (rule == "Length" && (min < 0 || !(shape.Collection || shape.Text)))
            error("EraLength 需要字符串或集合，长度不能为负。");
        else if (rule == "Range" && (shape.Collection || !shape.Numeric))
            error("EraRange 需要数值标量。");
        else if (rule == "ElementRange" && (!shape.Collection || !shape.Numeric))
            error("EraElementRange 需要数值列表或数值映射。");
        else return $"{rule} = ({args[0].ToCSharpString()}, {args[1].ToCSharpString()})";
        return null;
    }

    private static string? Options(AttributeData attribute, FieldShape shape, Action<string> error, out string? choices)
    {
        choices = null;
        if (!shape.Text)
        {
            error("EraAllowedValues 需要字符串、字符串列表或字符串映射值。");
            return null;
        }
        var args = attribute.ConstructorArguments;
        var values = args.Length == 1 && args[0].Kind == TypedConstantKind.Array && !args[0].IsNull
            ? args[0].Values.Select(v => v.Value as string).ToArray() : Array.Empty<string?>();
        bool ignoreCase = GetNamedBool(attribute, "IgnoreCase", false);
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (values.Length == 0 || values.Any(string.IsNullOrWhiteSpace) || values.Distinct(comparer).Count() != values.Length)
        {
            error("EraAllowedValues 需要非空且互不重复的选项。");
            return null;
        }
        string options = string.Join(", ", values.Select(v => Quote(v!)));
        choices = string.Join(",", values.Select(v => v!.Replace("\\", "\\\\").Replace(",", "\\,").Replace("|", "\\|")));
        return $"AllowedValues = new string[] {{ {options} }}, IgnoreCase = {BoolLit(ignoreCase)}";
    }

    private static string? Reference(AttributeData attribute, FieldShape shape, HashSet<string> targets, Action<string> error)
    {
        bool key = GetNamedBool(attribute, "MapKey", false);
        string member = key ? "KeyReference" : "ValueReference";
        if (FirstString(attribute) is not { } target || target.Trim() != target)
            error("EraReference 需要有效的目标配置块名称。");
        else if (key ? !shape.IsMap : !shape.Text)
            error(key ? "MapKey 只能用于映射。" : "EraReference 需要字符串、字符串列表或字符串映射值。");
        else if (!targets.Add(member))
            error("同一位置只能声明一个引用目标。");
        else
        {
            bool optional = GetNamedBool(attribute, "AllowEmptyCatalog", false);
            return $"{member} = new global::EraScript.Config.EraConfigReference({Quote(target)}, {BoolLit(optional)})";
        }
        return null;
    }
}
