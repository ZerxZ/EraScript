using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EraScript.Config;

/// <summary>从已注册的配置描述符导出作者手册和工具目录，无需加载或扫描宿主程序集。</summary>
public static class EraConfigDocumentation
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ToMarkdown(IEnumerable<EraConfigKindDescriptor> descriptors)
    {
        var output = new StringBuilder("# EraScript 配置参考\n\n")
            .Append("由 `ers schema` 从配置描述符生成。`...` 表示可传多个值，`?` 标记可选参数。\n")
            .Append($"\n`{Signature(ConfigTagVerbs.File)}` {ConfigTagVerbs.File.Documentation}\n");
        foreach (var block in descriptors.OrderBy(d => d.Kind, StringComparer.Ordinal))
        {
            output.Append("\n## `").Append(block.Kind).Append("`\n\n").Append(block.Description).Append("\n\n");
            if (block.Aliases.Count > 0) output.Append("别名 ").AppendJoin("、", block.Aliases).Append("。");
            if (block.RegistryName != null) output.Append("注册表 `").Append(block.RegistryName).Append("`。");
            output.Append(block.KeyOptional ? "键可省略。" : "键必填。")
                .Append(block.AllowExtends ? "支持继承。" : "禁止继承。").Append("\n\n");
            output.Append("| 字段 | 类型 | 别名 | 说明 | 约束 |\n|---|---|---|---|---|\n");
            foreach (var field in Fields(block))
            {
                string aliases = string.Join("、", Aliases(block, field));
                output.Append($"| `{Cell(field.Name)}` | `{Cell(TypeName(field))}` | {Cell(aliases)} | ")
                    .Append($"{Cell(field.Description)} | {Cell(EraConfigVerbs.Describe(field))} |\n");
            }
            output.Append("\n| 动词 | 说明 |\n|---|---|\n");
            foreach (var verb in Verbs(block))
                output.Append($"| `{Cell(Signature(verb))}` | {Cell(verb.Documentation)} |\n");
        }
        return output.ToString();
    }

    public static string ToJson(IEnumerable<EraConfigKindDescriptor> descriptors)
    {
        var blocks = new JsonArray();
        foreach (var block in descriptors.OrderBy(d => d.Kind, StringComparer.Ordinal))
        {
            var fields = new JsonArray();
            foreach (var f in Fields(block))
                fields.Add(new JsonObject
                {
                    ["name"] = f.Name, ["type"] = TypeName(f), ["aliases"] = Strings(Aliases(block, f)),
                    ["description"] = f.Description, ["localized"] = f.Localized, ["symbolic"] = f.IsSymbolic,
                    ["isArray"] = f.IsArray, ["isMap"] = f.IsMap, ["required"] = f.Required,
                    ["range"] = Bounds(f.Range), ["elementRange"] = Bounds(f.ElementRange),
                    ["length"] = f.Length is { } length ? Bounds((length.Min, length.Max)) : null,
                    ["allowedValues"] = Strings(f.AllowedValues), ["ignoreCase"] = f.IgnoreCase,
                    ["keyReference"] = Reference(f.KeyReference), ["valueReference"] = Reference(f.ValueReference)
                });
            var verbs = new JsonArray();
            foreach (var verb in Verbs(block)) verbs.Add(VerbJson(verb));
            blocks.Add(new JsonObject
            {
                ["kind"] = block.Kind, ["aliases"] = Strings(block.Aliases), ["registryName"] = block.RegistryName,
                ["keyOptional"] = block.KeyOptional, ["allowExtends"] = block.AllowExtends,
                ["description"] = block.Description, ["fields"] = fields, ["verbs"] = verbs,
                ["fileVerbs"] = new JsonArray(VerbJson(ConfigTagVerbs.File))
            });
        }
        return blocks.ToJsonString(Options);
    }

    private static IEnumerable<EraConfigVerbDescriptor> Verbs(EraConfigKindDescriptor block) =>
        block.Verbs.Prepend(ConfigTagVerbs.Entity).DistinctBy(v => v.Name).OrderBy(v => v.Name, StringComparer.Ordinal);

    private static JsonObject VerbJson(EraConfigVerbDescriptor verb) => new()
    {
        ["name"] = verb.Name, ["signature"] = Signature(verb),
        ["documentation"] = verb.Documentation, ["snippet"] = verb.Snippet
    };

    private static IEnumerable<EraConfigFieldDescriptor> Fields(EraConfigKindDescriptor block) =>
        block.Fields.Where(pair => pair.Key == pair.Value.Name).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value);

    private static IEnumerable<string> Aliases(EraConfigKindDescriptor block, EraConfigFieldDescriptor field) =>
        block.Fields.Where(pair => pair.Value.Name == field.Name && pair.Key != field.Name)
            .Select(pair => pair.Key).Order(StringComparer.Ordinal);

    private static string TypeName(EraConfigFieldDescriptor field) =>
        field.IsMap ? $"Map<string, {field.MapValueType ?? Semantics.EraType.Any}>" + (field.IsArray ? " / string[]" : "") :
        field.IsArray ? $"{field.ValueType}[]" : field.ValueType.ToString()!;

    private static string Signature(EraConfigVerbDescriptor verb) =>
        verb.Name + "(" + string.Join(", ", verb.Signature.Parameters.Select((p, index) =>
        {
            string rest = verb.Signature.IsVariadic && index == verb.Signature.Parameters.Count - 1 ? "..." : "";
            return $"{rest}{p.Name}{(p.Optional ? "?" : "")}: {p.Type}";
        })) + ")";

    private static string Cell(string text) => text.Replace("|", "\\|").ReplaceLineEndings("<br>");
    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)v).ToArray());
    private static JsonObject? Bounds((long Min, long Max)? range) =>
        range is { } r ? new JsonObject { ["min"] = r.Min, ["max"] = r.Max } : null;
    private static JsonObject? Reference(EraConfigReference? target) =>
        target == null ? null : new JsonObject { ["kind"] = target.Kind, ["allowEmptyCatalog"] = target.AllowEmptyCatalog };
}
