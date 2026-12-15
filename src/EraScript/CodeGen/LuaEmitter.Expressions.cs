using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.CodeGen;

public sealed partial class LuaEmitter
{
    private string EmitExpr(EraExpr expr) => expr switch
    {
        IntLiteralExpr i => i.Value.ToString(CultureInfo.InvariantCulture),
        FloatLiteralExpr f => f.Value.ToString("R", CultureInfo.InvariantCulture),
        BoolLiteralExpr b => b.Value ? "true" : "false",
        EventTagCheckExpr check => EmitEventTagCheck(check.Tags),
        StringLiteralExpr s => Quote(s.Value),
        NullLiteralExpr => "nil",
        ThisExpr => "self",
        IdentExpr id => _typeInfo.UsingBindings.TryGetValue(id, out var ub) && _usingVarNames.TryGetValue(ub.Source, out var uVar)
            ? $"{uVar}.{SafeLuaIdent(id.Name)}"
            : ResolveIdent(id.Name),
        ComptimeRunExpr run => _typeInfo.ComptimeValues.TryGetValue(run, out var cv)
            ? EmitComptimeValue(cv)
            : EmitExpr(run.Expression),
        TemplateStringExpr tpl => EmitTemplateString(tpl),
        ArrayLiteralExpr arr => EmitArrayLiteral(arr),
        ObjectLiteralExpr obj => EmitObjectLiteral(obj),
        ListCompExpr comp => EmitListComp(comp),
        UnaryExpr u => u.Operator switch
        {
            "!" => $"(not {EmitExpr(u.Operand)})",
            "#" => $"(#{EmitExpr(u.Operand)})",
            _ => $"(-{EmitExpr(u.Operand)})",
        },
        BinaryExpr b => EmitBinary(b),
        ChainedComparisonExpr cc => EmitChainedComparison(cc),
        InExpr inExpr => EmitInExpr(inExpr),
        IsNullExpr isNull => isNull.Negated ? $"({EmitExpr(isNull.Target)} ~= nil)" : $"({EmitExpr(isNull.Target)} == nil)",
        PipeExpr pipe => EmitPipe(pipe),
        AssignExpr assign => $"(function() {EmitExpr(assign.Target)} = {EmitExpr(assign.Value)}; return {EmitExpr(assign.Target)} end)()",
        ConditionalExpr c => _options.Target.SupportsIfExpression()
            ? $"(if {EmitExpr(c.Condition)} then {EmitExpr(c.WhenTrue)} else {EmitExpr(c.WhenFalse)})"
            : $"(function() if {EmitExpr(c.Condition)} then return {EmitExpr(c.WhenTrue)} else return {EmitExpr(c.WhenFalse)} end end)()",
        IfExpr ie => EmitIfExpr(ie),
        SwitchExpr sw => EmitSwitchExpr(sw),
        WithCopyExpr wc => EmitWithCopy(wc),
        MemberExpr mem => EmitMember(mem, isCallTarget: false),
        IndexExpr idx => EmitIndex(idx),
        SliceExpr slice => $"__era_slice({EmitExpr(slice.Target)}, {(slice.Start is not null ? EmitExpr(slice.Start) : "0")}, {(slice.End is not null ? EmitExpr(slice.End) : "nil")})",
        CallExpr call => EmitCall(call),
        NewExpr n => $"{n.TypeName}.new({EmitCallArgs(n.Arguments)})",
        ArrowFnExpr arrow => EmitArrow(arrow),
        _ => "nil",
    };

    private string EmitTemplateString(TemplateStringExpr tpl)
    {
        if (tpl.Parts.Count == 0) return "\"\"";
        // 静态文案只在发射时展开。翻译提取保留引用，Lua 只接收合并并转义过的字面量。
        var parts = new List<string>();
        var literal = new StringBuilder();
        foreach (var part in tpl.Parts)
        {
            if (part.IsExpression && part.Expression is { } expression)
            {
                FlushLiteral();
                parts.Add($"__era_str({EmitExpr(expression)})");
            }
            else if (part.TextReference is { } reference) literal.Append(_kojoTexts![reference.Key]);
            else literal.Append(part.RawText);
        }
        FlushLiteral();
        return parts.Count == 0 ? "\"\"" : $"({string.Join(" .. ", parts)})";

        void FlushLiteral()
        {
            if (literal.Length == 0) return;
            parts.Add(Quote(literal.ToString()));
            literal.Clear();
        }
    }

