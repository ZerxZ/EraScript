using EraScript.Parsing;

namespace EraScript.Config;

/// <summary>所有配置块共用的结构动词，独立于实体的 tags 数据字段。</summary>
internal static class ConfigTagVerbs
{
    internal static readonly EraConfigVerbDescriptor File = new("set_file_tags", ContentTagSyntax.Signature, "文件内容标签",
        "写在文件最前面，标签必须全部开启，才会加载这份配置。", "set_file_tags(\"${1:日常}\")");

    internal static readonly EraConfigVerbDescriptor Entity = new("set_event_tags", ContentTagSyntax.Signature, "配置块内容标签",
        "每个实体块中最多声明一次。关闭任一标签时会跳过此配置或 Mod。", "set_event_tags(\"${1:日常}\")");
}
