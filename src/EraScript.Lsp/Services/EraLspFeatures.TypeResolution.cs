using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    // =========================================================================
    // Internal Helpers: Type & Scope Resolution
    // =========================================================================

    private sealed record ScopeSymbol(EraType Type, int Kind, string? Doc = null);

    private Dictionary<string, ScopeSymbol> CollectScopeSymbols(AnalyzedDocument doc, int cursorLineZeroBased)
    {
        var result = new Dictionary<string, ScopeSymbol>(StringComparer.Ordinal);
        int cursorLine1 = cursorLineZeroBased + 1;

        var ast = doc.CompileResult.Ast;
        var typeInfo = doc.CompileResult.TypeInfo;

        var fallback = TryCompileSanitizedForCursor(doc, cursorLineZeroBased);
        if (fallback is not null && fallback.Ast is not null)
        {
            if (ast is null || doc.CompileResult.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                ast = fallback.Ast;
                typeInfo = fallback.TypeInfo;
            }
        }

        var hintsByName = new Dictionary<string, EraType>(StringComparer.Ordinal);
        if (typeInfo is not null)
        {
            foreach (var h in typeInfo.TypeHints)
            {
                if (h.Span.Line <= cursorLine1)
                {
                    hintsByName[h.Name] = h.InferredType;
                }
            }
        }

        if (ast is not null)
        {
            WalkDeclsForScope(ast.Declarations, cursorLine1, doc, typeInfo, hintsByName, result);
        }

        return result;
    }

    private EraCompileResult? TryCompileSanitizedForCursor(AnalyzedDocument doc, int cursorLineZeroBased)
    {
        if (cursorLineZeroBased < 0 || cursorLineZeroBased >= doc.Lines.Length) return null;

        bool changed = false;
        var copy = (string[])doc.Lines.Clone();
        for (int i = 0; i < copy.Length; i++)
        {
            string trimmed = copy[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            bool isIncompleteCursorLine = i == cursorLineZeroBased &&
                (trimmed.EndsWith('.') || trimmed.EndsWith("?.", StringComparison.Ordinal) ||
                 trimmed.EndsWith('=') || trimmed.EndsWith('(') || trimmed.EndsWith(':'));
            bool isTrailingDot = trimmed.EndsWith('.') || trimmed.EndsWith("?.", StringComparison.Ordinal);

            if (isTrailingDot || isIncompleteCursorLine)
            {
                copy[i] = "";
                changed = true;
            }
        }

        if (!changed) return null;

        string sanitized = string.Join('\n', copy);
        var compiler = new EraCompiler(doc.Catalog);
        return compiler.Compile(
            sanitized,
            doc.FilePath,
            useCache: false,
            importedModules: doc.ImportedModules.Count > 0 ? doc.ImportedModules : null);
    }

    private void WalkDeclsForScope(
        IReadOnlyList<EraDecl> decls,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        foreach (var decl in decls)
        {
            switch (decl)
            {
                case TopLevelStmtDecl top:
                    CollectStmtScope(top.Statement, cursorLine1, doc, typeInfo, hintsByName, result);
                    break;

                case FunctionDecl fn:
                    if (IsCursorInsideBlock(doc.Lines, fn.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                    {
                        foreach (var p in fn.Parameters)
                        {
                            var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                     ?? hintsByName.GetValueOrDefault(p.Name)
                                     ?? EraType.Any;
                            result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "函数参数");
                        }

                        CollectBlockScope(fn.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                    }

                    break;

                case ClassDecl cls:
                    if (IsCursorInsideBlock(doc.Lines, cls.Span.Line, cursorLine1, isIndentBased: false))
                    {
                        if (typeInfo is not null && typeInfo.Classes.TryGetValue(cls.Name, out var clsType))
                        {
                            result["this"] = new ScopeSymbol(clsType, LspCompletionItemKind.Keyword, $"当前类 `{cls.Name}` 实例");
                        }

                        foreach (var m in cls.Members)
                        {
                            if (m is ClassMethodMember mm && IsCursorInsideBlock(doc.Lines, mm.Span.Line, cursorLine1, isIndentBased: false))
                            {
                                foreach (var p in mm.Parameters)
                                {
                                    var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                             ?? hintsByName.GetValueOrDefault(p.Name)
                                             ?? EraType.Any;
                                    result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "方法参数");
                                }

                                CollectBlockScope(mm.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                            }
                        }
                    }

                    break;
            }
        }
    }

    private void CollectBlockScope(
        BlockStmt block,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        foreach (var stmt in block.Statements)
        {
            if (stmt.Span.Line > cursorLine1) break;
            CollectStmtScope(stmt, cursorLine1, doc, typeInfo, hintsByName, result);
        }
    }

    private void CollectStmtScope(
        EraStmt stmt,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        switch (stmt)
        {
            case VarDeclStmt v:
                var vt = ResolveTypeRefSafe(v.Type, doc, typeInfo)
                         ?? (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(v.Initializer, out var initT) ? initT : null)
                         ?? hintsByName.GetValueOrDefault(v.Name)
                         ?? InferSimpleExprType(v.Initializer, doc, result)
                         ?? EraType.Any;
                result[v.Name] = new ScopeSymbol(vt, v.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                CollectArrowScopesInExpr(v.Initializer, cursorLine1, doc, typeInfo, hintsByName, result);
                break;

            case DestructureObjectStmt dobj:
                var srcObjT = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(dobj.Initializer, out var sot) ? sot : EraType.Any;
                foreach (string n in dobj.Names)
                {
                    var ft = ResolveMemberType(srcObjT.UnwrapNullable(), n, doc) ?? EraType.Any;
                    result[n] = new ScopeSymbol(ft, dobj.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                break;

            case DestructureArrayStmt darr:
                var srcArrT = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(darr.Initializer, out var sat) ? sat : EraType.Any;
                var elemT = srcArrT is ArrayType at ? at.Element : EraType.Any;
                foreach (string n in darr.Names)
                {
                    result[n] = new ScopeSymbol(elemT, darr.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                if (darr.RestName is not null)
                {
                    result[darr.RestName] = new ScopeSymbol(new ArrayType(elemT), darr.IsConst ? LspCompletionItemKind.Constant : LspCompletionItemKind.Variable);
                }

                break;

            case UsingStmt u:
                var targetT = (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(u.Target, out var ut) ? ut : null)
                              ?? InferSimpleExprType(u.Target, doc, result);
                if (targetT is not null)
                {
                    foreach (var item in BuildMemberCompletions(targetT, doc))
                    {
                        var mt = ResolveMemberType(targetT.UnwrapNullable(), item.Label, doc) ?? EraType.Any;
                        result.TryAdd(item.Label, new ScopeSymbol(mt, item.Kind, $"通过 `using` 引入自 `{targetT}`"));
                    }
                }

                break;

            case ForOfStmt fof:
                if (IsCursorInsideBlock(doc.Lines, fof.Span.Line, cursorLine1, isIndentBased: false))
                {
                    var iterT = (typeInfo is not null && typeInfo.ExprTypes.TryGetValue(fof.Iterable, out var itT) ? itT : null)
                                ?? InferSimpleExprType(fof.Iterable, doc, result);
                    var elT = iterT is ArrayType arrT ? arrT.Element : EraType.Any;
                    result[fof.VarName] = new ScopeSymbol(elT, LspCompletionItemKind.Variable, "循环当前迭代元素");
                    result[fof.IndexVarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "循环当前索引（0-based）");
                    CollectBlockScope(fof.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case ForRangeStmt fr:
                if (IsCursorInsideBlock(doc.Lines, fr.Span.Line, cursorLine1, isIndentBased: false))
                {
                    result[fr.VarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "范围循环当前值");
                    result[fr.IndexVarName] = new ScopeSymbol(EraType.Int, LspCompletionItemKind.Variable, "循环索引");
                    CollectBlockScope(fr.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case IfStmt ifs:
                if (ifs.ThenBranch is BlockStmt tb && IsCursorInsideBlock(doc.Lines, ifs.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                {
                    CollectBlockScope(tb, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                if (ifs.ElseBranch is BlockStmt eb && IsCursorInsideBlock(doc.Lines, eb.Span.Line, cursorLine1, doc.FileKind == EraFileKind.Kojo))
                {
                    CollectBlockScope(eb, cursorLine1, doc, typeInfo, hintsByName, result);
                }
                else if (ifs.ElseBranch is IfStmt nestedIf)
                {
                    CollectStmtScope(nestedIf, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case WhileStmt ws:
                if (IsCursorInsideBlock(doc.Lines, ws.Span.Line, cursorLine1, isIndentBased: false))
                {
                    CollectBlockScope(ws.Body, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case BlockStmt blk:
                if (IsCursorInsideBlock(doc.Lines, blk.Span.Line, cursorLine1, isIndentBased: false))
                {
                    CollectBlockScope(blk, cursorLine1, doc, typeInfo, hintsByName, result);
                }

                break;

            case ExprStmt es:
                CollectArrowScopesInExpr(es.Expression, cursorLine1, doc, typeInfo, hintsByName, result);
                break;

            case ReturnStmt { Value: not null } rs:
                CollectArrowScopesInExpr(rs.Value, cursorLine1, doc, typeInfo, hintsByName, result);
                break;
        }
    }

    private void CollectArrowScopesInExpr(
        EraExpr expr,
        int cursorLine1,
        AnalyzedDocument doc,
        TypeCheckResult? typeInfo,
        Dictionary<string, EraType> hintsByName,
        Dictionary<string, ScopeSymbol> result)
    {
        switch (expr)
        {
            case CallExpr call:
                EraType? calleeType = typeInfo is not null && typeInfo.ExprTypes.TryGetValue(call.Callee, out var ct)
                    ? ct
                    : InferSimpleExprType(call.Callee, doc, result);
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    var argExpr = call.Arguments[i].Value;
                    if (argExpr is ArrowFnExpr arrow && arrow.BlockBody is not null &&
                        IsCursorInsideBlock(doc.Lines, arrow.Span.Line, cursorLine1, isIndentBased: false))
                    {
                        FunctionType? expectedFn = calleeType is FunctionType fn && i < fn.Parameters.Count
                            ? fn.Parameters[i].Type as FunctionType
                            : null;
                        for (int pi = 0; pi < arrow.Parameters.Count; pi++)
                        {
                            var p = arrow.Parameters[pi];
                            var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo)
                                     ?? (expectedFn is not null && pi < expectedFn.Parameters.Count ? expectedFn.Parameters[pi].Type : null)
                                     ?? hintsByName.GetValueOrDefault(p.Name)
                                     ?? EraType.Any;
                            result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "Lambda 参数");
                        }

                        CollectBlockScope(arrow.BlockBody, cursorLine1, doc, typeInfo, hintsByName, result);
                    }
                    else
                    {
                        CollectArrowScopesInExpr(argExpr, cursorLine1, doc, typeInfo, hintsByName, result);
                    }
                }

                break;

            case ArrowFnExpr arrow when arrow.BlockBody is not null && IsCursorInsideBlock(doc.Lines, arrow.Span.Line, cursorLine1, isIndentBased: false):
                foreach (var p in arrow.Parameters)
                {
                    var pt = ResolveTypeRefSafe(p.Type, doc, typeInfo) ?? hintsByName.GetValueOrDefault(p.Name) ?? EraType.Any;
                    result[p.Name] = new ScopeSymbol(pt, LspCompletionItemKind.Variable, "Lambda 参数");
                }

                CollectBlockScope(arrow.BlockBody, cursorLine1, doc, typeInfo, hintsByName, result);
                break;
        }
    }

    private EraType? ResolveExpressionTypeForCursor(AnalyzedDocument doc, int cursorLineZeroBased, string exprText)
    {
        exprText = exprText.Trim();
        if (string.IsNullOrEmpty(exprText)) return null;

        var scopeSymbols = CollectScopeSymbols(doc, cursorLineZeroBased);

        var newMatch = Regex.Match(exprText, @"^new\s+([A-Za-z_][A-Za-z0-9_]*)\s*\([^)]*\)(.*)$");
        if (newMatch.Success)
        {
            string typeName = newMatch.Groups[1].Value;
            EraType? current = LookupNamedType(doc, typeName);
            string rest = newMatch.Groups[2].Value.Trim();
            return rest.StartsWith('.') || rest.StartsWith("?.", StringComparison.Ordinal)
                ? WalkMemberChain(current, rest.TrimStart('?', '.'), doc)
                : current;
        }

        var segments = SplitMemberChain(exprText);
        if (segments.Count == 0) return null;

        string rootSeg = segments[0];
        EraType? type = ResolveRootSegmentType(rootSeg, doc, scopeSymbols);
        for (int i = 1; i < segments.Count && type is not null; i++)
        {
            type = ApplyMemberSegment(type, segments[i], doc);
        }

        return type;
    }

    private EraType? WalkMemberChain(EraType? start, string chain, AnalyzedDocument doc)
    {
        if (start is null) return null;
        var cur = start;
        foreach (string seg in SplitMemberChain(chain))
        {
            cur = ApplyMemberSegment(cur, seg, doc);
            if (cur is null) break;
        }

        return cur;
    }

    private EraType? ResolveRootSegmentType(
        string segment,
        AnalyzedDocument doc,
        Dictionary<string, ScopeSymbol> scopeSymbols)
    {
        bool hasCall = segment.Contains('(');
        bool hasIndex = segment.Contains('[');
        string ident = ExtractLeadingIdent(segment);
        if (string.IsNullOrEmpty(ident)) return null;

        EraType? baseType = null;

        if (scopeSymbols.TryGetValue(ident, out var sym))
        {
            baseType = sym.Type;
        }
        else if (doc.CompileResult.TypeInfo is { } ti)
        {
            if (ti.Functions.TryGetValue(ident, out var fnT)) baseType = fnT;
            else if (ti.TopLevelSymbols.TryGetValue(ident, out var topT)) baseType = topT;
            else if (ti.Classes.TryGetValue(ident, out var clsT)) baseType = clsT;
            else if (ti.Records.TryGetValue(ident, out var recT)) baseType = recT;
        }

        baseType ??= LookupEnumOrInterfaceType(doc, ident);
        if (baseType is null && doc.Catalog.Globals.TryGetValue(ident, out var gType))
        {
            baseType = gType;
        }

        if (baseType is null && doc.Catalog.NamedTypes.TryGetValue(ident, out var nType))
        {
            baseType = nType;
        }

        if (baseType is null) return null;

        if (hasCall && baseType is FunctionType fn)
        {
            baseType = fn.ReturnType;
        }

        if (hasIndex)
        {
            baseType = baseType.UnwrapNullable() switch
            {
                ArrayType arr => arr.Element,
                MapType map => map.ValueType,
                _ => EraType.Any,
            };
        }

        return baseType;
    }

    private EraType? ApplyMemberSegment(EraType targetType, string segment, AnalyzedDocument doc)
    {
        bool hasCall = segment.Contains('(');
        bool hasIndex = segment.Contains('[');
        string name = ExtractLeadingIdent(segment);
        if (string.IsNullOrEmpty(name)) return null;

        var memberType = ResolveMemberType(targetType.UnwrapNullable(), name, doc);
        if (memberType is null) return null;

        if (hasCall && memberType is FunctionType fn)
        {
            memberType = fn.ReturnType;
        }

        if (hasIndex)
        {
            memberType = memberType.UnwrapNullable() switch
            {
                ArrayType arr => arr.Element,
                MapType map => map.ValueType,
                _ => EraType.Any,
            };
        }

        return memberType;
    }

    private EraType? ResolveMemberType(EraType targetType, string memberName, AnalyzedDocument doc)
    {
        if (targetType is TypeParamType { Constraint: not null } tp)
        {
            return ResolveMemberType(tp.Constraint.UnwrapNullable(), memberName, doc);
        }

        switch (targetType)
        {
            case ClassType cls:
                return cls.Members.TryGetValue(memberName, out var cm) ? cm.Type : null;
            case RecordType rec:
                return rec.Fields.TryGetValue(memberName, out var rf) ? rf : null;
            case InterfaceType iface:
                return iface.Methods.TryGetValue(memberName, out var im) ? im : null;
            case EnumType en:
                return en.Members.ContainsKey(memberName) ? en : null;
            case ObjectShapeType shape:
                return shape.Fields.TryGetValue(memberName, out var sf) ? sf : null;
            case ArrayType arr:
                return memberName switch
                {
                    "length" => EraType.Int,
                    "push" => new FunctionType([("item", arr.Element, false)], EraType.Void),
                    "filter" or "sort_by" => new FunctionType([("fn", EraType.Any, false)], arr),
                    "map" => new FunctionType([("fn", EraType.Any, false)], new ArrayType(EraType.Any)),
                    "find" => new FunctionType([("fn", EraType.Any, false)], arr.Element.MakeNullable()),
                    "some" or "every" => new FunctionType([("fn", EraType.Any, false)], EraType.Bool),
                    "count" => new FunctionType([("fn", EraType.Any, true)], EraType.Int),
                    _ => null,
                };
            case MapType:
                return memberName == "length" ? EraType.Int : null;
            case PrimitiveType { Name: "string" }:
                return memberName == "length" ? EraType.Int : null;
            case HostObjectType host:
                if (host.Members.TryGetValue(memberName, out var hm)) return hm;
                if (host.Name == "TalentBag")
                {
                    if (doc.Catalog.TryGetTalentDefinition(memberName, out var td)) return td.ValueType;
                    if (doc.Catalog.TalentKeys.Contains(memberName)) return EraType.Bool;
                }

                if (host.Name == "FlagBag" && _workspace.Flags.ContainsKey(memberName))
                {
                    return EraType.Bool;
                }

                if (host.IsCharacter && host.AllowedExpressions is not null && host.AllowedExpressions.Contains(memberName))
                {
                    return new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void);
                }

                return null;
            default:
                return null;
        }
    }

    private EraType? InferSimpleExprType(EraExpr expr, AnalyzedDocument doc, Dictionary<string, ScopeSymbol> scopeSymbols) => expr switch
    {
        NewExpr ne => LookupNamedType(doc, ne.TypeName),
        StringLiteralExpr or TemplateStringExpr => EraType.String,
        IntLiteralExpr => EraType.Int,
        FloatLiteralExpr => EraType.Float,
        BoolLiteralExpr => EraType.Bool,
        IdentExpr id => ResolveRootSegmentType(id.Name, doc, scopeSymbols),
        MemberExpr mem => InferSimpleExprType(mem.Target, doc, scopeSymbols) is { } rt
            ? ResolveMemberType(rt.UnwrapNullable(), mem.MemberName, doc)
            : null,
        CallExpr call => InferSimpleExprType(call.Callee, doc, scopeSymbols) is FunctionType ft
            ? ft.ReturnType
            : null,
        _ => null,
    };

    private Dictionary<string, EraType> CollectAllKnownTypes(AnalyzedDocument doc)
    {
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var (k, v) in doc.Catalog.NamedTypes) map[k] = v;

        if (doc.CompileResult.TypeInfo is { } ti)
        {
            foreach (var (k, v) in ti.Classes) map[k] = v;
            foreach (var (k, v) in ti.Records) map[k] = v;
        }

        if (doc.CompileResult.Ast is { } ast)
        {
            foreach (var d in ast.Declarations)
            {
                if (d is EnumDecl en && !map.ContainsKey(en.Name))
                {
                    map[en.Name] = new EnumType(en.Name, en.Members.ToDictionary(m => m.Name, _ => (object)0, StringComparer.Ordinal));
                }
                else if (d is InterfaceDecl iface && !map.ContainsKey(iface.Name))
                {
                    map[iface.Name] = new InterfaceType(iface.Name, new Dictionary<string, FunctionType>());
                }
            }
        }

        foreach (var exp in doc.ImportedModules.Values)
        {
            foreach (var (k, v) in exp.NamedTypes) map.TryAdd(k, v);
        }

        return map;
    }

    private EraType? LookupNamedType(AnalyzedDocument doc, string name) =>
        CollectAllKnownTypes(doc).TryGetValue(name, out var t) ? t : null;

    private EraType? LookupEnumOrInterfaceType(AnalyzedDocument doc, string name)
    {
        if (CollectAllKnownTypes(doc).TryGetValue(name, out var t) && t is EnumType or InterfaceType)
        {
            return t;
        }

        return null;
    }

    private EraType? ResolveTypeRefSafe(EraTypeRef? typeRef, AnalyzedDocument doc, TypeCheckResult? typeInfo)
    {
        if (typeRef is null) return null;
        return typeRef switch
        {
            SimpleTypeRef s => LookupNamedType(doc, s.Name) ?? (typeInfo?.Classes.TryGetValue(s.Name, out var c) == true ? c : null),
            NullableTypeRef n => ResolveTypeRefSafe(n.Inner, doc, typeInfo)?.MakeNullable(),
            ArrayTypeRef a => new ArrayType(ResolveTypeRefSafe(a.Element, doc, typeInfo) ?? EraType.Any),
            GenericTypeRef g when g.Name == "Map" && g.TypeArguments.Count == 2 =>
                new MapType(
                    ResolveTypeRefSafe(g.TypeArguments[0], doc, typeInfo) ?? EraType.Any,
                    ResolveTypeRefSafe(g.TypeArguments[1], doc, typeInfo) ?? EraType.Any),
            GenericTypeRef g => LookupNamedType(doc, g.Name),
            _ => null,
        };
    }

}
