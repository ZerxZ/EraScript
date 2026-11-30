namespace EraScript.CodeGen;

/// <summary>
/// EraScript 编译器支持的主流 Lua 标准与方言目标。
/// </summary>
public enum LuaTarget
{
    /// <summary>Lua 5.1（兼容旧嵌入式引擎 / Love2D，无 goto / 无 &lt;const&gt;，continue 使用 repeat..until true 降级）。</summary>
    Lua51,

    /// <summary>LuaJIT 2.1（兼容 5.1 语义 + 支持原生 goto 实现 continue）。</summary>
    LuaJIT,

    /// <summary>Lua 5.2（LuaCSharp / MoonSharp 默认目标，支持 goto）。</summary>
    Lua52,

    /// <summary>Lua 5.3（支持 goto 与 5.3 语义）。</summary>
    Lua53,

    /// <summary>Lua 5.4（NLua / C Lua 5.4 默认目标，const 局部变量原生发射 &lt;const&gt; 属性优化 + goto）。</summary>
    Lua54,

    /// <summary>Roblox Luau（原生发射 continue、复合赋值 +=/-=/*=//= 与内联 if..then..else 表达式）。</summary>
    Luau,
}

/// <summary>
/// Lua 代码发射选项（支持按需内联输出 EmmyLua / LuaLS 注解）。
/// </summary>
public sealed record EraEmitOptions(
    LuaTarget Target = LuaTarget.Lua52,
    bool EmitLua54ConstAttributes = true,
    bool EmitLuaAnnotations = false,
    bool EmitSandboxGuard = false,
    int LocalSpillThreshold = 150)
{
    public static readonly EraEmitOptions Default = new();

    public static EraEmitOptions ForTarget(
        LuaTarget target,
        bool emitLuaAnnotations = false,
        bool emitSandboxGuard = false,
        int localSpillThreshold = 150) =>
        new(Target: target, EmitLuaAnnotations: emitLuaAnnotations, EmitSandboxGuard: emitSandboxGuard, LocalSpillThreshold: localSpillThreshold);
}

public static class LuaTargetExtensions
{
    public static bool SupportsGoto(this LuaTarget target) =>
        target is LuaTarget.LuaJIT or LuaTarget.Lua52 or LuaTarget.Lua53 or LuaTarget.Lua54;

    public static bool SupportsNativeContinue(this LuaTarget target) =>
        target == LuaTarget.Luau;

    public static bool SupportsConstAttribute(this LuaTarget target) =>
        target == LuaTarget.Lua54;

    public static bool SupportsCompoundAssign(this LuaTarget target) =>
        target == LuaTarget.Luau;

    public static bool SupportsIfExpression(this LuaTarget target) =>
        target == LuaTarget.Luau;

    public static string ToDisplayName(this LuaTarget target) => target switch
    {
        LuaTarget.Lua51 => "Lua 5.1",
        LuaTarget.LuaJIT => "LuaJIT 2.1",
        LuaTarget.Lua52 => "Lua 5.2",
        LuaTarget.Lua53 => "Lua 5.3",
        LuaTarget.Lua54 => "Lua 5.4",
        LuaTarget.Luau => "Luau",
        _ => target.ToString(),
    };

    public static bool TryParse(string value, out LuaTarget target)
    {
        switch (value.Trim().ToLowerInvariant().Replace(" ", "").Replace(".", "").Replace("-", "").Replace("_", ""))
        {
            case "lua51" or "51":
                target = LuaTarget.Lua51;
                return true;
            case "luajit" or "luajit21" or "jit":
                target = LuaTarget.LuaJIT;
                return true;
            case "lua52" or "52":
                target = LuaTarget.Lua52;
                return true;
            case "lua53" or "53":
                target = LuaTarget.Lua53;
                return true;
            case "lua54" or "54":
                target = LuaTarget.Lua54;
                return true;
            case "luau" or "roblox":
                target = LuaTarget.Luau;
                return true;
            default:
                target = default;
                return false;
        }
    }
}