    private string EmitArrayLiteral(ArrayLiteralExpr arr)
    {
        if (!arr.Elements.Any(e => e.IsSpread))
        {
            return $"{{ {string.Join(", ", arr.Elements.Select(e => EmitExpr(e.Expression)))} }}";
        }

        var parts = arr.Elements.Select(e => e.IsSpread
            ? $"{{ __spread = true, value = {EmitExpr(e.Expression)} }}"
            : $"{{ __spread = false, value = {EmitExpr(e.Expression)} }}");
        return $"__era_spread_array({{ {string.Join(", ", parts)} }})";
    }

    private string EmitObjectLiteral(ObjectLiteralExpr obj)
    {
        string fields = EmitObjectEntries(obj.Entries);
        // 保留连续的选项下标。关闭时不求值文案插值、条件或锁定原因。
        return obj.ChoiceTags.Count == 0 ? fields
            : $"({EmitEventTagCheck(obj.ChoiceTags)} and {fields} or {{ when = false }})";
    }

    private string EmitObjectEntries(IReadOnlyList<ObjectEntry> entries)
    {
        if (!entries.Any(e => e.IsSpread))
        {
            var pairs = entries.Select(e => $"[{Quote(e.Key!)}] = {EmitExpr(e.Value)}");
            return $"{{ {string.Join(", ", pairs)} }}";
        }

        var items = entries.Select(e => e.IsSpread
            ? $"{{ __spread = true, value = {EmitExpr(e.Value)} }}"
            : $"{{ __spread = false, key = {Quote(e.Key!)}, value = {EmitExpr(e.Value)} }}");
        return $"__era_spread_obj({{ {string.Join(", ", items)} }})";
    }

    private string EmitListComp(ListCompExpr comp)
    {
        string resVar = NextTemp("_list");
        string condOpen = comp.Condition is not null ? $"if {EmitExpr(comp.Condition)} then " : "";
        string condClose = comp.Condition is not null ? " end" : "";
        return $"(function() local {resVar} = {{}} for _, {comp.VarName} in __era_iter({EmitExpr(comp.Iterable)}) do {condOpen}{resVar}[#{resVar} + 1] = {EmitExpr(comp.Projection)}{condClose} end return {resVar} end)()";
    }

    private static string EmitEventTagCheck(IReadOnlyList<string> tags) =>
        $"__era_tags_enabled({string.Join(", ", tags.Select(Quote))})";

    private string EmitBinary(BinaryExpr b)
    {
        if (b.Operator == "??")
        {
            return $"__era_coalesce({EmitExpr(b.Left)}, {EmitExpr(b.Right)})";
        }

        if (b.Operator == "+")
        {
            bool isStr = (_typeInfo.ExprTypes.TryGetValue(b.Left, out var lt) && lt == EraType.String) ||
                         (_typeInfo.ExprTypes.TryGetValue(b.Right, out var rt) && rt == EraType.String);
            if (isStr) return $"(__era_str({EmitExpr(b.Left)}) .. __era_str({EmitExpr(b.Right)}))";
        }

        string luaOp = b.Operator switch
        {
            "!=" => "~=",
            "&&" => "and",
            "||" => "or",
            _ => b.Operator,
        };
        return $"({EmitExpr(b.Left)} {luaOp} {EmitExpr(b.Right)})";
    }

    private string EmitChainedComparison(ChainedComparisonExpr cc)
    {
        // 自动暂存中间操作数，保证仅求值一次
        var sb = new StringBuilder("(function() ");
        var vars = new string[cc.Operands.Count];
        for (int i = 0; i < cc.Operands.Count; i++)
        {
            if (i == 0 || i == cc.Operands.Count - 1)
            {
                vars[i] = EmitExpr(cc.Operands[i]);
            }
            else
            {
                vars[i] = NextTemp("_cmp");
                sb.Append($"local {vars[i]} = {EmitExpr(cc.Operands[i])}; ");
            }
        }

        sb.Append("return ");
        for (int i = 0; i < cc.Operators.Count; i++)
        {
            if (i > 0) sb.Append(" and ");
            sb.Append($"({vars[i]} {cc.Operators[i]} {vars[i + 1]})");
        }

        sb.Append(" end)()");
        return sb.ToString();
    }

