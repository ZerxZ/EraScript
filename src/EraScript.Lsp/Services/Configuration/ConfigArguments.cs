using System.Text.RegularExpressions;
using EraScript.Config;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>配置实参的值提示，包含工作区实体和内置字段的取值约定。</summary>
internal sealed class ConfigArguments(EraLspWorkspace workspace)
{
    internal List<LspCompletionItem>? Complete(AnalyzedDocument doc, string? kind, string prefix)
    {
        if (CallContext.Find(prefix) is not { } call) return null;
        if (call is { Name: "defaults", Argument: 0 }) return DefaultKinds(doc);
        if (call is { Name: "extends" or "inherit", Argument: 0 })
        {
            if (kind is null || doc.Catalog.ConfigDesugarCatalog.TryGetDescriptor(kind, out var schema) && !schema.AllowExtends)
                return [];
            return Entities(workspace.Entities.OfKind(kind).Values);
        }

        var schemas = doc.Catalog.ConfigDesugarCatalog;
        if (!schemas.TryGetDescriptor(kind, out var block))
        {
            if (kind != null) return null;
            // 未指定类型的默认值只能采纳无歧义的提示。
            var candidates = schemas.Descriptors.Values.Where(d => d.Verbs.Any(v => v.Name == call.Name)).Take(2).ToArray();
            if (candidates.Length == 1) block = candidates[0];
        }
        if (block != null)
        {
            if (!block.Verbs.Any(v => v.Name == call.Name)) return null;
            if (EraConfigVerbs.Field(block, call.Name, call.Argument) is { } field &&
                CompleteField(doc, block, field, call) is { } options) return options;
            if (!block.IsBuiltIn) return null;
        }

        return (call.Name, call.Argument) switch
        {
            ("add_talents" or "set_talents" or "remove_talents", _) or ("set_talent", 0) => TalentKeys(doc),
            ("set_talent", 1) => TalentValues(doc, prefix),
            ("set_schedule_slot", 0) => Slots(asProperty: false),
            ("set_category", 0) => Categories(kind),
            ("set_kojo_style", 0) => Styles(),
            ("set_expressions" or "add_expressions", _) => Expressions(doc),
            ("set_color", 0) when prefix.Contains('"') => Colors(),
            ("set_tags" or "add_tags", _) => Tags(),
            ("set_schedule", 0) when prefix.Contains('{') => Slots(asProperty: true),
            _ => null,
        };
    }

    private static List<LspCompletionItem> Entities(IEnumerable<ErcEntityInfo> entities) =>
        entities.Select(e => new LspCompletionItem(e.Key, LspCompletionItemKind.Value,
            e.DisplayName ?? e.Key, MakeDoc(FormatErcEntityDoc(e)))).ToList();

    private static readonly (string Key, string Label, string Example)[] ScheduleSlots =
    [
        ("morning", "早间时段", "counter"),
        ("afternoon", "午后时段", "counter"),
        ("evening", "夜间时段", "terrace"),
        ("night", "深夜时段", "terrace"),
    ];

    private static List<LspCompletionItem> Slots(bool asProperty) =>
        ScheduleSlots.Select(s => asProperty
            ? new LspCompletionItem(s.Key, LspCompletionItemKind.Property, s.Label,
                InsertText: $"{s.Key}: ${{1:{s.Example}}}", InsertTextFormat: LspInsertTextFormat.Snippet)
            : new LspCompletionItem(s.Key, LspCompletionItemKind.EnumMember, s.Label)).ToList();

