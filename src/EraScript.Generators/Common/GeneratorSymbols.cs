using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace EraScript.Generators;

internal static class GeneratorSymbols
{
    internal static bool HasAttribute(ISymbol symbol, string fullAttrName) =>
        GetAttribute(symbol, fullAttrName) is not null;

    internal static AttributeData? GetAttribute(ISymbol symbol, string fullAttrName)
    {
        foreach (var a in symbol.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullAttrName) return a;
        }

        return null;
    }

    internal static string? ExtractXmlSummary(ISymbol symbol)
    {
        string? xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml!);
            var summary = doc.Descendants("summary").FirstOrDefault();
            if (summary is null) return null;
            string text = string.Join(" ", summary.Value
                .Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                .Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    internal static string DeriveConfigKind(string typeName)
    {
        string name = typeName;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
        {
            name = name.Substring(3);
        }

        string[] suffixes = { "ConfigSchema", "Config", "Schema", "Manifest" };
        foreach (string suffix in suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
            {
                name = name.Substring(0, name.Length - suffix.Length);
                break;
            }
        }

        return ToSnakeCase(name);
    }

    internal static string DeriveHookCanonicalName(string className)
    {
        string name = className;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
        {
            name = name.Substring(3);
        }

        if (name.EndsWith("Hook", StringComparison.Ordinal) && name.Length > 4)
        {
            name = name.Substring(0, name.Length - 4);
        }

        return name;
    }

    internal static string DeriveDefaultExportName(string className, bool module)
    {
        string name = className;
        if (module)
        {
            if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
            {
                name = name.Substring(3);
            }

            if (name.EndsWith("Module", StringComparison.Ordinal) && name.Length > 6)
            {
                name = name.Substring(0, name.Length - 6);
            }
        }

        return name;
    }

    internal const string Prefix = "EraScript.Attributes.Era";
    internal static AttributeData? FindAttribute(ISymbol member, string name) =>
        GetAttribute(member, Prefix + name + "Attribute");

    internal static string? FirstString(AttributeData? attr) =>
        attr is { ConstructorArguments.Length: > 0 } && attr.ConstructorArguments[0].Value is string name
            && !string.IsNullOrWhiteSpace(name) ? name : null;

    internal static string? NamedString(AttributeData? attr, string key) =>
        attr?.NamedArguments.FirstOrDefault(k => k.Key == key).Value.Value as string;

    internal static IEnumerable<string> Aliases(AttributeData? attr)
    {
        if (attr is null) yield break;
        foreach (var kv in attr.NamedArguments)
            if (kv.Key == "Aliases" && !kv.Value.IsNull)
                foreach (var item in kv.Value.Values)
                    if (item.Value is string text && !string.IsNullOrWhiteSpace(text)) yield return text;
    }

    internal static bool IsPartial(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax t
            && t.Modifiers.Any(SyntaxKind.PartialKeyword));

    internal static IMethodSymbol? SerializationConstructor(INamedTypeSymbol type)
    {
        var properties = type.GetMembers().OfType<IPropertySymbol>().Where(p =>
            !p.IsIndexer && !p.IsStatic && p.GetMethod?.DeclaredAccessibility == Accessibility.Public &&
            FindAttribute(p, "Ignore") is null).ToArray();
        return type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public &&
                c.Parameters.All(p => p.RefKind == RefKind.None && (p.HasExplicitDefaultValue || properties.Any(m =>
                    string.Equals(m.Name, p.Name, StringComparison.OrdinalIgnoreCase) && SymbolEqualityComparer.Default.Equals(p.Type, m.Type)))))
            .OrderByDescending(c => c.Parameters.Count(p => properties.Any(m => m.SetMethod is null &&
                string.Equals(m.Name, p.Name, StringComparison.OrdinalIgnoreCase))))
            .ThenBy(c => c.Parameters.Length)
            .FirstOrDefault();
    }

    internal static string ToEraMethodName(string csMethodName)
    {
        string name = csMethodName;
        if (name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5)
        {
            name = name.Substring(0, name.Length - 5);
        }

        return ToSnakeCase(name);
    }

    internal static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        var sb = new StringBuilder(input.Length + 4);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    char prev = input[i - 1];
                    bool nextIsLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                    {
                        sb.Append('_');
                    }
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

}
