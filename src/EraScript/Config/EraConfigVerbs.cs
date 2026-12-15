namespace EraScript.Config;

/// <summary>从动词定位参数对应的字段。文档与编辑器共用此映射，包括字段别名和复合参数。</summary>
internal static class EraConfigVerbs
{
    internal static string? FieldOperation(string name)
    {
        if (name.Length <= 4) return null;
        if (name.StartsWith("set_", StringComparison.Ordinal)) return "set";
        if (name.StartsWith("add_", StringComparison.Ordinal)) return "add";
        if (name.Length > 7 && name.StartsWith("remove_", StringComparison.Ordinal)) return "remove";
        return null;
    }

    internal static EraConfigFieldDescriptor? Field(EraConfigKindDescriptor block, string verb, int argument)
    {
        if (block.CompositeVerbs.TryGetValue(verb, out var composite))
            return argument < composite.TargetFields.Count
                ? block.Fields.GetValueOrDefault(composite.TargetFields[argument]) : null;

        if (block.MapEntryVerbs.TryGetValue(verb, out var map))
            return argument < 2 ? block.Fields.GetValueOrDefault(map.TargetCollection[4..]) : null;

        if (FieldOperation(verb) is not { } operation) return null;
        var field = block.Fields.GetValueOrDefault(verb[(operation.Length + 1)..]);
        return argument == 0 || field?.IsArray == true ? field : null;
    }

    internal static EraConfigVerbDescriptor Document(EraConfigKindDescriptor block, EraConfigVerbDescriptor verb)
    {
        bool multi = block.CompositeVerbs.TryGetValue(verb.Name, out var composite);
        var notes = new List<string>();
        for (int i = 0; i < (composite?.TargetFields.Count ?? 1); i++)
        {
            if (Field(block, verb.Name, i) is not { } field) continue;
            string rules = Describe(field);
            if (rules.Length > 0) notes.Add(multi ? $"{field.Name} {rules}" : rules);
        }
        return notes.Count == 0 ? verb : verb with { Documentation = verb.Documentation + " " + string.Join(" ", notes) };
    }

    internal static string Describe(EraConfigFieldDescriptor field)
    {
        var parts = new List<string>();
        if (field.Required) parts.Add("必填");
        if (field.Range is { } range) parts.Add($"范围 [{range.Min}, {range.Max}]");
        if (field.Length is { } length) parts.Add($"长度 [{length.Min}, {length.Max}]");
        if (field.ElementRange is { } bounds) parts.Add($"元素范围 [{bounds.Min}, {bounds.Max}]");
        if (field.AllowedValues.Count > 0)
            parts.Add("允许 " + string.Join(" / ", field.AllowedValues) + (field.IgnoreCase ? "（忽略大小写）" : ""));
        if (field.KeyReference is { } key) parts.Add(Reference("映射键", key));
        if (field.ValueReference is { } value)
            parts.Add(Reference(field.IsMap ? "映射值" : field.IsArray ? "列表元素" : "字段值", value));
        return string.Join("。", parts);

        static string Reference(string part, EraConfigReference reference) =>
            $"{part}引用 {reference.Kind}" + (reference.AllowEmptyCatalog ? "（目标目录为空时跳过）" : "");
    }
}