    private string EmitInExpr(InExpr inExpr)
    {
        // 优化：右侧是纯常量数组字面量时静态展开为 == or ==（零临时表分配！）
        if (inExpr.Collection is ArrayLiteralExpr arr && arr.Elements.Count > 0 && arr.Elements.All(e => !e.IsSpread))
        {
            string itemVar = NextTemp("_in");
            var checks = arr.Elements.Select(e => $"{itemVar} == {EmitExpr(e.Expression)}");
            string joined = string.Join(" or ", checks);
            string expr = inExpr.Negated ? $"not ({joined})" : $"({joined})";
            return $"(function() local {itemVar} = {EmitExpr(inExpr.Item)}; return {expr} end)()";
        }

        string call = $"__era_in({EmitExpr(inExpr.Item)}, {EmitExpr(inExpr.Collection)})";
        return inExpr.Negated ? $"(not {call})" : call;
    }

    private string EmitPipe(PipeExpr pipe)
    {
        string inputLua = EmitExpr(pipe.Input);

        // 支持常用管道集合动词：xs |> filter(fn) |> sort_by(fn) |> take(n)
        if (pipe.Target is CallExpr call)
        {
            if (call.Callee is IdentExpr { Name: "filter" or "map" or "find" or "some" or "every" or "sort_by" or "take" } helper)
            {
                string extra = call.Arguments.Count > 0 ? $", {EmitCallArgs(call.Arguments)}" : "";
                return $"__era_{helper.Name}({inputLua}{extra})";
            }

            string args = call.Arguments.Count > 0 ? $"{inputLua}, {EmitCallArgs(call.Arguments)}" : inputLua;
            return $"{EmitExpr(call.Callee)}({args})";
        }

        return $"({EmitExpr(pipe.Target)})({inputLua})";
    }

    private string EmitIfExpr(IfExpr ie)
    {
        string EmitBranch(BlockStmt blk)
        {
            if (blk.Statements.Count == 1 && blk.Statements[0] is ExprStmt es)
            {
                return $"return {EmitExpr(es.Expression)}";
            }

            var sub = CreateSubEmitter();
            for (int i = 0; i < blk.Statements.Count; i++)
            {
                if (i == blk.Statements.Count - 1 && blk.Statements[i] is ExprStmt last)
                {
                    sub.WriteLine($"return {sub.EmitExpr(last.Expression)}");
                }
                else
                {
                    sub.EmitStmt(blk.Statements[i]);
                }
            }

            _tempCounter = sub._tempCounter;
            return sub._sb.ToString().Trim();
        }

        return $"(function() if {EmitExpr(ie.Condition)} then {EmitBranch(ie.ThenBranch)} else {EmitBranch(ie.ElseBranch)} end end)()";
    }

    private const int SwitchDispatchTableThreshold = 4;

    private string EmitSwitchExpr(SwitchExpr sw)
    {
        if (TryEmitSwitchExprDispatchTable(sw, out string tableCode))
        {
            return tableCode;
        }

        string subVar = NextTemp("_sw");
        var sb = new StringBuilder($"(function() local {subVar} = {EmitExpr(sw.Subject)}; ");
        for (int i = 0; i < sw.Arms.Count; i++)
        {
            var arm = sw.Arms[i];
            string patCond = EmitPatternCondition(subVar, arm.Pattern);
            string fullCond = arm.Guard is not null ? $"({patCond}) and ({EmitExpr(arm.Guard)})" : patCond;

            if (arm.Pattern is WildcardPattern && arm.Guard is null)
            {
                sb.Append(i == 0 ? $"return {EmitExpr(arm.Result)} " : $"else return {EmitExpr(arm.Result)} ");
            }
            else
            {
                sb.Append(i == 0 ? $"if {fullCond} then return {EmitExpr(arm.Result)} " : $"elseif {fullCond} then return {EmitExpr(arm.Result)} ");
            }
        }

        if (sw.Arms.Count > 0 && !(sw.Arms[0].Pattern is WildcardPattern && sw.Arms[0].Guard is null))
        {
            sb.Append("end ");
        }

        sb.Append("return nil end)()");
        return sb.ToString();
    }

