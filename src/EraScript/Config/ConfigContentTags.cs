using EraScript.Ast;

namespace EraScript.Config;

/// <summary>沿 defaults 和 extends 传播内容限制，避免派生实体把已过滤的内容重新注册进游戏。</summary>
internal static class ConfigContentTags
{
    internal static ConfigDecl ApplyDefaults(ConfigDecl entity, IReadOnlyList<ConfigEntry> defaults)
    {
        var tags = defaults.Where(d => d.DefaultTags.Count != 0 &&
            (d.TargetKind == null || d.TargetKind.Equals(entity.Kind, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(d => d.DefaultTags);
        return Merge(entity, tags);
    }

    internal static EraScriptFile Apply(EraScriptFile file, IReadOnlyList<ConfigEntry> defaults,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<string>>? baseTags)
    {
        if (baseTags is not { Count: > 0 } && !defaults.Any(d => d.DefaultTags.Count > 0)) return file;
        var visible = new List<ConfigEntry>(defaults);
        var declarations = file.Declarations.ToArray();
        var inventory = new HashSet<string>(file.EventTags, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < declarations.Length; i++)
        {
            if (declarations[i] is DefaultsDecl d) EraConfigValues.AppendDefaults(visible, d);
            if (declarations[i] is not ConfigDecl entity) continue;
            entity = ApplyDefaults(entity, visible);
            if (entity.Key != null && baseTags != null &&
                baseTags.TryGetValue((entity.Kind.ToLowerInvariant(), entity.Key), out var inherited))
                entity = Merge(entity, inherited);
            declarations[i] = entity;
            inventory.UnionWith(entity.EventTags);
        }
        return file with { Declarations = declarations, EventTags = inventory.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    private static ConfigDecl Merge(ConfigDecl entity, IEnumerable<string> tags)
    {
        var combined = entity.EventTags.Union(tags, StringComparer.OrdinalIgnoreCase).ToArray();
        return combined.Length == entity.EventTags.Count ? entity : entity with { EventTags = combined };
    }
}
