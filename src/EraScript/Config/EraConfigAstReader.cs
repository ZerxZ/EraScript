using System.Globalization;
using EraScript.Ast;
using EraScript.Semantics;

namespace EraScript.Config;

/// <summary>
/// 供 <c>EraConfigGenerator</c> 生成的强类型 <c>FromConfigDecl</c> / <c>ApplyConfigEntries</c> 调用的零反射 AST 读取器。
/// </summary>
public static class EraConfigAstReader
{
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

    public static bool TryReadInt(EraExpr expr, out int value) =>
        HostTypeCatalog.TryReadConstInt(expr, out value);

    public static bool TryReadLong(EraExpr expr, out long value)
    {
        switch (expr)
        {
            case IntLiteralExpr i:
                value = i.Value;
                return true;
            case UnaryExpr { Operator: "-", Operand: IntLiteralExpr neg }:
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
        if (expr is IntLiteralExpr { Value: >= 0 } iv)
        {
            value = (ulong)iv.Value;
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
        switch (expr)
        {
            case FloatLiteralExpr f:
                value = f.Value;
                return true;
            case IntLiteralExpr i:
                value = i.Value;
                return true;
            case UnaryExpr { Operator: "-", Operand: FloatLiteralExpr nf }:
                value = -nf.Value;
                return true;
            case UnaryExpr { Operator: "-", Operand: IntLiteralExpr ni }:
                value = -ni.Value;
                return true;
            default:
                value = 0;
                return false;
        }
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

        if (expr is FloatLiteralExpr fv)
        {
            value = fv.Value;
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

    public static IReadOnlyList<string> ReadStringList(EraExpr expr)
    {
        if (TryReadString(expr, out string single))
        {
            return [single];
        }

        if (expr is ArrayLiteralExpr arr)
        {
            var list = new List<string>(arr.Elements.Count);
            foreach (var el in arr.Elements)
            {
                if (!el.IsSpread && TryReadString(el.Expression, out string item))
                {
                    list.Add(item);
                }
            }

            return list;
        }

        return [];
    }

    public static void ApplyStringCollection(ICollection<string> target, CollectionOp op, EraExpr expr)
    {
        var items = ReadStringList(expr);
        switch (op)
        {
            case CollectionOp.Set:
                target.Clear();
                foreach (string s in items) target.Add(s);
                break;
            case CollectionOp.Add:
                foreach (string s in items) target.Add(s);
                break;
            case CollectionOp.Remove:
                foreach (string s in items) target.Remove(s);
                break;
        }
    }

    public static string[] ApplyStringArray(string[]? current, CollectionOp op, EraExpr expr)
    {
        var list = current is { Length: > 0 } ? new List<string>(current) : [];
        ApplyStringCollection(list, op, expr);
        return list.ToArray();
    }

    public static void ApplyStringMap(IDictionary<string, string> target, CollectionOp op, EraExpr expr)
    {
        if (op == CollectionOp.Set) target.Clear();
        if (op == CollectionOp.Remove)
        {
            foreach (string k in ReadStringList(expr)) target.Remove(k);
            return;
        }

        if (expr is ObjectLiteralExpr obj)
        {
            foreach (var entry in obj.Entries)
            {
                if (!entry.IsSpread && !string.IsNullOrEmpty(entry.Key) && TryReadString(entry.Value, out string val))
                {
                    target[entry.Key!] = val;
                }
            }
        }
    }

    public static void ApplyIntMap(IDictionary<string, int> target, CollectionOp op, EraExpr expr)
    {
        if (op == CollectionOp.Set) target.Clear();
        if (op == CollectionOp.Remove)
        {
            foreach (string k in ReadStringList(expr)) target.Remove(k);
            return;
        }

        if (expr is ObjectLiteralExpr obj)
        {
            foreach (var entry in obj.Entries)
            {
                if (!entry.IsSpread && !string.IsNullOrEmpty(entry.Key) && TryReadInt(entry.Value, out int val))
                {
                    target[entry.Key!] = val;
                }
            }
        }
    }

    public static void ApplyDoubleMap(IDictionary<string, double> target, CollectionOp op, EraExpr expr)
    {
        if (op == CollectionOp.Set) target.Clear();
        if (op == CollectionOp.Remove)
        {
            foreach (string k in ReadStringList(expr)) target.Remove(k);
            return;
        }

        if (expr is ObjectLiteralExpr obj)
        {
            foreach (var entry in obj.Entries)
            {
                if (!entry.IsSpread && !string.IsNullOrEmpty(entry.Key) && TryReadDouble(entry.Value, out double val))
                {
                    target[entry.Key!] = val;
                }
            }
        }
    }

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
