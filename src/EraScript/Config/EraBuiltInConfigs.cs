using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Semantics;

namespace EraScript.Config;

/// <summary>
/// <c>.erc</c> 内置全局游戏元数据配置块（<c>game("...")</c> / <c>game()</c>）。
/// </summary>
[EraConfig(
    "game",
    RegistryName = "Game",
    BuiltIn = true,
    KeyOptional = true,
    AllowExtends = false,
    Description = "声明游戏全局配置块（名称、版本、初始资金等）。")]
public sealed partial class EraGameConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    [EraConfigField(Description = "设置游戏标题", Snippet = "set_name(\"${1:游戏标题}\")")]
    public string Name { get; set; } = "";

    [EraConfigField(Description = "设置游戏版本号", Snippet = "set_version(\"${1:0.1.0}\")")]
    public string Version { get; set; } = "0.1.0";

    [EraConfigField(Description = "设置兼容的最低存档版本", Snippet = "set_min_save_version(\"${1:0.1.0}\")")]
    public string? MinSaveVersion { get; set; }

    [EraConfigField(Description = "设置新游戏初始资金", Snippet = "set_starting_coins(${1:300})")]
    public int StartingCoins { get; set; }
}

/// <summary>
/// <c>.erc</c> 内置角色实体配置块（<c>chara("aria")</c>）。
/// </summary>
[EraConfig(
    "chara",
    RegistryName = "Charas",
    BuiltIn = true,
    Description = "声明角色实体配置块（推荐每角色一文件放在 data/chara/*.erc）。")]
