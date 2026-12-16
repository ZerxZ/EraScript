using System.Text;

namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    private static string BuildTopLevelBlockSnippet(ConfigTargetModel model)
    {
        bool hasName = model.Fields.Any(f => f.FieldKey == "name");
        if (hasName)
        {
            return $"{model.Kind}(\"${{1:{model.Kind}_key}}\")\n    set_name(\"${{2:名称}}\")\n    $0";
        }

        return $"{model.Kind}(\"${{1:{model.Kind}_key}}\")\n    $0";
    }

    private static string BuildListSnippet(string verb, string type, bool symbolic) => type switch
    {
        EraInt => $"{verb}(${{1:0}})",
        EraFloat => $"{verb}(${{1:0.0}})",
        EraBool => $"{verb}(${{1:false}})",
        _ => symbolic ? $"{verb}(${{1:item}})" : $"{verb}(\"${{1:item}}\")",
    };

    private static string BuildDefaultSetSnippet(string fieldKey, string eraType, bool isArray, bool isMap, bool isSymbolic, string? choices)
    {
        string verb = "set_" + fieldKey;
        if (isMap && !isArray)
            return $"{verb}({{ ${{1:key}}: ${{2:value}} }})";
        if (choices != null)
            return isSymbolic ? $"{verb}(${{1|{choices}|}})" : $"{verb}(\"${{1|{choices}|}}\")";
        if (isArray || eraType is EraInt or EraFloat or EraBool)
            return BuildListSnippet(verb, eraType, isSymbolic);
        if (eraType == EraString)
            return isSymbolic ? $"{verb}(${{1:{fieldKey}}})" : $"{verb}(\"${{1:{fieldKey}}}\")";
        return $"{verb}(${{1:value}})";
    }

    private static string BuildCompositeSnippet(string verbName, string[] targetFields)
    {
        var parts = new string[targetFields.Length];
        for (int i = 0; i < targetFields.Length; i++)
        {
            parts[i] = $"${{{i + 1}:{targetFields[i]}}}";
        }

        return $"{verbName}({string.Join(", ", parts)})";
    }
}