    private List<LspCompletionItem>? CompleteField(AnalyzedDocument doc, EraConfigKindDescriptor block,
        EraConfigFieldDescriptor field, CallContext call)
    {
        bool mapVerb = block.MapEntryVerbs.TryGetValue(call.Name, out var map);
        bool inObject = field.IsMap && !mapVerb && call.CurrentArgument.StartsWith('{');
        bool key = false;
        if (field.IsMap)
        {
            if (mapVerb) key = call.Argument == 0;
            else if (inObject)
            {
                string argument = call.CurrentArgument;
                var entry = argument[(argument.LastIndexOf(',') + 1)..];
                key = !entry.Contains(':') && !entry.Contains('=');
            }
            else if (call.Name.StartsWith("remove_", StringComparison.Ordinal) || field.IsArray) key = true;
            else return null;
        }

        bool symbolic = key || (map != null ? map.SymbolicValue :
            block.CompositeVerbs.TryGetValue(call.Name, out var composite) ? composite.SymbolicArgs :
            field.IsSymbolic && (!inObject || field.RecurseSymbolicObject));
        string Insert(string value)
        {
            if (symbolic && !call.InString && Regex.IsMatch(value, @"^[\p{L}_][\p{L}\p{Nd}_]*$")) return value;
            string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
            return call.InString ? escaped : $"\"{escaped}\"";
        }

        if ((key ? field.KeyReference : field.ValueReference) is { } reference)
        {
            var entries = workspace.Entities.OfKind(ConfigScope.CanonicalKind(doc.Catalog, reference.Kind)).Values;
            if (key && inObject && !call.InString)
                return entries.Select(e => new LspCompletionItem(e.Key, LspCompletionItemKind.Property,
                    e.DisplayName ?? e.Key, MakeDoc(FormatErcEntityDoc(e)), $"{Insert(e.Key)}: ${{1:value}}",
                    LspInsertTextFormat.Snippet)).ToList();
            return entries.Select(e => new LspCompletionItem(e.Key, LspCompletionItemKind.Value,
                e.DisplayName ?? e.Key, MakeDoc(FormatErcEntityDoc(e)), InsertText: Insert(e.Key))).ToList();
        }

        if (key || field.AllowedValues.Count == 0) return null;
        return field.AllowedValues.Select(value => new LspCompletionItem(value,
            LspCompletionItemKind.EnumMember, field.Description, InsertText: Insert(value))).ToList();
    }

    private static List<LspCompletionItem> DefaultKinds(AnalyzedDocument doc)
    {
        var defaultKinds = new List<LspCompletionItem>();
        var seenKinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in doc.Catalog.ConfigDesugarCatalog.Descriptors.Values)
        {
            if (d.KeyOptional || d.Kind == "mod" || !seenKinds.Add(d.Kind)) continue;
            defaultKinds.Add(new LspCompletionItem(d.Kind, LspCompletionItemKind.Keyword, d.Description));
        }

        foreach (string customKind in doc.Catalog.ConfigDesugarCatalog.ExtraKinds)
        {
            if (customKind == "mod" || !seenKinds.Add(customKind)) continue;
            defaultKinds.Add(new LspCompletionItem(customKind, LspCompletionItemKind.Keyword, $"宿主扩展配置块 '{customKind}' 默认属性"));
        }

