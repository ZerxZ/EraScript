namespace EraScript.Attributes;

/// <summary>
/// 标记一个 <c>partial class</c> 或 <c>partial record</c> 为 <c>.erc</c> Xmake 风格声明式配置块 Schema（单点真源）。
/// Roslyn 源生成器 <c>EraConfigGenerator</c> 会自动扫描其公开属性并生成：
/// <list type="bullet">
///   <item><description><c>ConfigDescriptor</c>（去糖规则表：字段类型、数组/字典集合动词、符号化归一化规则、复合动词、单项映射动词及 LSP 签名/补全元数据）；</description></item>
///   <item><description><c>RegisterToCatalog(HostTypeCatalog)</c>（一键将配置块、别名、去糖规则与 LSP 智能感知注册到编译器目录）；</description></item>
///   <item><description><c>FromConfigDecl(ConfigDecl)</c> 与 <c>ApplyConfigEntries(IEnumerable&lt;ConfigEntry&gt;)</c>（零反射 AST 强类型水合）。</description></item>
/// </list>
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraConfigAttribute(string? kind = null) : Attribute
{
    /// <summary>配置块在 <c>.erc</c> 中的作用域函数名（如 <c>"chara"</c>、<c>"talent"</c>、<c>"mod"</c>）；省略时自动从类型名推导为 <c>snake_case</c>。</summary>
    public string? Kind { get; } = kind;

    /// <summary>可选：导出到 <c>.ers</c> 全局强类型配置注册表的名称（如 <c>"Charas"</c>、<c>"Items"</c>、<c>"Game"</c>）。</summary>
    public string? RegistryName { get; init; }

    /// <summary>是否为 EraScript 语言核心内置的 6 大默认配置块。</summary>
    public bool BuiltIn { get; init; }

    /// <summary>是否允许无键名调用（例如 <c>game()</c>）。</summary>
    public bool KeyOptional { get; init; }

    /// <summary>该配置块是否支持 <c>extends("base_key")</c> 实体继承（默认 <c>true</c>）。</summary>
    public bool AllowExtends { get; init; } = true;

    /// <summary>供 LSP 悬停文档与顶层补全展示的块说明。</summary>
    public string? Description { get; init; }

    /// <summary>可选：多语种或领域同义作用域别名（例如 <c>["卡包", "カードパック"]</c>），词法期自动归一化为主 <see cref="Kind"/>。</summary>
    public string[]? Aliases { get; init; }
}

/// <summary>
/// 标记接收 <c>&lt;kind&gt;("key")</c> 实体键名的属性（在 <c>FromConfigDecl</c> 时自动填入 <c>cfg.Key</c>，不生成重复的 <c>set_*</c> 动词）。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class EraConfigKeyAttribute : Attribute;

/// <summary>
/// 可选：微调 <c>[EraConfig]</c> 属性在 Xmake 去糖器、水合器与 LSP 中的行为。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class EraConfigFieldAttribute : Attribute
{
    /// <summary>显式提取或排除字符串、字符串列表和映射值。省略时沿用内置字段名约定。</summary>
    public bool Localized { get; init; }

    /// <summary>是否允许在 <c>.erc</c> 中免引号书写裸标识符并由去糖器自动归一化为字符串字面量（如 <c>set_kind(graded)</c>）。</summary>
    public bool Symbolic { get; init; }

    /// <summary>当参数为对象字面量时，是否递归将对象值中的裸标识符归一化为字符串（如 <c>set_schedule({ morning: counter })</c>）。</summary>
    public bool RecurseSymbolicObject { get; init; }

    /// <summary>显式声明该字段在 <c>.erc</c> 中可按列表形式赋值（集合属性已自动识别，用于混合字典如 <c>talents</c> 同时兼容列表赋值）。</summary>
    public bool IsArray { get; init; }

    /// <summary>是否在 LSP 中额外生成并提示 <c>remove_&lt;field&gt;(...)</c> 动词。</summary>
    public bool AllowRemoveVerb { get; init; }

    /// <summary>供 LSP 悬停与补全显示的字段/动词说明。</summary>
    public string? Description { get; init; }

    /// <summary>可选：自定义 LSP <c>set_&lt;field&gt;</c> 补全代码片段（Snippet）。</summary>
    public string? Snippet { get; init; }

    /// <summary>可选：水合时兼容的其他字段别名键（如 <c>["description"]</c>）。</summary>
    public string[]? Aliases { get; init; }
}

