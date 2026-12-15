using System.Text.Encodings.Web;
using System.Text.Json;
using EraScript.Ast;
using static EraScript.Config.EraConfigAstReader;

namespace EraScript.Config;

/// <summary>将生成的配置目录交给独立编辑器。文件只含数据，不包含委托、程序集路径或可执行脚本。</summary>
public static class EraConfigSchema
{
    public const string FileName = "erascript.schema.json";
    private const int CurrentVersion = 1;
    internal sealed record Document(int Version, EraConfigKindDescriptor[] Blocks);

    private static readonly ConfigSchemaJson Json = new(new JsonSerializerOptions(ConfigSchemaJson.Default.Options)
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static string Export(IEnumerable<EraConfigKindDescriptor> descriptors)
    {
        var blocks = descriptors.Where(d => !d.IsBuiltIn && d.Kind != "mod")
            .OrderBy(d => d.Kind, StringComparer.Ordinal).ToArray();
        return JsonSerializer.Serialize(new Document(CurrentVersion, blocks), Json.Document);
    }

    public static IReadOnlyList<EraConfigKindDescriptor> Parse(string json)
    {
        var document = JsonSerializer.Deserialize(json, Json.Document);
        if (document is not { Version: CurrentVersion, Blocks: { } blocks })
            throw new JsonException("无法识别的配置目录版本。");

        var names = new HashSet<string>(EraBuiltInConfigs.AllKinds, StringComparer.Ordinal) { "mod" };
        foreach (var block in blocks)
        {
            if (block is null || block.IsBuiltIn || !ValidName(block.Kind) || !names.Add(block.Kind) ||
                block.Aliases.Any(a => !ValidName(a) || !names.Add(a)))
                throw new JsonException("配置目录包含无效、重复或保留的块名。");
            ValidateVerbs(block);
        }

        return blocks.Select(RestoreReaders).ToArray();
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) &&
        (name[0] == '_' || char.IsLetter(name[0])) && name.All(c => c == '_' || char.IsLetterOrDigit(c));

    private static void ValidateVerbs(EraConfigKindDescriptor block)
    {
        foreach (var verb in block.Verbs)
            if (verb is null || !ValidName(verb.Name) || verb.Signature.Parameters.Any(p => !ValidName(p.Name)))
                throw new JsonException($"配置块 {block.Kind} 中的动词签名无效。");

        foreach (var verb in block.CompositeVerbs.Values)
            if (verb is null || verb.TargetFields.Count == 0 ||
                verb.TargetFields.Any(f => f is null || !block.Fields.ContainsKey(f)))
                throw new JsonException($"配置块 {block.Kind} 中的复合动词缺少目标字段。");

        foreach (var verb in block.MapEntryVerbs.Values)
            if (verb is null || !verb.TargetCollection.StartsWith("add_", StringComparison.Ordinal) ||
                !block.Fields.ContainsKey(verb.TargetCollection[4..]))
                throw new JsonException($"配置块 {block.Kind} 中的映射动词缺少目标集合。");
    }

    private static EraConfigKindDescriptor RestoreReaders(EraConfigKindDescriptor block)
    {
        var fields = new Dictionary<string, EraConfigFieldDescriptor>(StringComparer.Ordinal);
        foreach (var (name, field) in block.Fields)
        {
            if (field is null || !ValidName(name) || !block.Fields.ContainsKey(field.Name))
                throw new JsonException("无效的配置字段或别名。");
            fields[name] = field with { AcceptsLiteral = Predicate(field.LiteralReader) };
        }
        return block with { Fields = fields };
    }

    // 只绑定编译器已有的静态读取器。宿主的任意自定义委托留在宿主进程里。
    private static Func<EraExpr, bool>? Predicate(string? reader) => reader switch
    {
        null => null,
        nameof(TryReadInt) => static x => TryReadInt(x, out _),
        nameof(TryReadLong) => static x => TryReadLong(x, out _),
        nameof(TryReadUShort) => static x => TryReadUShort(x, out _),
        nameof(TryReadUInt) => static x => TryReadUInt(x, out _),
        nameof(TryReadUlong) => static x => TryReadUlong(x, out _),
        nameof(TryReadSingle) => static x => TryReadSingle(x, out _),
        nameof(TryReadDouble) => static x => TryReadDouble(x, out _),
        nameof(TryReadBool) => static x => TryReadBool(x, out _),
        nameof(TryReadString) => static x => TryReadString(x, out _),
        _ => throw new JsonException("未知的配置字面量类型。")
    };
}
