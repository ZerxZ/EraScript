using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.CodeGen;

public sealed partial class LuaEmitter
{
    private void EmitBlockBody(BlockStmt block, ScopeKind scopeKind = ScopeKind.Block)
    {
        _deferScopes.Push((scopeKind, []));
        _identRedirectScopes.Push(new Dictionary<string, string>(StringComparer.Ordinal));
        bool endsWithJump = false;

        try
        {
            foreach (var stmt in block.Statements)
            {
                EmitStmt(stmt);
                endsWithJump = stmt is ReturnStmt or BreakStmt or ContinueStmt;
                // Lua 要求 return 位于块尾。保留诊断用的 AST，只省略同一块内已不可达的剧本语句。
                if (endsWithJump && _fileKind == EraFileKind.Kojo) break;
            }

            if (!endsWithJump)
            {
                EmitDefersInReverse(_deferScopes.Peek().Defers);
            }
        }
        finally
        {
            _identRedirectScopes.Pop();
            _deferScopes.Pop();
        }
    }

    private void EmitDefersInReverse(IReadOnlyList<EraStmt> defers)
    {
        for (int i = defers.Count - 1; i >= 0; i--)
        {
            var body = defers[i];
            if (body is BlockStmt blk) EmitBlockBody(blk, ScopeKind.Block);
            else EmitStmt(body);
        }
    }

    private List<EraStmt> CollectDefersUpTo(ScopeKind boundary)
    {
        var collected = new List<EraStmt>();
        foreach (var (kind, defers) in _deferScopes)
        {
            for (int i = defers.Count - 1; i >= 0; i--)
            {
                collected.Add(defers[i]);
            }

            if (kind == boundary) break;
        }

        return collected;
    }