public sealed partial class EraCharaConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置角色唯一数值 ID", Snippet = "set_id(${1:1001})")]
    public int Id { get; set; }

    [EraConfigField(Description = "设置角色全名", Snippet = "set_name(\"${1:名字}\")")]
    public string Name { get; set; } = "";

    [EraConfigField(Description = "设置角色日常称呼", Snippet = "set_call_name(\"${1:称呼}\")")]
    public string CallName { get; set; } = "";

    [EraConfigField(Description = "设置角色主题色（Hex）", Snippet = "set_color(\"${1:#60a5fa}\")")]
    public string Color { get; set; } = "#60a5fa";

    [EraConfigField(
        Symbolic = true,
        Description = "设置口上语气风格标签（免引号）",
        Snippet = "set_kojo_style(${1|cheerful,cool,gentle,shy,energetic,polite|})")]
    public string KojoStyle { get; set; } = "";

    [EraConfigField(Description = "设置角色人物简介", Snippet = "set_bio(\"${1:简介}\")")]
    public string Bio { get; set; } = "";

    [EraConfigField(
        IsArray = true,
        Symbolic = true,
        RecurseSymbolicObject = true,
        AllowRemoveVerb = true,
        Description = "覆写角色布尔素質列表（免引号）",
        Snippet = "set_talents(${1:barista_ace})")]
    [EraConfigMapVerb(
        "set_talent",
        KeyParam = "key",
        ValueParam = "value",
        OptionalBoolDefault = true,
        SymbolicValue = true,
        Description = "设置分级或枚举素質值（免引号）",
        Snippet = "set_talent(${1:bravery}, ${2:1})")]
    public Dictionary<string, object?> Talents { get; set; } = new(StringComparer.Ordinal);

    [EraConfigField(
        Symbolic = true,
        AllowRemoveVerb = true,
        Description = "覆写角色允许的表情白名单（免引号）",
        Snippet = "set_expressions(${1:normal}, ${2:smile})")]
    public List<string> Expressions { get; set; } = [];

    [EraConfigField(Description = "设置角色初始技能等级表", Snippet = "set_skills({ ${1:cooking}: ${2:1} })")]
    [EraConfigMapVerb(
        "set_skill",
        KeyParam = "skill_key",
        ValueParam = "level",
        Description = "设置单个技能初始等级",
        Snippet = "set_skill(${1:cooking}, ${2:1})")]
    public Dictionary<string, int> Skills { get; set; } = new(StringComparer.Ordinal);

    [EraConfigField(Description = "设置与其他角色的关系相性表", Snippet = "set_relations({ ${1:aria}: ${2:100} })")]
    [EraConfigMapVerb(
        "set_relation",
        KeyParam = "chara_key",
        ValueParam = "affinity",
        Description = "设置与单个角色的关系相性",
        Snippet = "set_relation(${1:aria}, ${2:100})")]
    [EraReference("chara", MapKey = true, AllowEmptyCatalog = true)]
    public Dictionary<string, int> Relations { get; set; } = new(StringComparer.Ordinal);

    [EraConfigField(Description = "设置初始好感度", Snippet = "set_favor(${1:0})")]
    public int Favor { get; set; }

    [EraConfigField(Description = "设置初始体力上限", Snippet = "set_stamina(${1:1000})")]
    public int Stamina { get; set; } = 1000;

    [EraConfigField(Description = "设置初始精力上限", Snippet = "set_energy(${1:1000})")]
    public int Energy { get; set; } = 1000;

    [EraConfigField(
        Symbolic = true,
        RecurseSymbolicObject = true,
        Description = "设置日程地点安排（免引号）",
        Snippet = "set_schedule({ morning: ${1:counter}, afternoon: ${2:counter}, evening: ${3:terrace} })")]
    [EraConfigMapVerb(
        "set_schedule_slot",
        KeyParam = "slot",
        ValueParam = "location_key",
        SymbolicValue = true,
        Description = "设置单个时段的所在地点",
        Snippet = "set_schedule_slot(${1|morning,afternoon,evening,night|}, ${2:counter})")]
    [EraReference("location", AllowEmptyCatalog = true)]
    public Dictionary<string, string> Schedule { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// <c>.erc</c> 内置三形态素質配置块（<c>talent("...")</c>：<c>bool</c> / <c>graded</c> / <c>enum</c>）。
/// </summary>
[EraConfig(
    "talent",
    RegistryName = "Talents",
    BuiltIn = true,
    Description = "声明素質定义块（支持 bool / graded / enum 三种形态）。")]
[EraConfigCompositeVerb(
    "set_range",
    "min",
    "max",
    Description = "设置 graded 素質取值区间 (min, max)",
    Snippet = "set_range(${1:-1}, ${2:1})")]
public sealed partial class EraTalentConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置素質显示名称", Snippet = "set_name(\"${1:名称}\")")]
    public string? Name { get; set; }

    [EraConfigField(
        Symbolic = true,
        Description = "设置素質分类（免引号）",
        Snippet = "set_category(${1|personality,skill,faction,physical,status,background|})")]
    public string? Category { get; set; }

    [EraConfigField(Description = "设置素質描述", Snippet = "set_desc(\"${1:描述}\")")]
    public string Desc { get; set; } = "";

    [EraConfigField(Description = "设置显示排序权重", Snippet = "set_order(${1:10})")]
    public int Order { get; set; }

    [EraConfigField(Symbolic = true, Description = "设置素質形态（int 兼容 graded）")]
    [EraAllowedValues("bool", "graded", "enum", "int", IgnoreCase = true)]
    public string? Kind { get; set; }

    [EraConfigField(Description = "设置 graded 素質最小值下限", Snippet = "set_min(${1:-1})")]
    public int? Min { get; set; }

    [EraConfigField(Description = "设置 graded 素質最大值上限", Snippet = "set_max(${1:1})")]
    public int? Max { get; set; }

    [EraConfigField(Symbolic = true, Description = "设置默认值", Snippet = "set_default(${1:0})")]
    public object? Default { get; set; }

    [EraConfigField(
        Symbolic = true,
        Description = "设置 enum 素質允许的离散值列表（免引号）",
        Snippet = "set_values(${1:light}, ${2:dark})")]
    public List<string> Values { get; set; } = [];

    [EraConfigField(Description = "设置分级/枚举值对应的显示文案映射", Snippet = "set_labels({ ${1:key}: \"${2:显示名}\" })")]
    public Dictionary<string, string> Labels { get; set; } = new(StringComparer.Ordinal);

    [EraConfigField(Description = "是否对玩家界面隐藏", Snippet = "set_hidden(${1:false})")]
    public bool Hidden { get; set; }

    public EraTalentDefinition ToTalentDefinition()
    {
        EraTalentKind parsedKind = (Kind?.ToLowerInvariant()) switch
        {
            "graded" or "int" => EraTalentKind.Graded,
            "enum" => EraTalentKind.Enum,
            "bool" => EraTalentKind.Bool,
            _ => Values.Count > 0
                ? EraTalentKind.Enum
                : (Min.HasValue || Max.HasValue ? EraTalentKind.Graded : EraTalentKind.Bool),
        };

        return new EraTalentDefinition(
            Key,
            parsedKind,
            Min,
            Max,
            Default,
            Values.Count > 0 ? Values : null,
            Name,
            Category,
            Labels.Count > 0 ? Labels : null,
            Hidden);
    }
}

/// <summary>
/// <c>.erc</c> 内置状态标志定义块（<c>flag("...")</c>）。
/// </summary>
[EraConfig(
    "flag",
    RegistryName = "Flags",
    BuiltIn = true,
    Description = "声明游戏状态标志定义块。")]
