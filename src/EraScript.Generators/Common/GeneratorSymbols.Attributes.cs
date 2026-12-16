using Microsoft.CodeAnalysis;

namespace EraScript.Generators;

internal static partial class GeneratorSymbols
{
    internal const string Prefix = "EraScript.Attributes.Era";
    internal static AttributeData? FindAttribute(ISymbol member, string name) =>
        GetAttribute(member, Prefix + name + "Attribute");

    internal static string? FirstString(AttributeData? attr) =>
        attr is { ConstructorArguments.Length: > 0 } && attr.ConstructorArguments[0].Value is string name
            && !string.IsNullOrWhiteSpace(name) ? name : null;

    private static object? NamedScalar(AttributeData? attribute, string key)
    {
        if (attribute is null) return null;
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == key && argument.Value.Kind != TypedConstantKind.Array) return argument.Value.Value;
        return null;
    }

    internal static string? NamedString(AttributeData? attribute, string key) =>
        NamedScalar(attribute, key) as string;

    internal static IEnumerable<string> Aliases(AttributeData? attr)
    {
        if (attr is null) yield break;
        foreach (var kv in attr.NamedArguments)
            if (kv.Key == "Aliases" && !kv.Value.IsNull && kv.Value.Kind == TypedConstantKind.Array)
                foreach (var item in kv.Value.Values)
                    if (item.Value is string text && !string.IsNullOrWhiteSpace(text)) yield return text;
    }

    // 空白名称和说明使用默认值。允许显式清空的插入文本使用 NamedString。
    internal static string? NamedText(AttributeData? attribute, string key)
    {
        var text = NamedString(attribute, key);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    internal static bool? NamedBool(AttributeData? attribute, string key) =>
        NamedScalar(attribute, key) as bool?;

    internal static bool NamedBool(AttributeData? attribute, string key, bool fallback) =>
        NamedBool(attribute, key) ?? fallback;

    internal static int NamedInt(AttributeData? attribute, string key, int fallback = 0) =>
        NamedScalar(attribute, key) is int value ? value : fallback;

    internal static string FieldName(IPropertySymbol property) =>
        FirstString(FindAttribute(property, "Name")) ?? ToSnakeCase(property.Name);

    internal static string ConfigKind(INamedTypeSymbol type, AttributeData attribute) =>
        FirstString(attribute) ?? DeriveConfigKind(type.Name);

    internal static (string Canonical, string Directive) HookNames(INamedTypeSymbol type, AttributeData attribute)
    {
        var canonical = NamedText(attribute, "CanonicalName") ?? DeriveHookCanonicalName(type.Name);
        return (canonical, FirstString(attribute) ?? ToSnakeCase(canonical).ToUpperInvariant());
    }

    // 签名、冲突诊断和注册表必须看到同一个导出名，空白覆盖值沿用默认名。
    internal static (string Function, string? Directive, bool RegisterGlobal) CommandExport(
        IMethodSymbol method, AttributeData? command)
    {
        var function = NamedText(command, "FunctionName") ?? FirstString(FindAttribute(method, "Name"))
            ?? ToEraMethodName(method.Name);
        var directive = NamedBool(command, "ExposeDirective", true)
            ? FirstString(command) ?? function.ToUpperInvariant()
            : null;
        return (function, directive, NamedBool(command, "RegisterGlobal", true));
    }
}
