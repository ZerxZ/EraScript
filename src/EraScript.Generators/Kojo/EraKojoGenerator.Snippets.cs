using System.Text;
using static EraScript.Generators.MethodAnalyzer;

namespace EraScript.Generators;

public sealed partial class EraKojoGenerator
{
    private static string BuildDefaultHookParamSnippet(string directiveKey, HookPropKind kind) =>
        kind switch
        {
            HookPropKind.Bool or HookPropKind.NullableBool => $"{directiveKey}: ${{1|true,false|}}",
            HookPropKind.Int or HookPropKind.NullableInt or HookPropKind.Long or HookPropKind.NullableLong =>
                directiveKey == "PRIORITY" ? "PRIORITY: ${1:200}" : $"{directiveKey}: ${{1:0}}",
            HookPropKind.Double or HookPropKind.NullableDouble => $"{directiveKey}: ${{1:1.0}}",
            HookPropKind.String => $"{directiveKey}: \"${{1:value}}\"",
            HookPropKind.StringArray => $"{directiveKey}: [\"${{1:value}}\"]",
            _ => $"{directiveKey}: ${{1:value}}",
        };

    private static string BuildDefaultHookKojoSnippet(string directiveName, List<HookParamModel> parameters)
    {
        var pos = parameters.Where(p => p.PositionalIndex >= 0).OrderBy(p => p.PositionalIndex).ToList();
        if (pos.Count > 0)
        {
            var posParts = pos.Select((p, idx) =>
                p.PropKind == HookPropKind.String ? $"\"${{{idx + 1}:{p.CanonicalKey}}}\"" : $"${{{idx + 1}:{p.CanonicalKey}}}");
            return $"{directiveName}({string.Join(", ", posParts)})";
        }

        var named = parameters.Take(2).ToList();
        if (named.Count > 0)
        {
            var namedParts = named.Select((p, idx) =>
                p.PropKind is HookPropKind.Bool or HookPropKind.NullableBool
                    ? $"{p.DirectiveKey}: ${{{idx + 1}:false}}"
                    : p.DirectiveKey == "PRIORITY"
                        ? $"{p.DirectiveKey}: ${{{idx + 1}:200}}"
                        : p.PropKind == HookPropKind.String
                            ? $"{p.DirectiveKey}: \"${{{idx + 1}:value}}\""
                            : $"{p.DirectiveKey}: ${{{idx + 1}:0}}");
            return $"{directiveName}({string.Join(", ", namedParts)})";
        }

        return directiveName;
    }

    private static string BuildDefaultHookScriptSnippet(string canonicalName, List<HookParamModel> parameters)
    {
        var pos = parameters.Where(p => p.PositionalIndex >= 0).OrderBy(p => p.PositionalIndex).ToList();
        if (pos.Count > 0)
        {
            var posParts = pos.Select((p, idx) =>
                p.PropKind == HookPropKind.String ? $"\"${{{idx + 1}:{p.CanonicalKey}}}\"" : $"${{{idx + 1}:{p.CanonicalKey}}}");
            return $"@{canonicalName}({string.Join(", ", posParts)})";
        }

        var named = parameters.Take(2).ToList();
        if (named.Count > 0)
        {
            var namedParts = named.Select((p, idx) =>
                p.PropKind is HookPropKind.Bool or HookPropKind.NullableBool
                    ? $"{p.CanonicalKey}: ${{{idx + 1}:false}}"
                    : p.CanonicalKey == "priority"
                        ? $"{p.CanonicalKey}: ${{{idx + 1}:100}}"
                        : p.PropKind == HookPropKind.String
                            ? $"{p.CanonicalKey}: \"${{{idx + 1}:value}}\""
                            : $"{p.CanonicalKey}: ${{{idx + 1}:0}}");
            return $"@{canonicalName}({string.Join(", ", namedParts)})";
        }

        return $"@{canonicalName}";
    }

    private static string BuildDefaultCommandSnippet(string directiveName, List<ParamModel> parameters, bool literal)
    {
        var visible = parameters.Where(p => !p.IsCancellationToken).ToList();
        if (visible.Count == 0) return directiveName;
        var required = visible.Where(p => !p.HasDefault && !p.IsParams).ToList();
        if (required.Count == 0) required.Add(visible[0]);

        // 正文和名称按原样传入。额外的引号、逗号会成为台词或资源 ID 的一部分。
        var parts = required.Select((p, index) =>
        {
            string placeholder = $"${{{index + 1}:{p.Name}}}";
            return !literal && p.UnderlyingType == "string" ? $"\"{placeholder}\"" : placeholder;
        });
        return directiveName + " " + string.Join(literal ? " " : ", ", parts);
    }
}