    private bool TryEmitSwitchExprDispatchTable(SwitchExpr sw, out string luaCode)
    {
        luaCode = "";
        if (sw.Arms.Count < 2) return false;

        SwitchArm? wildcard = null;
        var entries = new List<(List<string> Keys, EraExpr Result)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        int totalKeys = 0;
        bool allPureNonNullLiterals = true;

        for (int i = 0; i < sw.Arms.Count; i++)
        {
            var arm = sw.Arms[i];
            if (arm.Guard is not null) return false;
            if (arm.Pattern is WildcardPattern)
            {
                if (i != sw.Arms.Count - 1) return false;
                wildcard = arm;
                continue;
            }

            var keys = new List<string>();
            if (!TryCollectConstantDispatchKeys(arm.Pattern, keys) || keys.Count == 0) return false;
            foreach (string k in keys)
            {
                if (!seenKeys.Add(k)) return false;
            }

            totalKeys += keys.Count;
            if (!IsPureNonNullLiteral(arm.Result)) allPureNonNullLiterals = false;
            entries.Add((keys, arm.Result));
        }

        if (totalKeys < SwitchDispatchTableThreshold) return false;

        string subVar = NextTemp("_sw");
        string dtVar = NextTemp("_dt");
        string fallback = wildcard is not null ? EmitExpr(wildcard.Result) : "nil";

        if (allPureNonNullLiterals)
        {
            var pairs = new List<string>(totalKeys);
            foreach (var (keys, res) in entries)
            {
                string valLua = EmitExpr(res);
                foreach (string k in keys) pairs.Add($"[{k}] = {valLua}");
            }

            string hitVar = NextTemp("_hit");
            luaCode = $"(function() local {subVar} = {EmitExpr(sw.Subject)}; if {subVar} ~= nil then local {dtVar} = {{ {string.Join(", ", pairs)} }}; local {hitVar} = {dtVar}[{subVar}]; if {hitVar} ~= nil then return {hitVar} end end; return {fallback} end)()";
            return true;
        }

        var sb = new StringBuilder($"(function() local {subVar} = {EmitExpr(sw.Subject)}; if {subVar} ~= nil then ");
        var tableEntries = new List<string>(totalKeys);
        foreach (var (keys, res) in entries)
        {
            string valLua = EmitExpr(res);
            if (keys.Count == 1)
            {
                tableEntries.Add($"[{keys[0]}] = function() return {valLua} end");
            }
            else
            {
                string armFn = NextTemp("_arm");
                sb.Append($"local {armFn} = function() return {valLua} end; ");
                foreach (string k in keys) tableEntries.Add($"[{k}] = {armFn}");
            }
        }

        string fnVar = NextTemp("_fn");
        sb.Append($"local {dtVar} = {{ {string.Join(", ", tableEntries)} }}; ");
        sb.Append($"local {fnVar} = {dtVar}[{subVar}]; if {fnVar} ~= nil then return {fnVar}() end end; return {fallback} end)()");
        luaCode = sb.ToString();
        return true;
    }


    private string EmitPatternCondition(string subjectExpr, EraPattern pattern) => pattern switch
    {
        WildcardPattern => "true",
        ConstantPattern c => $"({subjectExpr} == {EmitExpr(c.Value)})",
        RelationalPattern r => $"({subjectExpr} ~= nil and {subjectExpr} {r.Operator} {EmitExpr(r.Value)})",
        RangePattern rp => $"({subjectExpr} ~= nil and {subjectExpr} >= {EmitExpr(rp.Start)} and {subjectExpr} {(rp.Inclusive ? "<=" : "<")} {EmitExpr(rp.End)})",
        EnumPattern ep => $"({subjectExpr} == {ep.EnumName}.{ep.MemberName})",
        OrPattern op => $"({string.Join(" or ", op.Patterns.Select(p => EmitPatternCondition(subjectExpr, p)))})",
        PropertyPattern pp => pp.Entries.Count == 0
            ? $"({subjectExpr} ~= nil)"
            : $"({subjectExpr} ~= nil and {string.Join(" and ", pp.Entries.Select(e => EmitPatternCondition($"{subjectExpr}.{e.PropertyName}", e.Pattern)))})",
        _ => "false",
    };

