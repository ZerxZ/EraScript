namespace EraScript.Attributes;

/// <summary>为当前程序集中的绑定生成显式注册入口。指定组名后仅收集带有同名 EraRegistryGroup 的类型。</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraRegistryAttribute(string? group = null) : Attribute
{
    public string? Group { get; } = group;
    public bool BuiltInOnly { get; init; }
}

/// <summary>让配置、口上或宿主绑定加入一个或多个注册组。</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class EraRegistryGroupAttribute(string group) : Attribute
{
    public string Group { get; } = group;
}
