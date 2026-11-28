using EraScript.CodeGen;

namespace EraScript.Runtime.Abstractions;

/// <summary>
/// 与具体 Lua 虚拟机解耦的统一后端契约。
/// 允许将任意 Lua 运行时（如 <c>LuaCSharp</c>、<c>NLua (Lua 5.4)</c>、<c>MoonSharp</c>、<c>Laylua</c>、<c>KeraLua</c> 等）
/// 零侵入接入 <see cref="EraEngine"/>。
/// </summary>
public interface IEraLuaBackend : IDisposable
{
    /// <summary>运行时标识名称（例如 "LuaCSharp"、"NLua"、"MoonSharp"）。</summary>
    string BackendName { get; }

    /// <summary>该后端默认对应的 Lua 标准目标（例如 Lua 5.2 / Lua 5.4 / Lua 5.1）。</summary>
    LuaTarget TargetLua { get; }

    /// <summary>是否处于零 Lua 标准库沙箱模式（无 os/io/debug/package/string/table/math）。</summary>
    bool IsSandboxed { get; }

    /// <summary>是否原生支持脚本调用 C# 异步函数并无缝挂起。</summary>
    bool SupportsAsyncHostCalls { get; }

    /// <summary>执行已编译的 Lua 代码并返回结果数组（已归一化为标准 CLR 值或表句柄）。</summary>
    ValueTask<object?[]> ExecuteLuaAsync(string luaCode, string chunkName, CancellationToken ct = default);

    /// <summary>调用来自脚本的 Lua 函数对象。</summary>
    ValueTask<object?[]> CallAsync(object callable, object?[] args, CancellationToken ct = default);

    /// <summary>读取全局变量。</summary>
    object? GetGlobal(string name);

    /// <summary>设置全局变量。</summary>
    void SetGlobal(string name, object? value);

    /// <summary>注册全局宿主函数（支持同步或异步实现）。</summary>
    void RegisterFunction(string name, Func<object?[], CancellationToken, ValueTask<object?>> callback);

    /// <summary>创建后端原生表并填充可选初始键值。</summary>
    object CreateTable(IDictionary<string, object?>? initialValues = null);

    /// <summary>向指定表写入字段或函数（当值为 <see cref="Func{T1, T2, TResult}"/> 时自动包装为表方法）。</summary>
    void SetTableField(object table, object key, object? value);

    /// <summary>读取指定表的字段值。</summary>
    object? GetTableField(object table, object key);

    /// <summary>为指定表绑定或清除元表（供类实例与零反射宿主代理属性双向读写使用）。</summary>
    void SetMetatable(object table, object? metatable);

    /// <summary>按 1-based 数组语义读取表的连续元素列表。</summary>
    IReadOnlyList<object?> ReadArray(object table);

    /// <summary>读取表的全部键值对。</summary>
    IReadOnlyDictionary<object, object?> ReadDictionary(object table);

    /// <summary>若异常来自本 Lua 虚拟机运行期报错，返回原始错误信息用于 SourceMap 还原；否则返回 null。</summary>
    string? TryExtractRuntimeError(Exception exception);
}