        return defaultKinds;
    }

    private List<LspCompletionItem> TalentKeys(AnalyzedDocument doc)
    {
        var items = new List<LspCompletionItem>();
        foreach (var (key, info) in workspace.Talents)
        {
            items.Add(new LspCompletionItem(
                key,
                LspCompletionItemKind.Value,
                info.DisplayName ?? key,
                MakeDoc(FormatErcEntityDoc(info)),
                SortText: "0_" + key));
        }

        foreach (string key in doc.Catalog.TalentKeys)
        {
            if (workspace.Talents.ContainsKey(key)) continue;
            items.Add(new LspCompletionItem(key, LspCompletionItemKind.Value, "内置素質", SortText: "1_" + key));
        }

        return items;
    }

    private static List<LspCompletionItem>? TalentValues(AnalyzedDocument doc, string prefix)
    {
        var match = Regex.Match(prefix, @"\bset_talent\s*\(\s*(?:""(?<key>[^""]+)""|(?<key>[\p{L}_][\p{L}\p{Nd}_]*))\s*,");
        if (!match.Success) return null;
        string key = match.Groups["key"].Value;
        if (!doc.Catalog.TryGetTalentDefinition(key, out var definition)) return null;

        if (definition.Kind == EraTalentKind.Bool)
        {
            return
            [
                new("true", LspCompletionItemKind.Value, $"启用布尔素質 {key}"),
                new("false", LspCompletionItemKind.Value, $"关闭布尔素質 {key}"),
            ];
        }

        if (definition.Kind == EraTalentKind.Enum && definition.AllowedValues is { Count: > 0 } values)
            return values.Select(value => new LspCompletionItem(value, LspCompletionItemKind.EnumMember,
                definition.Labels?.GetValueOrDefault(value) is { } label ? $"{key}: {label}" : $"{key} 枚举值")).ToList();

        if (definition.Kind != EraTalentKind.Graded || definition.Min is not { } min || definition.Max is not { } max)
            return null;

        var items = new List<LspCompletionItem>();
        for (long value = min; value <= max && items.Count < 32; value++)
        {
            string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string grade = definition.Labels?.GetValueOrDefault(text) is { } label ? $"挡位 {label}" : "分级值";
            items.Add(new(text, LspCompletionItemKind.Value, $"{key} {grade}（区间 {min}..{max}）", SortText: $"{items.Count:D2}"));
        }

        return items;
    }

    private List<LspCompletionItem> Categories(string? activeKind)
    {
        var presets = activeKind == "item"
            ? new (string Val, string Detail)[]
            {
                ("consumable", "消耗品"),
                ("ingredient", "原料/素材"),
                ("equipment", "装备"),
                ("gift", "礼物"),
                ("key_item", "关键剧情道具"),
                ("book", "书籍/秘籍"),
            }
            : new (string Val, string Detail)[]
            {
                ("personality", "性格与气质"),
                ("skill", "技能与特长"),
                ("faction", "阵营与属性"),
                ("physical", "体质与外貌"),
                ("status", "状态与经历"),
                ("background", "背景与出身"),
            };
        return MergeStringPresetsWithWorkspaceValues(
            presets,
            activeKind == "item" ? workspace.Items.Values : workspace.Talents.Values,
            "category");
    }

    private List<LspCompletionItem> Styles()
    {
        var presets = new (string Val, string Detail)[]
        {
            ("cheerful", "元气开朗"),
            ("cool", "冷静毒舌"),
            ("gentle", "温柔体贴"),
            ("shy", "害羞内向"),
            ("energetic", "活泼元气"),
            ("polite", "礼貌端庄"),
            ("mysterious", "神秘莫测"),
            ("tsundere", "口嫌体正直"),
        };
        return MergeStringPresetsWithWorkspaceValues(presets, workspace.Characters.Values, "kojo_style");
    }

    private static List<LspCompletionItem> Expressions(AnalyzedDocument doc)
    {
        return doc.Catalog.DefaultExpressions
            .OrderBy(e => e, StringComparer.Ordinal)
            .Select(e => new LspCompletionItem(e, LspCompletionItemKind.EnumMember, "已注册角色立绘表情"))
            .ToList();
    }

    private static List<LspCompletionItem> Colors()
    {
        return
        [
            new LspCompletionItem("#60a5fa", LspCompletionItemKind.Value, "天空蓝"),
            new LspCompletionItem("#f59e0b", LspCompletionItemKind.Value, "琥珀金"),
            new LspCompletionItem("#f472b6", LspCompletionItemKind.Value, "樱花粉"),
            new LspCompletionItem("#34d399", LspCompletionItemKind.Value, "翡翠绿"),
            new LspCompletionItem("#a78bfa", LspCompletionItemKind.Value, "星尘紫"),
            new LspCompletionItem("#fb7185", LspCompletionItemKind.Value, "珊瑚红"),
            new LspCompletionItem("#38bdf8", LspCompletionItemKind.Value, "晴空青"),
            new LspCompletionItem("#fbbf24", LspCompletionItemKind.Value, "暖阳黄"),
        ];
    }

    private static List<LspCompletionItem> Tags()
    {
        return
        [
            new LspCompletionItem("indoor", LspCompletionItemKind.Value, "室内场景"),
            new LspCompletionItem("outdoor", LspCompletionItemKind.Value, "室外场景"),
            new LspCompletionItem("public", LspCompletionItemKind.Value, "公共区域"),
            new LspCompletionItem("private", LspCompletionItemKind.Value, "私密区域"),
            new LspCompletionItem("shop", LspCompletionItemKind.Value, "商店/交易点"),
            new LspCompletionItem("rest", LspCompletionItemKind.Value, "休息点"),
            new LspCompletionItem("event", LspCompletionItemKind.Value, "剧情触发点"),
        ];
    }

    private static List<LspCompletionItem> MergeStringPresetsWithWorkspaceValues(
        (string Val, string Detail)[] presets,
        IEnumerable<ErcEntityInfo> entities,
        string metadataKey)
    {
        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (val, detail) in presets)
        {
            if (seen.Add(val))
            {
                items.Add(new LspCompletionItem(val, LspCompletionItemKind.EnumMember, detail, SortText: "0_" + val));
            }
        }

        foreach (var e in entities)
        {
            if (e.Metadata.TryGetValue(metadataKey, out var used) && !string.IsNullOrWhiteSpace(used) && seen.Add(used))
            {
                items.Add(new LspCompletionItem(used, LspCompletionItemKind.Value, $"工作区已有值（来自 {Path.GetFileName(e.FilePath)}）", SortText: "1_" + used));
            }
        }

        return items;
    }
}
