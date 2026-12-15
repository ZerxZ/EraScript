using System.Text.Json;
using System.Text.Json.Serialization;
using EraScript.Semantics;

namespace EraScript.Config;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    IncludeFields = true, IgnoreReadOnlyProperties = true,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    Converters = [typeof(ConfigValueTypeConverter), typeof(ConfigSignatureConverter)])]
[JsonSerializable(typeof(EraConfigSchema.Document))]
[JsonSerializable(typeof(ConfigSignatureConverter.Signature))]
internal sealed partial class ConfigSchemaJson : JsonSerializerContext;

// 配置参数的类型由生成器限定。数组字段的值类型是元素，动词另有可变参数标记。
internal sealed class ConfigValueTypeConverter : JsonConverter<EraType>
{
    public override EraType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } name)
            throw new JsonException("配置类型应为字符串。");
        const string prefix = "Map<string, ";
        return name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith('>')
            ? new MapType(EraType.String, Scalar(name[prefix.Length..^1])) : Scalar(name);
    }

    private static EraType Scalar(string name) => name switch
    {
        "int" => EraType.Int, "float" => EraType.Float, "bool" => EraType.Bool, "string" => EraType.String,
        "any" => EraType.Any, "void" => EraType.Void,
        _ => throw new JsonException("未知的配置类型。")
    };

    public override void Write(Utf8JsonWriter writer, EraType value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

internal sealed class ConfigSignatureConverter : JsonConverter<FunctionType>
{
    internal sealed record Parameter(string Name, EraType Type, bool Optional);
    internal sealed record Signature(Parameter[] Parameters, EraType? Variadic);

    public override FunctionType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var signature = JsonSerializer.Deserialize(ref reader, ConfigSchemaJson.Default.Signature);
        if (signature is null || signature.Parameters.Any(p => p is null))
            throw new JsonException("无效的配置动词签名。");
        return new(signature.Parameters.Select(p => (p.Name, p.Type, p.Optional)).ToArray(),
            EraType.Void, VariadicElementType: signature.Variadic);
    }

    public override void Write(Utf8JsonWriter writer, FunctionType value, JsonSerializerOptions options)
    {
        var parameters = value.Parameters.Select(p => new Parameter(p.Name, p.Type, p.Optional)).ToArray();
        JsonSerializer.Serialize(writer, new Signature(parameters, value.VariadicElementType), ConfigSchemaJson.Default.Signature);
    }
}
