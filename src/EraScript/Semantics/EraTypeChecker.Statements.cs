using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private void CheckStmt(EraStmt stmt, Scope scope, StatementContext context)
    {
        switch (stmt)
        {
            case BlockStmt blk:
                CheckBlock(blk, new Scope(scope), context);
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

            case IfStmt branch:
                CheckIfStatement(branch, scope, context);
                break;

            case WhileStmt w:
                if (w.IsLuaStyle)
                {
                    Report("ERA401", DiagnosticSeverity.Info,
                        "检测到原生 Lua 风格 'while ... do ... end' 循环（合法但不推荐）；建议优先使用 EraScript 的 'while (...) { ... }'。", w.Span);
                }

                CheckExpr(w.Condition, scope);
                CheckBlock(w.Body, new Scope(scope), context);
                break;

            case ForRangeStmt fr:
            {
                CheckExpr(fr.Start, scope);
                CheckExpr(fr.End, scope);
                var loopScope = new Scope(scope);
                loopScope.Define(fr.VarName, EraType.Int);
                loopScope.Define(fr.IndexVarName, EraType.Int);
                CheckBlock(fr.Body, loopScope, context);
                break;
            }

            case ForOfStmt f:
            {
                var iterType = CheckExpr(f.Iterable, scope);
                var elemType = iterType is ArrayType at ? at.Element : EraType.Any;
                var loopScope = new Scope(scope);
                loopScope.Define(f.VarName, elemType);
                loopScope.Define(f.IndexVarName, EraType.Int);
                CheckBlock(f.Body, loopScope, context);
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
                CheckBlock(lfn.Body, loopScope, context);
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

                CheckBlock(lfi.Body, loopScope, context);
                break;
            }

            case RepeatUntilStmt rep:
            {
                Report("ERA401", DiagnosticSeverity.Info,
                    "检测到原生 Lua 风格 'repeat ... until' 循环（合法但不推荐）；建议改用 EraScript 语法 'while (...) { ... }'。", rep.Span);
                var repScope = new Scope(scope);
                CheckBlock(rep.Body, repScope, context);
                CheckExpr(rep.Condition, repScope);
                break;
            }

            case DeferStmt defer:
                CheckStmt(defer.Body, scope, context);
                break;

            case UsingStmt u:
            {
                var targetType = CheckExpr(u.Target, scope).UnwrapNullable();
                scope.AddUsing(u, targetType);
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

            case SwitchStmt selection:
                CheckSwitchStatement(selection, scope, context);
                break;

            case ThroughStmt th:
                if (!context.InSwitchCase)
                {
                    Report("ERA213", DiagnosticSeverity.Error, "#through 只能在 switch 语句的 case 分支内使用。", th.Span);
                }

                break;

            case ReturnStmt ret:
            {
                var actual = ret.Value is not null ? CheckExpr(ret.Value, scope) : EraType.Void;
                CheckReturn(context.Returns, actual, ret.Span);
                break;
            }

            case ExprStmt es:
                CheckExpr(es.Expression, scope);
                break;
        }
    }
}