/// <summary>
/// 在集合/字典属性上声明单项键值设置快捷动词（例如在 <c>Relations</c> 上声明 <c>set_relation(chara_key, affinity)</c>，
/// 去糖器会自动将其归并入 <c>add_&lt;field&gt;: { [key]: value }</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false, AllowMultiple = true)]
public sealed class EraConfigMapVerbAttribute(string verbName) : Attribute
{
    public string VerbName { get; } = verbName;
    public string KeyParam { get; init; } = "key";
    public string ValueParam { get; init; } = "value";
    /// <summary>若为 <c>true</c>，允许仅传 1 个键参数并将值默认设为布尔 <c>true</c>（例如 <c>set_talent(lover)</c>）。</summary>
    public bool OptionalBoolDefault { get; init; }
    /// <summary>值参数是否允许免引号书写裸标识符并归一化为符号字符串（如 <c>set_schedule_slot(morning, counter)</c>）。</summary>
    public bool SymbolicValue { get; init; }
    public string? Description { get; init; }
    public string? Snippet { get; init; }
}

/// <summary>
/// 在 <c>[EraConfig]</c> 类上声明复合多参去糖动词（例如 <c>[EraConfigCompositeVerb("set_range", "min", "max")]</c>，
/// 去糖器会自动将 <c>set_range(-1, 1)</c> 拆解为 <c>min = -1</c> 与 <c>max = 1</c> 两个 <c>ConfigEntry</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class EraConfigCompositeVerbAttribute(string verbName, params string[] targetFields) : Attribute
{
    public string VerbName { get; } = verbName;
    public string[] TargetFields { get; } = targetFields;
    public bool SymbolicArgs { get; init; }
    public string? Description { get; init; }
    public string? Snippet { get; init; }
}

/// <summary>要求合并后的配置包含此字段。默认值和继承值均可满足约束。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EraRequiredAttribute : Attribute;

/// <summary>数值字段的闭区间。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EraRangeAttribute(long minimum, long maximum) : Attribute
{
    public long Minimum { get; } = minimum;
    public long Maximum { get; } = maximum;
}

/// <summary>列表、映射的元素个数或字符串长度的闭区间。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EraLengthAttribute(int minimum, int maximum) : Attribute
{
    public int Minimum { get; } = minimum;
    public int Maximum { get; } = maximum;
}

/// <summary>列表元素或映射值的数值闭区间。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EraElementRangeAttribute(long minimum, long maximum) : Attribute
{
    public long Minimum { get; } = minimum;
    public long Maximum { get; } = maximum;
}

/// <summary>字符串、字符串列表元素或映射值的允许集合。默认区分大小写。</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EraAllowedValuesAttribute(params string[] values) : Attribute
{
    public string[] Values { get; } = values;
    public bool IgnoreCase { get; init; }
}

/// <summary>用实体键引用另一种配置。默认检查字符串标量、列表元素或映射值。</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = true)]
public sealed class EraReferenceAttribute(string kind) : Attribute
{
    public string Kind { get; } = kind;

    /// <summary>检查字符串映射的键。可与另一条检查映射值的引用同时使用。</summary>
    public bool MapKey { get; init; }

    /// <summary>允许只加载部分数据的宿主省略整个目标目录。有任意目标实体时仍检查每个键。</summary>
    public bool AllowEmptyCatalog { get; init; }
}
