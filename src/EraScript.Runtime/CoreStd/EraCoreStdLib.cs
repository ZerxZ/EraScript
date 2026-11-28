using System.Text;
using EraScript.Attributes;
using EraScript.Semantics;
using Lua;

namespace EraScript.Runtime.CoreStd;

/// <summary>
/// 纯 C# 驱动的 Math 模块（自动推导模块名 <c>Math</c>，全部 public 方法自动转 <c>snake_case</c>）。
/// </summary>
[EraModule]
public static partial class EraMathModule
{
    public static double Clamp(double v, double min, double max) => Math.Clamp(v, min, max);
    public static int Floor(double v) => (int)Math.Floor(v);
    public static int Ceil(double v) => (int)Math.Ceiling(v);
    public static int Round(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
    public static double Abs(double v) => Math.Abs(v);
    public static double Min(double a, double b) => Math.Min(a, b);
    public static double Max(double a, double b) => Math.Max(a, b);
    public static double Lerp(double a, double b, double t) => a + (b - a) * t;
}

/// <summary>
/// 纯 C# 驱动的 UTF-8 / Unicode 字符安全 Str 模块（自动推导模块名 <c>Str</c>）。
/// </summary>
[EraModule]
public static partial class EraStrModule
{
    public static int Len(string s) => CountRunes(s);

    public static string Sub(string s, int start, int? length = null)
    {
        var runes = s.EnumerateRunes().ToArray();
        if (start < 0) start = Math.Max(0, runes.Length + start);
        if (start >= runes.Length) return string.Empty;

        int take = length.HasValue ? Math.Clamp(length.Value, 0, runes.Length - start) : runes.Length - start;
        var sb = new StringBuilder(take);
        for (int i = 0; i < take; i++)
        {
            sb.Append(runes[start + i]);
        }

        return sb.ToString();
    }

    public static bool Contains(string s, string sub) => s.Contains(sub, StringComparison.Ordinal);
    public static string Upper(string s) => s.ToUpperInvariant();
    public static string Lower(string s) => s.ToLowerInvariant();
    public static string Trim(string s) => s.Trim();

    internal static int CountRunes(string s)
    {
        int count = 0;
        foreach (var _ in s.EnumerateRunes()) count++;
        return count;
    }
}

/// <summary>
/// 纯 C# 驱动的可设种子确定性随机数模块（自动推导模块名 <c>Rng</c>，<c>NextInt</c> 自动转为 <c>next_int</c>）。
/// </summary>
[EraModule]
public sealed partial class EraRngModule(int? seed = null)
{
    private readonly Random _rng = seed.HasValue ? new Random(seed.Value) : new Random();

    public int NextInt(int minInclusive, int maxExclusive) => _rng.Next(minInclusive, maxExclusive);
    public bool Chance(double probability) => _rng.NextDouble() < probability;

    public LuaValue Pick(LuaTable arr)
    {
        int len = arr.ArrayLength;
        if (len <= 0) return LuaValue.Nil;
        return arr[_rng.Next(1, len + 1)];
    }
}

/// <summary>
/// 纯 C# Opt-In 最小核心库安装入口（内部 100% 委托给源生成器生成的零反射代码）。
/// </summary>
public static class EraCoreStdLib
{
    public static void Install(LuaState state, HostTypeCatalog catalog, int? rngSeed = null)
    {
        EraMathModule.InstallToLua(state);
        EraMathModule.RegisterToCatalog(catalog);

        EraStrModule.InstallToLua(state);
        EraStrModule.RegisterToCatalog(catalog);

        var rng = new EraRngModule(rngSeed);
        rng.InstallToLua(state);
        EraRngModule.RegisterToCatalog(catalog);
    }

    internal static int CountRunes(string s) => EraStrModule.CountRunes(s);
}
