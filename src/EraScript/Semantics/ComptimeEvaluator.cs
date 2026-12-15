using EraScript.Ast;

namespace EraScript.Semantics;

/// <summary>
/// 借鉴 Jai 语言的轻量纯 C# 编译期求值器（用于 <c>#assert</c> 与 <c>#run</c> 常量折叠）。
/// 零 Lua 虚拟机启动成本，带步数上限防死循环。
/// </summary>
public sealed class ComptimeEvaluator
{
    private const int MaxSteps = 10_000;
    private readonly Dictionary<string, object?> _consts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FunctionDecl> _functions = new(StringComparer.Ordinal);
    private int _steps;

    public void RegisterConst(string name, object? value) => _consts[name] = value;
    internal void RemoveConst(string name) => _consts.Remove(name);

    public void RegisterFunction(FunctionDecl fn) => _functions[fn.Name] = fn;

    public bool TryEvaluate(EraExpr expr, out object? value)
    {
        _steps = 0;
        return TryEvalExpr(expr, _consts, out value);
    }

    private bool TryEvalExpr(EraExpr expr, IReadOnlyDictionary<string, object?> env, out object? value)
    {
        value = null;
        if (++_steps > MaxSteps) return false;

        switch (expr)
        {
            case IntLiteralExpr i:
                value = i.Value;
                return true;
            case FloatLiteralExpr f:
                value = f.Value;
                return true;
            case BoolLiteralExpr b:
                value = b.Value;
                return true;
            case StringLiteralExpr s:
                value = s.Value;
                return true;
            case NullLiteralExpr:
                value = null;
                return true;
            case ComptimeRunExpr run:
                return TryEvalExpr(run.Expression, env, out value);
            case IdentExpr id:
                return env.TryGetValue(id.Name, out value);
            case MemberExpr member:
            {
                // 静态预览可提供扁平键，如 world.flags.vip。绝不读取宿主对象成员。
                var parts = new Stack<string>();
                EraExpr target = member;
                while (target is MemberExpr { IsOptional: false } part)
                {
                    parts.Push(part.MemberName);
                    target = part.Target;
                }
                if (target is not IdentExpr root) return false;
                parts.Push(root.Name);
                return env.TryGetValue(string.Join('.', parts), out value);
            }
            case ArrayLiteralExpr arr:
            {
                var list = new List<object?>();
                foreach (var e in arr.Elements)
                {
                    if (!TryEvalExpr(e.Expression, env, out var item)) return false;
                    if (e.IsSpread && item is IEnumerable<object?> sub) list.AddRange(sub);
                    else list.Add(item);
                }

                value = list;
                return true;
            }
            case UnaryExpr u:
            {
                if (!TryEvalExpr(u.Operand, env, out var v)) return false;
                if (u.Operator == "!")
                {
                    value = !ToBool(v);
                    return true;
                }

                if (u.Operator == "-")
                {
                    if (v is long l) { value = -l; return true; }
                    if (v is double d) { value = -d; return true; }
                }

                return false;
            }
            case BinaryExpr b:
                return TryEvalBinary(b, env, out value);
            case ChainedComparisonExpr cc:
            {
                var vals = new object?[cc.Operands.Count];
                for (int i = 0; i < cc.Operands.Count; i++)
                {
                    if (!TryEvalExpr(cc.Operands[i], env, out vals[i])) return false;
                }

                for (int i = 0; i < cc.Operators.Count; i++)
                {
                    if (!TryCompare(vals[i], vals[i + 1], cc.Operators[i], out bool ok)) return false;
                    if (!ok) { value = false; return true; }
                }

                value = true;
                return true;
            }
            case ConditionalExpr cond:
            {
                if (!TryEvalExpr(cond.Condition, env, out var cv)) return false;
                return TryEvalExpr(ToBool(cv) ? cond.WhenTrue : cond.WhenFalse, env, out value);
            }
            case CallExpr call when call.Callee is IdentExpr fnId && _functions.TryGetValue(fnId.Name, out var fnDecl):
                return TryEvalFunctionCall(fnDecl, call.Arguments, env, out value);
            default:
                return false;
        }
    }

    private bool TryEvalBinary(BinaryExpr b, IReadOnlyDictionary<string, object?> env, out object? value)
    {
        value = null;
        if (b.Operator == "&&")
        {
            if (!TryEvalExpr(b.Left, env, out var lv)) return false;
            if (!ToBool(lv)) { value = false; return true; }
            if (!TryEvalExpr(b.Right, env, out var rv)) return false;
            value = ToBool(rv);
            return true;
        }

        if (b.Operator == "||")
        {
            if (!TryEvalExpr(b.Left, env, out var lv)) return false;
            if (ToBool(lv)) { value = true; return true; }
            if (!TryEvalExpr(b.Right, env, out var rv)) return false;
            value = ToBool(rv);
            return true;
        }

        if (!TryEvalExpr(b.Left, env, out var l) || !TryEvalExpr(b.Right, env, out var r)) return false;

        switch (b.Operator)
        {
            case "??":
                value = l ?? r;
                return true;
            case "==":
                value = EqualsValue(l, r);
                return true;
            case "!=":
                value = !EqualsValue(l, r);
                return true;
            case "<" or "<=" or ">" or ">=":
            {
                if (!TryCompare(l, r, b.Operator, out bool cmp)) return false;
                value = cmp;
                return true;
            }
            case "+":
                if (l is string || r is string) { value = $"{l}{r}"; return true; }
                if (l is long li && r is long ri) { value = li + ri; return true; }
                if (TryToDouble(l, out double ld) && TryToDouble(r, out double rd)) { value = ld + rd; return true; }
                return false;
            case "-":
                if (l is long l1 && r is long r1) { value = l1 - r1; return true; }
                if (TryToDouble(l, out double ld1) && TryToDouble(r, out double rd1)) { value = ld1 - rd1; return true; }
                return false;
            case "*":
                if (l is long l2 && r is long r2) { value = l2 * r2; return true; }
                if (TryToDouble(l, out double ld2) && TryToDouble(r, out double rd2)) { value = ld2 * rd2; return true; }
                return false;
            case "/":
                if (TryToDouble(l, out double ld3) && TryToDouble(r, out double rd3) && rd3 != 0)
                {
                    value = l is long && r is long && (long)ld3 % (long)rd3 == 0 ? (object)((long)ld3 / (long)rd3) : ld3 / rd3;
                    return true;
                }

                return false;
            case "%":
                if (l is long l4 && r is long r4 && r4 != 0) { value = l4 % r4; return true; }
                return false;
            default:
                return false;
        }
    }

