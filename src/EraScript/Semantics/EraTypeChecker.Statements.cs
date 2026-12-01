using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private void CheckBlock(BlockStmt block, Scope scope, EraType? expectedReturn)
    {
        foreach (var stmt in block.Statements)
        {
            CheckStmt(stmt, scope, expectedReturn);

            // 控制流空安全窄化：if (x is null) return / { return } -> 后续作用域内 x 窄化为非空！
            if (stmt is IfStmt ifNull && AlwaysExits(ifNull.ThenBranch))
            {
                ApplyEarlyReturnNullNarrowing(ifNull.Condition, scope);
            }
        }
    }

    private static bool AlwaysExits(EraStmt stmt) => stmt switch
    {
        ReturnStmt or BreakStmt or ContinueStmt => true,
        BlockStmt { Statements.Count: > 0 } b => AlwaysExits(b.Statements[^1]),
        _ => false,
    };

    private void ApplyEarlyReturnNullNarrowing(EraExpr cond, Scope scope)
    {
        if (cond is IsNullExpr { Negated: false, Target: IdentExpr id })
        {
            var sym = scope.Lookup(id.Name);
            if (sym?.Type is NullableType nt) scope.Define(id.Name, nt.Inner, sym.IsConst);
        }
        else if (cond is BinaryExpr { Operator: "==", Left: IdentExpr eqId, Right: NullLiteralExpr })
        {
            var sym = scope.Lookup(eqId.Name);
            if (sym?.Type is NullableType nt) scope.Define(eqId.Name, nt.Inner, sym.IsConst);
        }
        else if (cond is BinaryExpr { Operator: "||" } orExpr)
        {
            ApplyEarlyReturnNullNarrowing(orExpr.Left, scope);
            ApplyEarlyReturnNullNarrowing(orExpr.Right, scope);
        }
    }

    private void CheckStmt(EraStmt stmt, Scope scope, EraType? expectedReturn)
    {
        switch (stmt)
        {
            case BlockStmt blk:
                CheckBlock(blk, new Scope(scope), expectedReturn);
                break;

            case VarDeclStmt varDecl:
            {
                if (varDecl.IsLuaStyle)
                {
                    Report("ERA401", DiagnosticSeverity.Info,
                        "检测到原生 Lua 风格 'local' 声明（合法但不推荐）；建议优先使用 EraScript 的 'let' / 'const'。", varDecl.Span);
                }

                var initType = CheckExpr(varDecl.Initializer, scope);
                if (varDecl.IsConst && !_suppressDiagnostics && _comptime.TryEvaluate(varDecl.Initializer, out var ctVal))
                {
                    _comptime.RegisterConst(varDecl.Name, ctVal);
                }

                if (varDecl.Type is not null)
                {
                    var declared = ResolveTypeRef(varDecl.Type);
                    if (!initType.IsAssignableTo(declared))
                    {
                        Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{initType}' 赋值给 '{declared}'。", varDecl.Span);
                    }

                    scope.Define(varDecl.Name, declared, varDecl.IsConst);
                }
                else
                {
                    scope.Define(varDecl.Name, initType, varDecl.IsConst);
                    if (initType != EraType.Any)
                    {
                        RecordHint(varDecl.Name, initType, TypeHintKind.Variable, varDecl.Span);
                    }
                }

                break;
            }

            case DestructureObjectStmt destObj:
            {
                var srcType = CheckExpr(destObj.Initializer, scope);
                foreach (var name in destObj.Names)
                {
                    var fieldType = ResolveMemberType(srcType, name, isOptional: false, destObj.Span, emitErrors: false);
                    scope.Define(name, fieldType, destObj.IsConst);
                    if (fieldType != EraType.Any)
                    {
                        RecordHint(name, fieldType, TypeHintKind.Variable, destObj.Span);
                    }
                }

                break;
            }

            case DestructureArrayStmt destArr:
            {
                var srcType = CheckExpr(destArr.Initializer, scope);
                var elemType = srcType is ArrayType at ? at.Element : EraType.Any;
                foreach (var name in destArr.Names)
                {
                    scope.Define(name, elemType, destArr.IsConst);
                    if (elemType != EraType.Any)
                    {
                        RecordHint(name, elemType, TypeHintKind.Variable, destArr.Span);
                    }
                }

                if (destArr.RestName is not null)
                {
                    var restType = new ArrayType(elemType);
                    scope.Define(destArr.RestName, restType, destArr.IsConst);
                    RecordHint(destArr.RestName, restType, TypeHintKind.Variable, destArr.Span);
                }

                break;
            }

            case IfStmt ifStmt:
            {
                // 迭代遍历 if / else if 链，避免超长分支链导致调用栈溢出
                IfStmt? curIf = ifStmt;
                Scope curScope = scope;
                while (curIf is not null)
                {
                    if (curIf.IsLuaStyle)
                    {
                        Report("ERA401", DiagnosticSeverity.Info,
                            "检测到原生 Lua 风格 'if ... then ... end' 语句（合法但不推荐）；建议优先使用 EraScript 的 'if (...) { ... }'。", curIf.Span);
                    }

                    CheckExpr(curIf.Condition, curScope);
                    var thenScope = new Scope(curScope);

                    if (curIf.Condition is IsNullExpr { Negated: true, Target: IdentExpr id })
                    {
                        var sym = curScope.Lookup(id.Name);
                        if (sym?.Type is NullableType nt) thenScope.Define(id.Name, nt.Inner, sym.IsConst);
                    }
                    else if (curIf.Condition is BinaryExpr { Operator: "!=", Left: IdentExpr neqId, Right: NullLiteralExpr })
                    {
                        var sym = curScope.Lookup(neqId.Name);
                        if (sym?.Type is NullableType nt) thenScope.Define(neqId.Name, nt.Inner, sym.IsConst);
                    }

                    CheckStmt(curIf.ThenBranch, thenScope, expectedReturn);

                    if (curIf.ElseBranch is null) break;

                    var elseScope = new Scope(curScope);
                    if (curIf.Condition is IsNullExpr { Negated: false, Target: IdentExpr nullId })
                    {
                        var sym = curScope.Lookup(nullId.Name);
                        if (sym?.Type is NullableType nt) elseScope.Define(nullId.Name, nt.Inner, sym.IsConst);
                    }
                    else if (curIf.Condition is BinaryExpr { Operator: "==", Left: IdentExpr eqId, Right: NullLiteralExpr })
                    {
                        var sym = curScope.Lookup(eqId.Name);
                        if (sym?.Type is NullableType nt) elseScope.Define(eqId.Name, nt.Inner, sym.IsConst);
                    }

                    if (curIf.ElseBranch is IfStmt nextIf)
                    {
                        curIf = nextIf;
                        curScope = elseScope;
                    }
                    else
                    {
                        CheckStmt(curIf.ElseBranch, elseScope, expectedReturn);
                        break;
                    }
                }

                break;
            }

            case WhileStmt w:
                if (w.IsLuaStyle)
                {
                    Report("ERA401", DiagnosticSeverity.Info,
                        "检测到原生 Lua 风格 'while ... do ... end' 循环（合法但不推荐）；建议优先使用 EraScript 的 'while (...) { ... }'。", w.Span);
                }

                CheckExpr(w.Condition, scope);
                CheckBlock(w.Body, new Scope(scope), expectedReturn);
                break;

            case ForRangeStmt fr:
            {
                CheckExpr(fr.Start, scope);
                CheckExpr(fr.End, scope);
                var loopScope = new Scope(scope);
                loopScope.Define(fr.VarName, EraType.Int);
                loopScope.Define(fr.IndexVarName, EraType.Int);
                CheckBlock(fr.Body, loopScope, expectedReturn);
                break;
            }

            case ForOfStmt f:
            {
                var iterType = CheckExpr(f.Iterable, scope);
                var elemType = iterType is ArrayType at ? at.Element : EraType.Any;
                var loopScope = new Scope(scope);
                loopScope.Define(f.VarName, elemType);
                loopScope.Define(f.IndexVarName, EraType.Int);
                CheckBlock(f.Body, loopScope, expectedReturn);
                break;
            }

            case LuaForNumericStmt lfn:
            {
                Report("ERA401", DiagnosticSeverity.Info,
                    "检测到原生 Lua 风格数值循环（合法但不推荐）；建议改用 EraScript 语法 'for (i of start..=stop) { ... }'。", lfn.Span);
                var st = CheckExpr(lfn.Start, scope);
                var en = CheckExpr(lfn.Stop, scope);
                var sp = lfn.Step is not null ? CheckExpr(lfn.Step, scope) : EraType.Int;
                var varType = (st == EraType.Float || en == EraType.Float || sp == EraType.Float) ? EraType.Float : EraType.Int;
                var loopScope = new Scope(scope);
                loopScope.Define(lfn.VarName, varType);
                CheckBlock(lfn.Body, loopScope, expectedReturn);
                break;
            }

            case LuaForInStmt lfi:
            {
                Report("ERA401", DiagnosticSeverity.Info,
                    "检测到原生 Lua 风格 'for ... in' 循环（合法但不推荐）；建议改用 EraScript 语法 'for (item of items) { ... }'。", lfi.Span);
                CheckExpr(lfi.Iterator, scope);
                var loopScope = new Scope(scope);
                foreach (var v in lfi.VarNames)
                {
                    loopScope.Define(v, EraType.Any);
                }

                CheckBlock(lfi.Body, loopScope, expectedReturn);
                break;
            }

            case RepeatUntilStmt rep:
            {
                Report("ERA401", DiagnosticSeverity.Info,
                    "检测到原生 Lua 风格 'repeat ... until' 循环（合法但不推荐）；建议改用 EraScript 语法 'while (...) { ... }'。", rep.Span);
                var repScope = new Scope(scope);
                CheckBlock(rep.Body, repScope, expectedReturn);
                CheckExpr(rep.Condition, repScope);
                break;
            }

            case DeferStmt defer:
                CheckStmt(defer.Body, scope, expectedReturn);
                break;

            case UsingStmt u:
            {
                var targetType = CheckExpr(u.Target, scope).UnwrapNullable();
                scope.Usings.Add((u, targetType));
                break;
            }

            case ComptimeAssertStmt ca:
            {
                CheckExpr(ca.Condition, scope);
                if (!_suppressDiagnostics)
                {
                    if (!_comptime.TryEvaluate(ca.Condition, out var val))
                    {
                        Report("ERA211", DiagnosticSeverity.Error, "#assert 条件必须是编译期可求值表达式。", ca.Span);
                    }
                    else if (!ComptimeEvaluator.ToBool(val))
                    {
                        string msg = string.IsNullOrEmpty(ca.Message) ? "条件为假" : ca.Message!;
                        Report("ERA210", DiagnosticSeverity.Error, $"编译期断言失败: {msg}", ca.Span);
                    }
                }

                break;
            }

            case SwitchStmt swStmt:
            {
                var subjectType = CheckExpr(swStmt.Subject, scope);
                _switchStmtDepth++;
                try
                {
                    foreach (var c in swStmt.Cases)
                    {
                        CheckPattern(c.Pattern, scope);
                        if (c.Guard is not null) CheckExpr(c.Guard, scope);
                        var caseScope = new Scope(scope);
                        foreach (var s in c.Statements)
                        {
                            CheckStmt(s, caseScope, expectedReturn);
                        }
                    }
                }
                finally
                {
                    _switchStmtDepth--;
                }

                CheckSwitchExhaustiveness(
                    subjectType,
                    swStmt.IsComplete,
                    swStmt.Cases.Select(c => (c.Pattern, c.Guard)),
                    warnMissingWildcard: false,
                    swStmt.Span);
                break;
            }

            case ThroughStmt th:
                if (_switchStmtDepth <= 0)
                {
                    Report("ERA213", DiagnosticSeverity.Error, "#through 只能在 switch 语句的 case 分支内使用。", th.Span);
                }

                break;

            case ReturnStmt ret:
            {
                var actual = ret.Value is not null ? CheckExpr(ret.Value, scope) : EraType.Void;
                if (_returnTypeCollectors.Count > 0)
                {
                    _returnTypeCollectors.Peek().Add(actual);
                }

                if (expectedReturn is not null && expectedReturn != EraType.Void && !actual.IsAssignableTo(expectedReturn))
                {
                    Report("ERA204", DiagnosticSeverity.Error, $"返回值类型 '{actual}' 与声明的返回类型 '{expectedReturn}' 不匹配。", ret.Span);
                }

                break;
            }

            case ExprStmt es:
                CheckExpr(es.Expression, scope);
                break;
        }
    }


    private void CheckPattern(EraPattern pattern, Scope scope)
    {
        switch (pattern)
        {
            case ConstantPattern c:
                CheckExpr(c.Value, scope);
                break;
            case RelationalPattern r:
                CheckExpr(r.Value, scope);
                break;
            case RangePattern rp:
                CheckExpr(rp.Start, scope);
                CheckExpr(rp.End, scope);
                break;
            case EnumPattern ep:
                if (!_enums.TryGetValue(ep.EnumName, out var en))
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"未找到枚举类型 '{ep.EnumName}'。", ep.Span);
                }
                else if (!en.Members.ContainsKey(ep.MemberName))
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"枚举 '{ep.EnumName}' 不存在成员 '{ep.MemberName}'。", ep.Span);
                }

                break;
            case OrPattern op:
                foreach (var sub in op.Patterns) CheckPattern(sub, scope);
                break;
            case PropertyPattern pp:
                foreach (var e in pp.Entries) CheckPattern(e.Pattern, scope);
                break;
        }
    }

    private void CheckSwitchExhaustiveness(
        EraType subjectType,
        bool isComplete,
        IEnumerable<(EraPattern Pattern, EraExpr? Guard)> branches,
        bool warnMissingWildcard,
        SourceSpan span)
    {
        bool hasWildcard = false;
        var coveredEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        var unwrapped = subjectType.UnwrapNullable();

        void Collect(EraPattern pat)
        {
            switch (pat)
            {
                case WildcardPattern:
                    hasWildcard = true;
                    break;
                case EnumPattern ep when unwrapped is EnumType et && ep.EnumName == et.Name:
                    coveredEnumMembers.Add(ep.MemberName);
                    break;
                case OrPattern op:
                    foreach (var p in op.Patterns) Collect(p);
                    break;
            }
        }

        foreach (var (pat, guard) in branches)
        {
            if (guard is null) Collect(pat);
        }

        if (unwrapped is EnumType enumType)
        {
            var missing = enumType.Members.Keys.Where(m => !coveredEnumMembers.Contains(m)).ToList();
            if (isComplete && !hasWildcard && missing.Count > 0)
            {
                Report("ERA212", DiagnosticSeverity.Error,
                    $"#complete 匹配未覆盖枚举 '{enumType.Name}' 的成员: {string.Join(", ", missing)}。", span);
                return;
            }

            if (missing.Count == 0)
            {
                return;
            }
        }
        else if (isComplete)
        {
            Report("ERA212", DiagnosticSeverity.Error, $"#complete 仅支持用于枚举类型（当前类型为 '{subjectType}'）。", span);
            return;
        }

        if (warnMissingWildcard && !hasWildcard)
        {
            Report("ERA208", DiagnosticSeverity.Warning, "switch 表达式缺少通配分支 '_'，可能导致未匹配返回 null。", span);
        }
    }

}