    private string EmitIndex(IndexExpr idx)
    {
        if (idx.FromEnd)
        {
            return $"__era_index_end({EmitExpr(idx.Target)}, {EmitExpr(idx.Index)})";
        }

        bool isDirectKey = idx.Index is StringLiteralExpr or TemplateStringExpr ||
                           (_typeInfo.ExprTypes.TryGetValue(idx.Index, out var kt) && kt == EraType.String) ||
                           (_typeInfo.ExprTypes.TryGetValue(idx.Target, out var tt) && tt.UnwrapNullable() is MapType or ObjectShapeType);

        string targetLua = idx.Target is IdentExpr or MemberExpr or IndexExpr or CallExpr
            ? EmitExpr(idx.Target)
            : $"({EmitExpr(idx.Target)})";

        return isDirectKey
            ? $"{targetLua}[{EmitExpr(idx.Index)}]"
            : $"{targetLua}[({EmitExpr(idx.Index)}) + 1]";
    }

    private string EmitWithCopy(WithCopyExpr wc) =>
        $"__era_with({EmitExpr(wc.Source)}, {EmitObjectEntries(wc.Overrides)})";

    private string EmitMember(MemberExpr mem, bool isCallTarget)
    {
        if (mem.IsOptional)
        {
            return $"__era_opt({EmitExpr(mem.Target)}, {Quote(mem.MemberName)})";
        }

        var targetType = _typeInfo.ExprTypes.GetValueOrDefault(mem.Target, EraType.Any).UnwrapNullable();

        // 数组/字符串 .length（若 ClassType / HostObjectType 自身显式声明了 length 成员如 StringBuilder.length，则走正常成员读取）
        bool hasExplicitLength =
            (targetType is ClassType clsLen && clsLen.Members.ContainsKey("length")) ||
            (targetType is HostObjectType hostLen && hostLen.Members.ContainsKey("length"));
        if (mem.MemberName == "length" && !hasExplicitLength)
        {
            if (targetType == EraType.String) return $"Str.len({EmitExpr(mem.Target)})";
            if (targetType is ArrayType) return $"(#({EmitExpr(mem.Target)}))";
            return $"__era_len({EmitExpr(mem.Target)})";
        }

        // Class 计算属性 getter 与脱离调用点的方法自动绑定 this
        if (targetType is ClassType cls && cls.Members.TryGetValue(mem.MemberName, out var info))
        {
            if (info.IsPropertyGetter)
            {
                return info.IsStatic
                    ? $"{cls.Name}.__get_{mem.MemberName}()"
                    : $"{EmitExpr(mem.Target)}:__get_{mem.MemberName}()";
            }

            if (info.IsMethod && !info.IsStatic && !isCallTarget)
            {
                // 脱离调用点传递方法时自动绑定 this，彻底修掉 JS 的 this 丢失坑！
                string recv = NextTemp("_recv");
                return $"(function() local {recv} = {EmitExpr(mem.Target)}; return function(...) return {recv}:{mem.MemberName}(...) end end)()";
            }
        }

        string luaMember = SafeLuaIdent(mem.MemberName);
        return luaMember == mem.MemberName
            ? $"{EmitExpr(mem.Target)}.{mem.MemberName}"
            : $"{EmitExpr(mem.Target)}[{Quote(mem.MemberName)}]";
    }