public sealed partial class EraFlagConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置标志显示名称", Snippet = "set_name(\"${1:名称}\")")]
    public string? Name { get; set; }

    [EraConfigField(Symbolic = true, Description = "设置标志作用域")]
    [EraAllowedValues("global", "chara", "session", IgnoreCase = true)]
    public string Scope { get; set; } = "global";

    [EraConfigField(Symbolic = true, Description = "设置标志类型")]
    [EraAllowedValues("bool", "int", "float", "string", IgnoreCase = true)]
    public string? Type { get; set; }

    [EraConfigField(Symbolic = true, Description = "设置默认值", Snippet = "set_default(${1:false})")]
    public object? Default { get; set; }

    [EraConfigField(Description = "设置标志说明", Snippet = "set_desc(\"${1:说明}\")")]
    public string Desc { get; set; } = "";

    public EraFlagDefinition ToFlagDefinition(ConfigDecl cfg)
    {
        EraType valueType = ResolveType(Type) ?? EraType.Any;

        if (valueType == EraType.Any)
        {
            var defaultEntry = cfg.Entries.LastOrDefault(e => e.Key == "default");
            if (defaultEntry is not null)
            {
                valueType = HostTypeCatalog.InferStaticConfigExprType(defaultEntry.Value, null);
            }
        }

        return new EraFlagDefinition(Key, Scope.ToLowerInvariant(), valueType, Name);
    }

    internal static EraType? ResolveType(string? type) => type?.ToLowerInvariant() switch
    {
        "bool" => EraType.Bool,
        "int" => EraType.Int,
        "float" => EraType.Float,
        "string" => EraType.String,
        _ => null,
    };
}

/// <summary>
/// <c>.erc</c> 内置道具配置块（<c>item("...")</c>）。
/// </summary>
[EraConfig(
    "item",
    RegistryName = "Items",
    BuiltIn = true,
    Description = "声明道具配置块。")]
public sealed partial class EraItemConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置道具名称", Snippet = "set_name(\"${1:名称}\")")]
    public string Name { get; set; } = "";

    [EraConfigField(
        Symbolic = true,
        Description = "设置道具分类（免引号）",
        Snippet = "set_category(${1|consumable,ingredient,equipment,gift,key_item,book|})")]
    public string Category { get; set; } = "consumable";

    [EraConfigField(Description = "是否为消耗品", Snippet = "set_consumable(${1:true})")]
    public bool Consumable { get; set; } = true;

    [EraConfigField(Description = "最大堆叠上限", Snippet = "set_max_stack(${1:99})")]
    [EraRange(1, int.MaxValue)]
    public int MaxStack { get; set; } = 99;

    [EraConfigField(Description = "设置道具说明", Snippet = "set_desc(\"${1:说明}\")")]
    public string Desc { get; set; } = "";

    [EraConfigField(Description = "设置价格", Snippet = "set_price(${1:100})")]
    [EraRange(0, int.MaxValue)]
    public int Price { get; set; }

    [EraConfigField(
        Symbolic = true,
        AllowRemoveVerb = true,
        Description = "设置道具标签（免引号）",
        Snippet = "set_tags(${1:shop})")]
    public List<string> Tags { get; set; } = [];
}

/// <summary>
/// <c>.erc</c> 内置场景地点配置块（<c>location("...")</c>）。
/// </summary>
[EraConfig(
    "location",
    RegistryName = "Locations",
    BuiltIn = true,
    Description = "声明场景地点配置块。")]
public sealed partial class EraLocationConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置地点名称", Snippet = "set_name(\"${1:名称}\")")]
    public string Name { get; set; } = "";

    [EraConfigField(Description = "设置地点说明", Snippet = "set_desc(\"${1:说明}\")")]
    public string Desc { get; set; } = "";

    [EraConfigField(
        Symbolic = true,
        AllowRemoveVerb = true,
        Description = "覆写相邻可通行地点列表（免引号）",
        Snippet = "set_connections(${1:counter})")]
    [EraReference("location", AllowEmptyCatalog = true)]
    public List<string> Connections { get; set; } = [];

    [EraConfigField(
        Symbolic = true,
        AllowRemoveVerb = true,
        Description = "设置地点场景标签（免引号）",
        Snippet = "set_tags(${1:indoor}, ${2:public})")]
    public List<string> Tags { get; set; } = [];
}

/// <summary>
/// 由 <c>[EraConfig]</c> 源生成器聚合出的 EraScript 6 大内置配置块单点真源清单。
/// </summary>
public static class EraBuiltInConfigs
{
    public static IReadOnlyList<EraConfigKindDescriptor> AllDescriptors { get; } = EraBuiltInRegistry.AllDescriptors;

    public static IReadOnlyList<string> AllKinds { get; } =
        AllDescriptors.Select(d => d.Kind).ToArray();

    public static EraConfigDesugarCatalog DefaultDesugarCatalog { get; } =
        CreateDefaultDesugarCatalog();

    public static EraConfigDesugarCatalog CreateDefaultDesugarCatalog() =>
        new(AllDescriptors);
}

[EraRegistry(BuiltInOnly = true)]
internal static partial class EraBuiltInRegistry;