    private bool TryEvalFunctionCall(
        FunctionDecl fn,
        IReadOnlyList<EraCallArg> args,
        IReadOnlyDictionary<string, object?> callerEnv,
        out object? result)
    {
        result = null;
        var local = new Dictionary<string, object?>(_consts, StringComparer.Ordinal);

        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            var p = fn.Parameters[i];
            if (i < args.Count)
            {
                if (!TryEvalExpr(args[i].Value, callerEnv, out var av)) return false;
                local[p.Name] = av;
            }
            else if (p.DefaultValue is not null)
            {
                if (!TryEvalExpr(p.DefaultValue, local, out var dv)) return false;
                local[p.Name] = dv;
            }
            else
            {
                local[p.Name] = null;
            }
        }

        return TryEvalBlock(fn.Body, local, out result, out _);
    }

    private bool TryEvalBlock(BlockStmt block, Dictionary<string, object?> env, out object? returnValue, out bool returned)
    {
        returnValue = null;
        returned = false;

        foreach (var stmt in block.Statements)
        {
            if (++_steps > MaxSteps) return false;
            switch (stmt)
            {
                case VarDeclStmt v:
                    if (!TryEvalExpr(v.Initializer, env, out var val)) return false;
                    env[v.Name] = val;
                    break;
                case ReturnStmt r:
                    if (r.Value is not null && !TryEvalExpr(r.Value, env, out returnValue)) return false;
                    returned = true;
                    return true;
                case IfStmt ifs:
                {
                    if (!TryEvalExpr(ifs.Condition, env, out var cond)) return false;
                    var branch = ToBool(cond) ? ifs.ThenBranch : ifs.ElseBranch;
                    if (branch is BlockStmt b)
                    {
                        if (!TryEvalBlock(b, env, out returnValue, out returned)) return false;
                        if (returned) return true;
                    }
                    else if (branch is ReturnStmt br)
                    {
                        if (br.Value is not null && !TryEvalExpr(br.Value, env, out returnValue)) return false;
                        returned = true;
                        return true;
                    }

                    break;
                }
                case ForRangeStmt fr:
                {
                    if (!TryEvalExpr(fr.Start, env, out var sv) || !TryEvalExpr(fr.End, env, out var ev)) return false;
                    if (sv is not long start || ev is not long end) return false;
                    long last = fr.Inclusive ? end : end - 1;
                    int idx = 0;
                    if (!fr.Reverse)
                    {
                        for (long cur = start; cur <= last; cur++)
                        {
                            env[fr.VarName] = cur;
                            env[fr.IndexVarName] = (long)idx++;
                            if (!TryEvalBlock(fr.Body, env, out returnValue, out returned)) return false;
                            if (returned) return true;
                        }
                    }
                    else
                    {
                        for (long cur = last; cur >= start; cur--)
                        {
                            env[fr.VarName] = cur;
                            env[fr.IndexVarName] = (long)idx++;
                            if (!TryEvalBlock(fr.Body, env, out returnValue, out returned)) return false;
                            if (returned) return true;
                        }
                    }

                    break;
                }
                case ExprStmt { Expression: AssignExpr { Target: IdentExpr id } assign }:
                {
                    if (!TryEvalExpr(assign.Value, env, out var rhs)) return false;
                    if (assign.Operator == "=")
                    {
                        env[id.Name] = rhs;
                    }
                    else
                    {
                        var bin = new BinaryExpr(assign.Operator[..^1], id, assign.Value, assign.Span);
                        if (!TryEvalBinary(bin, env, out var updated)) return false;
                        env[id.Name] = updated;
                    }

                    break;
                }
                default:
                    return false;
            }
        }

        return true;
    }

    public static bool ToBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        _ => true,
    };

    private static bool TryToDouble(object? v, out double d)
    {
        switch (v)
        {
            case long l: d = l; return true;
            case int i: d = i; return true;
            case double dv: d = dv; return true;
            default: d = 0; return false;
        }
    }

    private static bool EqualsValue(object? a, object? b)
    {
        if (TryToDouble(a, out double da) && TryToDouble(b, out double db)) return da == db;
        return Equals(a, b);
    }

    private static bool TryCompare(object? a, object? b, string op, out bool result)
    {
        result = false;
        if (!TryToDouble(a, out double da) || !TryToDouble(b, out double db)) return false;
        result = op switch
        {
            "<" => da < db,
            "<=" => da <= db,
            ">" => da > db,
            ">=" => da >= db,
            _ => false,
        };
        return true;
    }
}
