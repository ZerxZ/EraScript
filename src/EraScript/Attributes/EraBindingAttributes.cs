namespace EraScript.Attributes;

/// <summary>
/// 标记一个 partial 类为 EraScript 命名空间模块。
/// 所有 <c>public</c> 方法自动导出并转换为 <c>.ers</c> 的 <c>snake_case</c> 命名（自动去掉 <c>Async</c> 后缀），
/// 无需逐个手写特性！若省略 <paramref name="moduleName"/>，自动从类名推导（去除常见 <c>Era</c> 前缀与 <c>Module</c> 后缀）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraModuleAttribute(string? moduleName = null) : Attribute
{
    public string? ModuleName { get; } = moduleName;
}

/// <summary>
/// 标记一个 partial 类中的全部 <c>public</c> 方法直接导出为 EraScript 顶层全局函数（自动转 <c>snake_case</c>）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraGlobalAttribute : Attribute;

/// <summary>
/// 标记一个 partial 类为 EraScript 宿主对象类型。
/// 所有脚本兼容的 <c>public</c> 属性与 <c>public</c> 方法自动导出并转为 <c>snake_case</c>，
/// 同时生成零反射的 <c>RegisterToCatalog</c> 与 <c>ToLuaTable</c>。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EraHostTypeAttribute(string? typeName = null) : Attribute
{
    public string? TypeName { get; } = typeName;
    public bool IsCharacter { get; init; }
}

/// <summary>
/// 可选：仅当某个成员需要打破默认 <c>snake_case</c> 自动推导规则时，显式指定其在 <c>.ers</c> 中的名称。
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = false)]
public sealed class EraNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>
/// 排除某个 <c>public</c> 方法或属性，不将其暴露给 EraScript。
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, Inherited = false)]
public sealed class EraIgnoreAttribute : Attribute;

/// <summary>
/// 标记一个 <c>partial class</c> / <c>partial record</c> / <c>partial struct</c> 由 Roslyn 源生成器
/// 生成零反射双向 <c>IEraFormatter&lt;T&gt;</c>（AOT/Trim 友好，自动经由 <c>[ModuleInitializer]</c> 注册）。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class EraSerializableAttribute : Attribute;