    private string EmitCall(CallExpr call)
    {
        if (_typeInfo.FragmentArguments.TryGetValue(call, out var bound))
            return $"{EmitExpr(call.Callee)}({EmitCallArgs(bound)})";
        if (call.IsKojoChoice) return EmitKojoChoice(call);
        // 原生 Lua 冒号调用 obj:method(args) 直接保持冒号调用语义
        if (call.IsColonCall && call.Callee is MemberExpr { IsOptional: false } colonMem)
        {
            return $"{EmitExpr(colonMem.Target)}:{SafeLuaIdent(colonMem.MemberName)}({EmitCallArgs(call.Arguments)})";
        }

        // 数组链式方法：arr.filter(fn) / arr.map(fn) / arr.push(x) 等
        if (call.Callee is MemberExpr { IsOptional: false } mem)
        {
            var recvType = _typeInfo.ExprTypes.GetValueOrDefault(mem.Target, EraType.Any).UnwrapNullable();

            if (recvType is ArrayType && mem.MemberName is "push" or "filter" or "map" or "find" or "some" or "every" or "count" or "sort_by")
            {
                string extra = call.Arguments.Count > 0 ? $", {EmitCallArgs(call.Arguments)}" : "";
                return $"__era_{mem.MemberName}({EmitExpr(mem.Target)}{extra})";
            }

            // Class / Interface / Result / 带约束泛型参数实例方法：直接发射零闭包分配的 Lua 元表方法调用 obj:method(...)
            var effectiveRecv = recvType is TypeParamType { Constraint: not null } tpRecv ? tpRecv.Constraint : recvType;
            if ((effectiveRecv is ClassType cls && cls.Members.TryGetValue(mem.MemberName, out var info) && info.IsMethod && !info.IsStatic) ||
                (effectiveRecv is InterfaceType iface && iface.Methods.ContainsKey(mem.MemberName)) ||
                (effectiveRecv is ResultType && mem.MemberName is "unwrap" or "unwrap_or" or "map" or "map_err" or "and_then"))
            {
                return $"{EmitExpr(mem.Target)}:{mem.MemberName}({EmitCallArgs(call.Arguments)})";
            }

            // 角色表情直呼：dmg.smile("...", opts) -> __era_say(dmg, "smile", "...", opts)
            if (recvType is HostObjectType { IsCharacter: true } host &&
                host.AllowedExpressions is not null &&
                host.AllowedExpressions.Contains(mem.MemberName))
            {
                string extra = call.Arguments.Count > 0 ? $", {EmitCallArgs(call.Arguments)}" : "";
                return $"__era_say({EmitExpr(mem.Target)}, {Quote(mem.MemberName)}{extra})";
            }
        }

        // using dmg; smile("...") -> __era_say(_u_1, "smile", "...")
        if (call.Callee is IdentExpr uIdent &&
            _typeInfo.UsingBindings.TryGetValue(uIdent, out var uBinding) &&
            uBinding.IsCharacterExpression &&
            _usingVarNames.TryGetValue(uBinding.Source, out var uTargetVar))
        {
            string extra = call.Arguments.Count > 0 ? $", {EmitCallArgs(call.Arguments)}" : "";
            return $"__era_say({uTargetVar}, {Quote(uIdent.Name)}{extra})";
        }

        if (call.IsOptional)
        {
            string extra = call.Arguments.Count > 0 ? $", {EmitCallArgs(call.Arguments)}" : "";
            return $"__era_opt_call({EmitExpr(call.Callee)}{extra})";
        }

        return $"{EmitExpr(call.Callee)}({EmitCallArgs(call.Arguments)})";
    }

    private string EmitCallArgs(IReadOnlyList<EraCallArg> args)
    {
        if (args.Count == 0) return "";

        // 若全部为命名参数（如 start_duel(mode: mode, opponent: kaiba)），自动打包为一张命名选项表
        if (args.All(a => a.Name is not null))
        {
            var pairs = args.Select(a => $"{a.Name} = {EmitExpr(a.Value)}");
            return $"{{ {string.Join(", ", pairs)} }}";
        }

        return string.Join(", ", args.Select(a => EmitExpr(a.Value)));
    }

    private string EmitArrow(ArrowFnExpr arrow)
    {
        string ps = EmitParamList(arrow.Parameters);
        bool hasDefaultsOrRest = arrow.Parameters.Any(p => p.DefaultValue is not null || p.IsParams);
        if (arrow.ExpressionBody is not null && !hasDefaultsOrRest)
        {
            _identRedirectScopes.Push(new Dictionary<string, string>(StringComparer.Ordinal));
            try
            {
                foreach (var p in arrow.Parameters) _identRedirectScopes.Peek()[p.Name] = SafeLuaIdent(p.Name);
                return $"function({ps}) return {EmitExpr(arrow.ExpressionBody)} end";
            }
            finally
            {
                _identRedirectScopes.Pop();
            }
        }

        var sub = CreateSubEmitter();
        if (arrow.ExpressionBody is not null)
        {
            var body = new BlockStmt([new ReturnStmt(arrow.ExpressionBody, arrow.ExpressionBody.Span)], arrow.Span);
            sub.EmitFunctionBodyWithLocalTracking(arrow.Parameters, body, arrow.Span, emitSandboxTick: _options.EmitSandboxGuard);
        }
        else
        {
            sub.EmitFunctionBodyWithLocalTracking(arrow.Parameters, arrow.BlockBody!, arrow.Span, emitSandboxTick: _options.EmitSandboxGuard);
        }

        _tempCounter = sub._tempCounter;
        return $"function({ps})\n{sub._sb}end";
    }

}