    private void EmitStmt(EraStmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt blk:
                WriteLine("do", blk.Span);
                _indent++;
                EmitBlockBody(blk);
                _indent--;
                WriteLine("end");
                break;

            case VarDeclStmt v:
            {
                if (v.IsStatic && _staticSlotMap.TryGetValue(v, out var slot))
                {
                    WriteLine($"if not {slot.InitVar} then", v.Span);
                    _indent++;
                    WriteLine($"{slot.ValVar} = {EmitExpr(v.Initializer)}", v.Span);
                    WriteLine($"{slot.InitVar} = true", v.Span);
                    _indent--;
                    WriteLine("end");
                    if (_identRedirectScopes.Count > 0)
                    {
                        _identRedirectScopes.Peek()[v.Name] = slot.ValVar;
                    }

                    break;
                }

                EmitLocalBinding(v.Name, EmitExpr(v.Initializer), v.IsConst, v.Span);
                break;
            }

            case LuaForNumericStmt lfn:
            {
                string stepPart = lfn.Step is not null ? $", {EmitExpr(lfn.Step)}" : "";
                WriteLine($"for {SafeLuaIdent(lfn.VarName)} = {EmitExpr(lfn.Start)}, {EmitExpr(lfn.Stop)}{stepPart} do", lfn.Span);
                _indent++;
                EmitLoopBody(lfn.Body);
                _indent--;
                WriteLine("end");
                break;
            }

            case LuaForInStmt lfi:
            {
                string vars = string.Join(", ", lfi.VarNames.Select(SafeLuaIdent));
                WriteLine($"for {vars} in {EmitExpr(lfi.Iterator)} do", lfi.Span);
                _indent++;
                EmitLoopBody(lfi.Body);
                _indent--;
                WriteLine("end");
                break;
            }

            case RepeatUntilStmt rep:
            {
                WriteLine("repeat", rep.Span);
                _indent++;
                EmitLoopBody(rep.Body);
                _indent--;
                WriteLine($"until {EmitExpr(rep.Condition)}", rep.Span);
                break;
            }

            case DestructureObjectStmt d:
            {
                string tmp = NextTemp("_obj");
                WriteLine($"local {tmp} = {EmitExpr(d.Initializer)}", d.Span);
                foreach (var name in d.Names)
                {
                    EmitLocalBinding(name, $"{tmp}.{name}", d.IsConst, d.Span);
                }

                break;
            }

            case DestructureArrayStmt d:
            {
                string tmp = NextTemp("_arr");
                WriteLine($"local {tmp} = {EmitExpr(d.Initializer)}", d.Span);
                for (int i = 0; i < d.Names.Count; i++)
                {
                    EmitLocalBinding(d.Names[i], $"{tmp}[{i + 1}]", d.IsConst, d.Span);
                }

                if (d.RestName is not null)
                {
                    EmitLocalBinding(d.RestName, $"__era_slice({tmp}, {d.Names.Count}, nil)", d.IsConst, d.Span);
                }

                break;
            }

            case IfStmt ifStmt:
                EmitIfStmt(ifStmt, isElseIf: false);
                break;

            case WhileStmt w:
                WriteLine($"while {EmitExpr(w.Condition)} do", w.Span);
                _indent++;
                EmitLoopBody(w.Body);
                _indent--;
                WriteLine("end");
                break;

            case ForRangeStmt fr:
            {
                string startVar = NextTemp("_s");
                string endVar = NextTemp("_e");
                string safeVar = SafeLuaIdent(fr.VarName);
                string safeIdx = SafeLuaIdent(fr.IndexVarName);
                WriteLine("do", fr.Span);
                _indent++;
                WriteLine($"local {startVar} = {EmitExpr(fr.Start)}", fr.Span);
                WriteLine($"local {endVar} = {(fr.Inclusive ? EmitExpr(fr.End) : $"({EmitExpr(fr.End)}) - 1")}", fr.Span);
                WriteLine($"local {safeIdx} = 0", fr.Span);
                string loopHeader = fr.Reverse
                    ? $"for {safeVar} = {endVar}, {startVar}, -1 do"
                    : $"for {safeVar} = {startVar}, {endVar}, 1 do";
                WriteLine(loopHeader, fr.Span);
                _indent++;
                EmitLoopBody(fr.Body, onStepEnd: () => WriteLine($"{safeIdx} = {safeIdx} + 1"));
                _indent--;
                WriteLine("end");
                _indent--;
                WriteLine("end");
                break;
            }

            case ForOfStmt f:
            {
                string safeVar = SafeLuaIdent(f.VarName);
                string safeIdx = SafeLuaIdent(f.IndexVarName);
                if (f.Reverse)
                {
                    string arrVar = NextTemp("_rev");
                    string idxVar = NextTemp("_ri");
                    WriteLine("do", f.Span);
                    _indent++;
                    WriteLine($"local {arrVar} = {EmitExpr(f.Iterable)}", f.Span);
                    WriteLine($"for {idxVar} = __era_len({arrVar}), 1, -1 do", f.Span);
                    _indent++;
                    WriteLine($"local {safeIdx} = {idxVar} - 1", f.Span);
                    WriteLine($"local {safeVar} = {arrVar}[{idxVar}]", f.Span);
                    EmitLoopBody(f.Body);
                    _indent--;
                    WriteLine("end");
                    _indent--;
                    WriteLine("end");
                }
                else
                {
                    string idxVar = NextTemp("_i");
                    WriteLine($"for {idxVar}, {safeVar} in __era_iter({EmitExpr(f.Iterable)}) do", f.Span);
                    _indent++;
                    WriteLine($"local {safeIdx} = {idxVar} - 1", f.Span);
                    EmitLoopBody(f.Body);
                    _indent--;
                    WriteLine("end");
                }

                break;
            }

            case DeferStmt defer:
                if (_deferScopes.Count > 0)
                {
                    _deferScopes.Peek().Defers.Add(defer.Body);
                }

                break;

            case UsingStmt u:
            {
                string uVar = NextTemp("_u");
                WriteLine($"local {uVar} = {EmitExpr(u.Target)}", u.Span);
                _usingVarNames[u] = uVar;
                break;
            }

            case ComptimeAssertStmt:
                // 纯编译期校验，0 字节运行期输出
                break;

            case SwitchStmt swStmt:
                EmitSwitchStmt(swStmt);
                break;

            case ThroughStmt th:
                if (_fallthroughVarStack.Count > 0)
                {
                    WriteLine($"{_fallthroughVarStack.Peek()} = true", th.Span);
                }

                break;

            case ReturnStmt ret:
            {
                var defers = CollectDefersUpTo(ScopeKind.Function);
                if (defers.Count == 0)
                {
                    WriteLine(ret.Value is not null ? $"return {EmitExpr(ret.Value)}" : "return", ret.Span);
                }
                else if (ret.Value is not null)
                {
                    string retVar = NextTemp("_ret");
                    WriteLine($"local {retVar} = {EmitExpr(ret.Value)}", ret.Span);
                    foreach (var d in defers)
                    {
                        if (d is BlockStmt blk) EmitBlockBody(blk, ScopeKind.Block);
                        else EmitStmt(d);
                    }

                    WriteLine($"return {retVar}", ret.Span);
                }
                else
                {
                    foreach (var d in defers)
                    {
                        if (d is BlockStmt blk) EmitBlockBody(blk, ScopeKind.Block);
                        else EmitStmt(d);
                    }

                    WriteLine("return", ret.Span);
                }

                break;
            }

            case BreakStmt b:
            {
                var defers = CollectDefersUpTo(ScopeKind.Loop);
                foreach (var d in defers)
                {
                    if (d is BlockStmt blk) EmitBlockBody(blk, ScopeKind.Block);
                    else EmitStmt(d);
                }

                if (_loopControlStack.Count > 0 && _loopControlStack.Peek().Lua51BreakFlag is { } brkFlag)
                {
                    WriteLine($"{brkFlag} = true", b.Span);
                }

                WriteLine("break", b.Span);
                break;
            }

            case ContinueStmt c:
            {
                var defers = CollectDefersUpTo(ScopeKind.Loop);
                foreach (var d in defers)
                {
                    if (d is BlockStmt blk) EmitBlockBody(blk, ScopeKind.Block);
                    else EmitStmt(d);
                }

                if (_options.Target.SupportsNativeContinue())
                {
                    WriteLine("continue", c.Span);
                }
                else if (_loopControlStack.Count > 0)
                {
                    var (contLabel, brkFlag) = _loopControlStack.Peek();
                    if (contLabel is not null)
                    {
                        WriteLine($"goto {contLabel}", c.Span);
                    }
                    else if (brkFlag is not null)
                    {
                        // Lua 5.1：跳出内部 repeat..until true 实现 continue
                        WriteLine("break", c.Span);
                    }
                }

                break;
            }

            case ExprStmt { Expression: AssignExpr assign }:
                EmitAssignStmt(assign);
                break;

            case ExprStmt es:
                if (es.Expression is CallExpr or PipeExpr or NewExpr)
                {
                    WriteLine(EmitExpr(es.Expression), es.Span);
                }
                else
                {
                    WriteLine($"local _ = {EmitExpr(es.Expression)}", es.Span);
                }

                break;
        }
    }

    private void EmitIfStmt(IfStmt ifStmt, bool isElseIf)
    {
        IfStmt? cur = ifStmt;
        bool emitElseIf = isElseIf;
        EraStmt? trailingElse = null;

        while (cur is not null)
        {
            string kw = emitElseIf ? "elseif" : "if";
            WriteLine($"{kw} {EmitExpr(cur.Condition)} then", cur.Span);
            _indent++;
            if (cur.ThenBranch is BlockStmt tb) EmitBlockBody(tb);
            else EmitStmt(cur.ThenBranch);
            _indent--;

            if (cur.ElseBranch is IfStmt nextIf)
            {
                cur = nextIf;
                emitElseIf = true;
            }
            else
            {
                trailingElse = cur.ElseBranch;
                break;
            }
        }

        if (trailingElse is not null)
        {
            WriteLine("else");
            _indent++;
            if (trailingElse is BlockStmt eb) EmitBlockBody(eb);
            else EmitStmt(trailingElse);
            _indent--;
        }

        WriteLine("end");
    }

    private void EmitAssignStmt(AssignExpr assign)
    {
        if (assign is { IsStoryStateWrite: true, Target: IdentExpr state })
        {
            WriteLine($"__era_erk_set({Quote(state.Name)}, {EmitExpr(assign.Value)})", assign.Span);
            return;
        }

        string lhs = EmitExpr(assign.Target);
        string rhs = EmitExpr(assign.Value);

        switch (assign.Operator)
        {
            case "=":
                WriteLine($"{lhs} = {rhs}", assign.Span);
                break;
            case "??=":
                WriteLine($"if {lhs} == nil then {lhs} = {rhs} end", assign.Span);
                break;
            default:
            {
                bool isStrConcat = assign.Operator == "+=" &&
                    (_typeInfo.ExprTypes.GetValueOrDefault(assign.Target, EraType.Any).UnwrapNullable() == EraType.String ||
                     _typeInfo.ExprTypes.GetValueOrDefault(assign.Value, EraType.Any).UnwrapNullable() == EraType.String);

                if (isStrConcat)
                {
                    WriteLine($"{lhs} = __era_str({lhs}) .. __era_str({rhs})", assign.Span);
                }
                else if (_options.Target.SupportsCompoundAssign() && assign.Operator is "+=" or "-=" or "*=" or "/=")
                {
                    WriteLine($"{lhs} {assign.Operator} {rhs}", assign.Span);
                }
                else
                {
                    string op = assign.Operator[..^1];
                    WriteLine($"{lhs} = {lhs} {op} ({rhs})", assign.Span);
                }

                break;
            }
        }
    }

    private void EmitLoopBody(BlockStmt body, Action? onStepEnd = null)
    {
        if (_options.EmitSandboxGuard)
        {
            WriteLine($"__era_tick({body.Span.Line})", body.Span);
        }

        bool hasContinue = ContainsContinue(body.Statements);
        bool endsWithReturn = body.Statements.Count > 0 && body.Statements[^1] is ReturnStmt;
        if (!hasContinue || _options.Target.SupportsNativeContinue())
        {
            _loopControlStack.Push((null, null));
            try
            {
                if (endsWithReturn && onStepEnd is not null)
                {
                    WriteLine("do");
                    _indent++;
                    EmitBlockBody(body, ScopeKind.Loop);
                    _indent--;
                    WriteLine("end");
                }
                else
                {
                    EmitBlockBody(body, ScopeKind.Loop);
                }
            }
            finally
            {
                _loopControlStack.Pop();
            }

            onStepEnd?.Invoke();
            return;
        }

        // 剧本包可在 MoonSharp 上播放。其 goto 跨越循环局部变量会破坏栈，剧本复用结构化循环。
        if (_options.Target.SupportsGoto() && _fileKind != EraFileKind.Kojo)
        {
            string contLabel = NextTemp("__era_cont");
            _loopControlStack.Push((contLabel, null));
            try
            {
                // 始终使用 do ... end 包裹循环体，确保 goto ::cont:: 绝不跨入循环体内 local 作用域，且兼容末尾 return
                WriteLine("do");
                _indent++;
                EmitBlockBody(body, ScopeKind.Loop);
                _indent--;
                WriteLine("end");
            }
            finally
            {
                _loopControlStack.Pop();
            }

            WriteLine($"::{contLabel}::");
            onStepEnd?.Invoke();
            return;
        }

        // Lua 5.1 和跨后端剧本均用 repeat ... until true + 外部 break 标志
        string breakFlag = NextTemp("_brk");
        WriteLine($"local {breakFlag} = false");
        WriteLine("repeat");
        _indent++;
        _loopControlStack.Push((null, breakFlag));
        try
        {
            EmitBlockBody(body, ScopeKind.Loop);
        }
        finally
        {
            _loopControlStack.Pop();
        }

        _indent--;
        WriteLine("until true");
        WriteLine($"if {breakFlag} then break end");
        onStepEnd?.Invoke();
    }

    private static bool ContainsContinue(IReadOnlyList<EraStmt> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is ContinueStmt) return true;
            if (s is BlockStmt b && ContainsContinue(b.Statements)) return true;
            if (s is IfStmt i && (ContainsContinue([i.ThenBranch]) || (i.ElseBranch is not null && ContainsContinue([i.ElseBranch])))) return true;
            if (s is SwitchStmt sw && sw.Cases.Any(c => ContainsContinue(c.Statements))) return true;
        }

        return false;
    }


    private bool TryEmitSwitchStmtDispatchTable(SwitchStmt swStmt, string subVar)
    {
        if (swStmt.Cases.Count < 2) return false;

        SwitchCaseBranch? wildcard = null;
        var entries = new List<(List<string> Keys, SwitchCaseBranch Branch)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        int totalKeys = 0;

        for (int i = 0; i < swStmt.Cases.Count; i++)
        {
            var c = swStmt.Cases[i];
            if (c.Guard is not null) return false;
            if (c.Pattern is WildcardPattern)
            {
                if (i != swStmt.Cases.Count - 1) return false;
                wildcard = c;
                continue;
            }

            if (ContainsControlFlowEscape(c.Statements)) return false;

            var keys = new List<string>();
            if (!TryCollectConstantDispatchKeys(c.Pattern, keys) || keys.Count == 0) return false;
            foreach (string k in keys)
            {
                if (!seenKeys.Add(k)) return false;
            }

            totalKeys += keys.Count;
            entries.Add((keys, c));
        }

        if (totalKeys < SwitchDispatchTableThreshold) return false;

        string dtVar = NextTemp("_dt");
        var sharedFns = new List<(List<string> Keys, string FnName)>();
        foreach (var (keys, branch) in entries)
        {
            if (keys.Count > 1)
            {
                string fnName = NextTemp("_case");
                WriteLine($"local function {fnName}()", branch.Span);
                _indent++;
                EmitBlockBody(new BlockStmt(branch.Statements, branch.Span), ScopeKind.Function);
                _indent--;
                WriteLine("end");
                sharedFns.Add((keys, fnName));
            }
        }

        WriteLine($"local {dtVar} = {{", swStmt.Span);
        _indent++;
        int sharedIdx = 0;
        foreach (var (keys, branch) in entries)
        {
            if (keys.Count > 1)
            {
                var (_, fnName) = sharedFns[sharedIdx++];
                foreach (string k in keys) WriteLine($"[{k}] = {fnName},", branch.Span);
            }
            else
            {
                WriteLine($"[{keys[0]}] = function()", branch.Span);
                _indent++;
                EmitBlockBody(new BlockStmt(branch.Statements, branch.Span), ScopeKind.Function);
                _indent--;
                WriteLine("end,");
            }
        }

        _indent--;
        WriteLine("}");

        string hitFn = NextTemp("_fn");
        WriteLine($"local {hitFn} = {subVar} ~= nil and {dtVar}[{subVar}] or nil", swStmt.Span);
        WriteLine($"if {hitFn} ~= nil then", swStmt.Span);
        _indent++;
        WriteLine($"{hitFn}()", swStmt.Span);
        _indent--;
        if (wildcard is not null)
        {
            WriteLine("else", wildcard.Span);
            _indent++;
            EmitBlockBody(new BlockStmt(wildcard.Statements, wildcard.Span), ScopeKind.Block);
            _indent--;
        }

        WriteLine("end");
        return true;
    }

    private bool TryCollectConstantDispatchKeys(EraPattern pattern, List<string> luaKeys)
    {
        switch (pattern)
        {
            case ConstantPattern c:
                switch (c.Value)
                {
                    case IntLiteralExpr iv:
                        luaKeys.Add(iv.Value.ToString(CultureInfo.InvariantCulture));
                        return true;
                    case FloatLiteralExpr fv when !double.IsNaN(fv.Value) && !double.IsInfinity(fv.Value):
                        luaKeys.Add(fv.Value.ToString("G", CultureInfo.InvariantCulture));
                        return true;
                    case StringLiteralExpr sv:
                        luaKeys.Add(Quote(sv.Value));
                        return true;
                    case BoolLiteralExpr bv:
                        luaKeys.Add(bv.Value ? "true" : "false");
                        return true;
                    default:
                        return false;
                }
            case EnumPattern ep:
                luaKeys.Add($"{SafeLuaIdent(ep.EnumName)}.{ep.MemberName}");
                return true;
            case OrPattern op:
                foreach (var sub in op.Patterns)
                {
                    if (!TryCollectConstantDispatchKeys(sub, luaKeys)) return false;
                }

                return op.Patterns.Count > 0;
            default:
                return false;
        }
    }

    private static bool IsPureNonNullLiteral(EraExpr expr) => expr is
        IntLiteralExpr or FloatLiteralExpr or StringLiteralExpr or BoolLiteralExpr;

    private static bool ContainsControlFlowEscape(IReadOnlyList<EraStmt> stmts)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case ReturnStmt or BreakStmt or ContinueStmt or DeferStmt or ThroughStmt:
                    return true;
                case BlockStmt b when ContainsControlFlowEscape(b.Statements):
                    return true;
                case IfStmt i when ContainsControlFlowEscape([i.ThenBranch]) ||
                                   (i.ElseBranch is not null && ContainsControlFlowEscape([i.ElseBranch])):
                    return true;
                case WhileStmt w when ContainsControlFlowEscape(w.Body.Statements):
                    return true;
                case ForOfStmt f when ContainsControlFlowEscape(f.Body.Statements):
                    return true;
                case ForRangeStmt fr when ContainsControlFlowEscape(fr.Body.Statements):
                    return true;
                case LuaForNumericStmt lf when ContainsControlFlowEscape(lf.Body.Statements):
                    return true;
                case LuaForInStmt lfi when ContainsControlFlowEscape(lfi.Body.Statements):
                    return true;
                case RepeatUntilStmt ru when ContainsControlFlowEscape(ru.Body.Statements):
                    return true;
                case SwitchStmt sw when sw.Cases.Any(c => ContainsControlFlowEscape(c.Statements)):
                    return true;
            }
        }

        return false;
    }

    private void EmitSwitchStmt(SwitchStmt swStmt)
    {
        if (swStmt.Cases.Count == 0) return;

        bool hasThrough = swStmt.Cases.Any(c => ContainsThrough(c.Statements));
        string subVar = NextTemp("_sw");

        WriteLine("do", swStmt.Span);
        _indent++;
        WriteLine($"local {subVar} = {EmitExpr(swStmt.Subject)}", swStmt.Span);

        if (!hasThrough && TryEmitSwitchStmtDispatchTable(swStmt, subVar))
        {
            _indent--;
            WriteLine("end");
            return;
        }

        if (!hasThrough)
        {
            // 无 #through：直接发射零额外标志位的标准 if / elseif / else 链
            for (int i = 0; i < swStmt.Cases.Count; i++)
            {
                var c = swStmt.Cases[i];
                bool isUnconditionalWildcard = c.Pattern is WildcardPattern && c.Guard is null;
                if (isUnconditionalWildcard)
                {
                    if (i > 0) WriteLine("else", c.Span);
                    _indent++;
                    EmitBlockBody(new BlockStmt(c.Statements, c.Span), ScopeKind.Block);
                    _indent--;
                }
                else
                {
                    string patCond = EmitPatternCondition(subVar, c.Pattern);
                    string fullCond = c.Guard is not null ? $"({patCond}) and ({EmitExpr(c.Guard)})" : patCond;
                    WriteLine($"{(i == 0 ? "if" : "elseif")} {fullCond} then", c.Span);
                    _indent++;
                    EmitBlockBody(new BlockStmt(c.Statements, c.Span), ScopeKind.Block);
                    _indent--;
                }
            }

            if (!(swStmt.Cases[0].Pattern is WildcardPattern && swStmt.Cases[0].Guard is null))
            {
                WriteLine("end");
            }
        }
        else
        {
            // 含显式 #through：使用 _m/_f 双标志零 goto 结构化展开（无隐式穿透 + 支持条件 #through）
            string matchedVar = NextTemp("_m");
            string fallVar = NextTemp("_f");
            WriteLine($"local {matchedVar} = false");
            WriteLine($"local {fallVar} = false");

            _fallthroughVarStack.Push(fallVar);
            try
            {
                foreach (var c in swStmt.Cases)
                {
                    bool isUnconditionalWildcard = c.Pattern is WildcardPattern && c.Guard is null;
                    string cond;
                    if (isUnconditionalWildcard)
                    {
                        cond = $"{fallVar} or (not {matchedVar})";
                    }
                    else
                    {
                        string patCond = EmitPatternCondition(subVar, c.Pattern);
                        string fullCond = c.Guard is not null ? $"({patCond}) and ({EmitExpr(c.Guard)})" : patCond;
                        cond = $"{fallVar} or ((not {matchedVar}) and ({fullCond}))";
                    }

                    WriteLine($"if {cond} then", c.Span);
                    _indent++;
                    WriteLine($"{matchedVar} = true");
                    WriteLine($"{fallVar} = false");
                    EmitBlockBody(new BlockStmt(c.Statements, c.Span), ScopeKind.Block);
                    _indent--;
                    WriteLine("end");
                }
            }
            finally
            {
                _fallthroughVarStack.Pop();
            }
        }

        _indent--;
        WriteLine("end");
    }

    private static bool ContainsThrough(IReadOnlyList<EraStmt> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is ThroughStmt) return true;
            if (s is BlockStmt b && ContainsThrough(b.Statements)) return true;
            if (s is IfStmt i && (ContainsThrough([i.ThenBranch]) || (i.ElseBranch is not null && ContainsThrough([i.ElseBranch])))) return true;
        }

        return false;
    }

}
