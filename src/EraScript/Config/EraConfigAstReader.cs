using System.Globalization;
using EraScript.Ast;

namespace EraScript.Config;

/// <summary>
/// 供 <c>EraConfigGenerator</c> 生成的强类型 <c>FromConfigDecl</c> / <c>ApplyConfigEntries</c> 调用的零反射 AST 读取器。
/// </summary>
public static class EraConfigAstReader
{
    internal static bool IsScalarLiteral(EraExpr expr) =>
        expr is StringLiteralExpr or IntLiteralExpr or FloatLiteralExpr or BoolLiteralExpr
            or UnaryExpr { Operator: "-" or "+", Operand: IntLiteralExpr or FloatLiteralExpr };

    public static bool TryReadString(EraExpr expr, out string value)
    {
        switch (expr)
        {
            case StringLiteralExpr s:
                value = s.Value;
                return true;
            case IdentExpr id:
                value = id.Name;
                return true;
            default:
                value = "";
                return false;
        }
    }

    public static bool TryReadInt(EraExpr expr, out int value)
    {
        bool ok = TryReadLong(expr, out long number) && number is >= int.MinValue and <= int.MaxValue;
        value = ok ? (int)number : 0;
        return ok;
    }

    public static bool TryReadUInt(EraExpr expr, out uint value)
    {
        bool ok = TryReadLong(expr, out long number) && number is >= 0 and <= uint.MaxValue;
        value = ok ? (uint)number : 0;
        return ok;
    }

    public static bool TryReadUShort(EraExpr expr, out ushort value)
    {
        bool ok = TryReadLong(expr, out long number) && number is >= 0 and <= ushort.MaxValue;
        value = ok ? (ushort)number : (ushort)0;
        return ok;
    }

    public static bool TryReadLong(EraExpr expr, out long value)
    {
        switch (expr)
        {
            case IntLiteralExpr i:
                value = i.Value;
                return true;
            case UnaryExpr { Operator: "-", Operand: IntLiteralExpr neg } when neg.Value != long.MinValue:
                value = -neg.Value;
                return true;
            case UnaryExpr { Operator: "+", Operand: IntLiteralExpr pos }:
                value = pos.Value;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    public static bool TryReadUlong(EraExpr expr, out ulong value)
    {
        if (TryReadLong(expr, out long number) && number >= 0)
        {
            value = (ulong)number;
            return true;
        }

        if (expr is StringLiteralExpr s && ulong.TryParse(s.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsed))
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    public static bool TryReadDouble(EraExpr expr, out double value)
    {
        if (TryReadLong(expr, out long number))
        {
            value = number;
            return true;
        }

        value = expr switch
        {
            FloatLiteralExpr f => f.Value,
            UnaryExpr { Operator: "-", Operand: FloatLiteralExpr f } => -f.Value,
            UnaryExpr { Operator: "+", Operand: FloatLiteralExpr f } => f.Value,
            _ => double.NaN,
        };
        if (double.IsFinite(value)) return true;

        value = 0;
        return false;
    }

    public static bool TryReadSingle(EraExpr expr, out float value)
    {
        bool ok = TryReadDouble(expr, out double number) && float.IsFinite((float)number);
        value = ok ? (float)number : 0;
        return ok;
    }

    public static bool TryReadBool(EraExpr expr, out bool value)
    {
        if (expr is BoolLiteralExpr b)
        {
            value = b.Value;
            return true;
        }

        value = false;
        return false;
    }

    public static bool TryReadScalarObject(EraExpr expr, out object? value)
    {
        if (TryReadBool(expr, out bool bv))
        {
            value = bv;
            return true;
        }

        if (TryReadInt(expr, out int iv))
        {
            value = iv;
            return true;
        }

        if (TryReadLong(expr, out long wide))
        {
            value = wide;
            return true;
        }

        if (TryReadDouble(expr, out double number))
        {
            value = number;
            return true;
        }

        if (TryReadString(expr, out string sv))
        {
            value = sv;
            return true;
        }

        value = null;
        return false;
    }

    public static bool TryReadEnum<TEnum>(EraExpr expr, out TEnum value)
        where TEnum : struct, Enum
    {
        if (TryReadString(expr, out string text) && Enum.TryParse(text, ignoreCase: true, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    public delegate bool LiteralReader<T>(EraExpr expr, out T value);

    /// <summary>按源码顺序读取单值或数组。遇到无法静态读取的元素时不返回残缺的列表。</summary>
    public static bool TryReadList<T>(EraExpr expr, LiteralReader<T> read, out List<T> items)
    {
        if (expr is ArrayLiteralExpr array)
        {
            items = new List<T>(array.Elements.Count);
            foreach (var element in array.Elements)
            {
                if (element.IsSpread || !read(element.Expression, out T item))
                {
                    items.Clear();
                    return false;
                }
                items.Add(item);
            }
            return true;
        }

        bool ok = read(expr, out T single);
        items = ok ? [single] : [];
        return ok;
    }

    public static void ApplyCollection<T>(ICollection<T> target, CollectionOp op, EraExpr expr, LiteralReader<T> read)
    {
        if (!TryReadList(expr, read, out var items)) return;

        if (op == CollectionOp.Remove)
        {
            // 与 Lua 发射端一致，移除所有匹配项，其余项保留原顺序和重数。
            if (target is List<T> list)
            {
                var removed = items.ToHashSet();
                list.RemoveAll(removed.Contains);
            }
            else
            {
                foreach (T item in items)
                    while (target.Remove(item)) { }
            }
            return;
        }

        if (op == CollectionOp.Set) target.Clear();
        foreach (T item in items) target.Add(item);
    }

    public static T[] ApplyArray<T>(T[]? current, CollectionOp op, EraExpr expr, LiteralReader<T> read)
    {
        if (op == CollectionOp.Set)
            return TryReadList(expr, read, out var items) ? items.ToArray() : current ?? [];

        var list = current is { Length: > 0 } ? new List<T>(current) : [];
        ApplyCollection(list, op, expr, read);
        return list.ToArray();
    }

    public static IReadOnlyList<string> ReadStringList(EraExpr expr) =>
        TryReadList<string>(expr, TryReadString, out var items) ? items : [];

    public static void ApplyStringCollection(ICollection<string> target, CollectionOp op, EraExpr expr) =>
        ApplyCollection(target, op, expr, TryReadString);

    public static string[] ApplyStringArray(string[]? current, CollectionOp op, EraExpr expr) =>
        ApplyArray(current, op, expr, TryReadString);

    public static void ApplyMap<T>(IDictionary<string, T> target, CollectionOp op, EraExpr expr, LiteralReader<T> read)
    {
        if (op == CollectionOp.Remove)
        {
            foreach (string key in ReadStringList(expr)) target.Remove(key);
            return;
        }

        if (expr is not ObjectLiteralExpr obj) return;
        if (op == CollectionOp.Set) target.Clear();
        foreach (var entry in obj.Entries)
        {
            if (!entry.IsSpread && !string.IsNullOrEmpty(entry.Key) && read(entry.Value, out T value))
                target[entry.Key] = value;
        }
    }

    public static void ApplyStringMap(IDictionary<string, string> target, CollectionOp op, EraExpr expr) =>
        ApplyMap(target, op, expr, TryReadString);

    public static void ApplyIntMap(IDictionary<string, int> target, CollectionOp op, EraExpr expr) =>
        ApplyMap(target, op, expr, TryReadInt);

    public static void ApplyDoubleMap(IDictionary<string, double> target, CollectionOp op, EraExpr expr) =>
        ApplyMap(target, op, expr, TryReadDouble);

    public static void ApplyObjectMap(IDictionary<string, object?> target, CollectionOp op, EraExpr expr)
    {
        if (op == CollectionOp.Set) target.Clear();
        if (op == CollectionOp.Remove)
        {
            foreach (string k in ReadStringList(expr)) target.Remove(k);
            return;
        }

        if (expr is ArrayLiteralExpr)
        {
            foreach (string flagKey in ReadStringList(expr))
            {
                target[flagKey] = true;
            }

            return;
        }

        if (expr is ObjectLiteralExpr obj)
        {
            foreach (var entry in obj.Entries)
            {
                if (!entry.IsSpread && !string.IsNullOrEmpty(entry.Key) && TryReadScalarObject(entry.Value, out object? val))
                {
                    target[entry.Key!] = val;
                }
            }
        }
    }
}

public enum CollectionOp
{
    Set,
    Add,
    Remove,
}
