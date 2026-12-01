using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

public static partial class LuaAnnotationLoader
{
    private static FunctionType BuildFunctionType(
        string rawParams,
        PendingAnnotations pending,
        string[] lines,
        int fnLineIndex,
        int fnEndLineIndex,
        AnalysisState state)
    {
        var genericTypeParams = new List<TypeParamType>();
        var genericNames = new List<string>();
        foreach (string g in pending.Generics)
        {
            string[] parts = g.Split(':', 2, StringSplitOptions.TrimEntries);
            string gName = parts[0];
            EraType? constraint = parts.Length > 1
                ? ParseLuaType(parts[1], state, genericNames)
                : null;
            genericNames.Add(gName);
            genericTypeParams.Add(new TypeParamType(gName, constraint));
        }

        var paramNames = rawParams.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var paramAnnotationMap = pending.Params.ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);

        // 先收集无注解参数的上下文用法，自动推导参数类型（例如 a .. b => string，v - (v % 1) => float）
        var inferredParamHints = InferParamTypesFromBody(paramNames, paramAnnotationMap, lines, fnLineIndex, fnEndLineIndex);

        var finalParams = new List<(string Name, EraType Type, bool Optional)>();
        var localEnv = new Dictionary<string, EraType>(StringComparer.Ordinal);

        if (paramNames.Length > 0)
        {
            foreach (string pn in paramNames)
            {
                if (pn == "self") continue;
                if (pn == "...")
                {
                    EraType varargType = paramAnnotationMap.TryGetValue("...", out var va)
                        ? ParseLuaType(va.TypeExpr, state, genericNames)
                        : EraType.Any;
                    finalParams.Add(("...", varargType, true));
                    continue;
                }

                if (paramAnnotationMap.TryGetValue(pn, out var pa))
                {
                    var pt = ParseLuaType(pa.TypeExpr, state, genericNames);
                    if (pa.Optional) pt = pt.MakeNullable();
                    finalParams.Add((pn, pt, pa.Optional));
                    localEnv[pn] = pt;
                }
                else
                {
                    var pt = inferredParamHints.GetValueOrDefault(pn, EraType.Any);
                    finalParams.Add((pn, pt, false));
                    localEnv[pn] = pt;
                }
            }
        }
        else if (pending.Params.Count > 0)
        {
            foreach (var pa in pending.Params)
            {
                var pt = ParseLuaType(pa.TypeExpr, state, genericNames);
                if (pa.Optional) pt = pt.MakeNullable();
                finalParams.Add((pa.Name, pt, pa.Optional));
                localEnv[pa.Name] = pt;
            }
        }

        EraType retType = pending.ReturnTypeExpr is not null
            ? ParseLuaType(pending.ReturnTypeExpr, state, genericNames)
            : InferLuaFunctionReturnType(lines, fnLineIndex, fnEndLineIndex, state, localEnv);

        return new FunctionType(
            finalParams,
            retType,
            genericTypeParams.Count > 0 ? genericTypeParams : null);
    }

    private static Dictionary<string, EraType> InferParamTypesFromBody(
        string[] paramNames,
        Dictionary<string, (string Name, string TypeExpr, bool Optional)> annotated,
        string[] lines,
        int fnLineIndex,
        int fnEndLineIndex)
    {
        var result = new Dictionary<string, EraType>(StringComparer.Ordinal);
        var candidates = paramNames
            .Where(p => p is not ("self" or "...") && !annotated.ContainsKey(p) && IsIdent(p))
            .ToArray();
        if (candidates.Length == 0) return result;

        var bodySb = new StringBuilder();
        string headerLine = StripInlineLuaComment(lines[fnLineIndex]);
        int closeParen = headerLine.IndexOf(')');
        if (closeParen >= 0 && closeParen + 1 < headerLine.Length)
        {
            bodySb.AppendLine(headerLine[(closeParen + 1)..]);
        }

        for (int i = fnLineIndex + 1; i <= fnEndLineIndex && i < lines.Length; i++)
        {
            bodySb.AppendLine(StripInlineLuaComment(lines[i]));
        }

        string body = StripStringLiterals(bodySb.ToString());
        if (string.IsNullOrWhiteSpace(body)) return result;

        foreach (string p in candidates)
        {
            string ep = Regex.Escape(p);
            bool usedAsString =
                Regex.IsMatch(body, $@"\b{ep}\s*\.\.|\.\.\s*{ep}\b") ||
                Regex.IsMatch(body, $@"\bstring\.[A-Za-z_]+\s*\(\s*{ep}\b");

            bool usedAsNumber =
                Regex.IsMatch(body, $@"\b{ep}\s*(?:\+|-|\*|/|//|%|\^)\s*|\s*(?:\+|-|\*|/|//|%|\^)\s*{ep}\b") ||
                Regex.IsMatch(body, $@"\b{ep}\s*(?:<|>|<=|>=)\s*\d|\d\s*(?:<|>|<=|>=)\s*{ep}\b") ||
                Regex.IsMatch(body, $@"\bmath\.[A-Za-z_]+\s*\(\s*{ep}\b");

            bool usedAsArray =
                Regex.IsMatch(body, $@"#{ep}\b|\bipairs\s*\(\s*{ep}\s*\)");

            bool usedAsBool =
                Regex.IsMatch(body, $@"\bnot\s+{ep}\b");

            int kinds = (usedAsString ? 1 : 0) + (usedAsNumber ? 1 : 0) + (usedAsArray ? 1 : 0) + (usedAsBool ? 1 : 0);
            if (kinds == 1)
            {
                if (usedAsString) result[p] = EraType.String;
                else if (usedAsNumber) result[p] = EraType.Float;
                else if (usedAsArray) result[p] = new ArrayType(EraType.Any);
                else if (usedAsBool) result[p] = EraType.Bool;
            }
        }

        return result;
    }

    private static EraType InferLuaFunctionReturnType(
        string[] lines,
        int fnLineIndex,
        int fnEndLineIndex,
        AnalysisState state,
        Dictionary<string, EraType> localEnv)
    {
        // 单行函数：function M.add(a, b) return a + b end
        string firstLine = StripInlineLuaComment(lines[fnLineIndex]);
        int closeParen = firstLine.IndexOf(')');
        if (closeParen >= 0)
        {
            string afterSig = firstLine[(closeParen + 1)..].Trim();
            int singleRetIdx = afterSig.IndexOf("return ", StringComparison.Ordinal);
            if (singleRetIdx >= 0)
            {
                string expr = afterSig[(singleRetIdx + 7)..].Trim();
                if (expr.EndsWith(" end", StringComparison.Ordinal)) expr = expr[..^4].Trim();
                else if (expr.EndsWith("end", StringComparison.Ordinal) && expr.Length > 3 && char.IsWhiteSpace(expr[^4])) expr = expr[..^3].Trim();
                return InferLuaExprType(expr, state, localEnv);
            }
        }

        var observedReturns = new List<EraType>();
        int nestedFnDepth = 0;

        for (int i = fnLineIndex + 1; i <= fnEndLineIndex && i < lines.Length; i++)
        {
            string code = StripInlineLuaComment(lines[i]).Trim();
            if (code.Length == 0) continue;

            // 跳过嵌套匿名/局部函数，不把内部函数的 return 错当成外层函数的 return
            if (nestedFnDepth > 0)
            {
                nestedFnDepth += CountBlockDelta(code);
                if (nestedFnDepth < 0) nestedFnDepth = 0;
                continue;
            }

            if (NestedFunctionStartRegex().IsMatch(code))
            {
                int delta = CountBlockDelta(code);
                if (delta > 0) nestedFnDepth = delta;
                continue;
            }

            // 追踪函数内局部变量的推导类型：local factor = 1.0 - rate / local res = { ... }
            var localAssign = LocalVarAssignInFnRegex().Match(code);
            if (localAssign.Success)
            {
                string lName = localAssign.Groups["name"].Value;
                string lRhs = localAssign.Groups["rhs"].Value.Trim();
                if (lRhs.StartsWith('{'))
                {
                    var (fields, tableEnd) = ParseTableLiteralBlock(lines, i, lRhs, state);
                    localEnv[lName] = fields.Count > 0 ? new ObjectShapeType(fields) : EraType.Any;
                    i = tableEnd;
                }
                else
                {
                    localEnv[lName] = InferLuaExprType(lRhs, state, localEnv);
                }

                continue;
            }

            if (code.StartsWith("return ", StringComparison.Ordinal))
            {
                string expr = code[7..].Trim();
                if (expr.StartsWith('{'))
                {
                    var (fields, tableEnd) = ParseTableLiteralBlock(lines, i, expr, state);
                    observedReturns.Add(fields.Count > 0 ? new ObjectShapeType(fields) : EraType.Any);
                    i = tableEnd;
                }
                else
                {
                    // Lua 多返回值取主返回值（第一个顶层逗号前）
                    var topArgs = SplitTopLevel(expr, ',');
                    string primaryRet = topArgs.Count > 0 ? topArgs[0] : expr;
                    observedReturns.Add(InferLuaExprType(primaryRet, state, localEnv));
                }

                continue;
            }

            if (code == "return")
            {
                observedReturns.Add(EraType.Void);
            }
        }

        return MergeReturnTypes(observedReturns);
    }

    private static EraType MergeReturnTypes(List<EraType> returns)
    {
        if (returns.Count == 0) return EraType.Void;

        bool sawNull = false;
        EraType? merged = null;

        foreach (var t in returns)
        {
            if (t == EraType.Null)
            {
                sawNull = true;
                continue;
            }

            if (t == EraType.Void)
            {
                sawNull = true;
                continue;
            }

            if (merged is null)
            {
                merged = t;
            }
            else if (merged == t)
            {
                continue;
            }
            else if ((merged == EraType.Int && t == EraType.Float) || (merged == EraType.Float && t == EraType.Int))
            {
                merged = EraType.Float;
            }
            else if (merged == EraType.Any)
            {
                merged = t;
            }
            else if (t == EraType.Any)
            {
                continue;
            }
            else
            {
                merged = EraType.Any;
            }
        }

        if (merged is null) return sawNull ? EraType.Void : EraType.Any;
        return sawNull ? merged.MakeNullable() : merged;
    }

    private static EraType InferLuaExprType(
        string expr,
        AnalysisState state,
        Dictionary<string, EraType>? localEnv)
    {
        expr = expr.Trim().TrimEnd(',', ';');
        if (expr.Length == 0) return EraType.Void;
        if (expr == "nil") return EraType.Null;
        if (expr is "true" or "false") return EraType.Bool;

        // 剥离外层成对括号
        while (expr.StartsWith('(') && expr.EndsWith(')') && IsBalanced(expr[1..^1]))
        {
            expr = expr[1..^1].Trim();
        }

        if (IsSingleStringLiteral(expr)) return EraType.String;
        if (long.TryParse(expr, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return EraType.Int;
        if (double.TryParse(expr, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return EraType.Float;

        // 一元负号数字
        if (expr.StartsWith('-') && expr.Length > 1)
        {
            string rest = expr[1..].Trim();
            if (long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return EraType.Int;
            if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return EraType.Float;
        }

        // 内联单行匿名函数：function(a, b) return a + b end
        var anonFn = AnonFunctionHeaderRegex().Match(expr);
        if (anonFn.Success)
        {
            return BuildFunctionType(anonFn.Groups["args"].Value, new PendingAnnotations(), [expr], 0, 0, state);
        }

        // 内联单行表：{ ... }
        if (expr.StartsWith('{') && expr.EndsWith('}'))
        {
            var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
            PopulateInlineTableFields(expr, fields, state);
            if (fields.Count > 0) return new ObjectShapeType(fields);
            return EraType.Any;
        }

        // 顶层比较 / 逻辑非 -> bool（优先于前缀运算符 #，确保 `#items == 0` 推导为 bool 而非 int！）
        if (ContainsTopLevelOperator(expr, "==") ||
            ContainsTopLevelOperator(expr, "~=") ||
            ContainsTopLevelOperator(expr, "<=") ||
            ContainsTopLevelOperator(expr, ">=") ||
            ContainsTopLevelSingleChar(expr, '<') ||
            ContainsTopLevelSingleChar(expr, '>') ||
            expr.StartsWith("not ", StringComparison.Ordinal))
        {
            return EraType.Bool;
        }

        // 顶层字符串拼接 `..` -> string
        if (ContainsTopLevelOperator(expr, "..")) return EraType.String;

        // 顶层 `a or b` / `a and b`：推导备选分支类型
        int orIdx = FindTopLevelKeyword(expr, "or");
        if (orIdx > 0)
        {
            var lhs = InferLuaExprType(expr[..orIdx], state, localEnv);
            var rhs = InferLuaExprType(expr[(orIdx + 2)..], state, localEnv);
            if (lhs != EraType.Any && lhs != EraType.Null) return lhs;
            return rhs;
        }

        // 顶层算术运算 -> float（若全为整数除法 // 可为 int，统一 float 兼容 int/float）
        if (ContainsTopLevelOperator(expr, "//")) return EraType.Int;
        if (ContainsTopLevelSingleChar(expr, '+') ||
            ContainsTopLevelSingleChar(expr, '-') ||
            ContainsTopLevelSingleChar(expr, '*') ||
            ContainsTopLevelSingleChar(expr, '/') ||
            ContainsTopLevelSingleChar(expr, '%') ||
            ContainsTopLevelSingleChar(expr, '^'))
        {
            return EraType.Float;
        }

        // 长度运算符 #x -> int（仅在无更低优先级顶层二元运算时生效）
        if (expr.StartsWith('#') && expr.Length > 1) return EraType.Int;

        // 常见 Lua 函数调用返回类型自动推导
        var callMatch = CallExprRegex().Match(expr);
        if (callMatch.Success)
        {
            string callee = callMatch.Groups["callee"].Value;
            if (TryInferKnownCallReturnType(callee, state, localEnv, out var callRet))
            {
                return callRet;
            }
        }

        // 成员访问：M.TAX_RATE / obj.field
        var memberMatch = MemberAccessExprRegex().Match(expr);
        if (memberMatch.Success)
        {
            string owner = memberMatch.Groups["owner"].Value;
            string field = memberMatch.Groups["field"].Value;
            if (TryLookupMemberType(owner, field, state, localEnv, out var memType))
            {
                return memType;
            }
        }

        // 标识符查找（先函数局部，再模块局部，再全局）
        if (IsIdent(expr))
        {
            if (localEnv is not null && localEnv.TryGetValue(expr, out var localT)) return localT;
            if (state.LocalValues.TryGetValue(expr, out var modLocalT)) return modLocalT;
            if (state.LocalVarToClass.TryGetValue(expr, out var clsName) && state.ResolvedClasses.TryGetValue(clsName, out var clsObj)) return clsObj;
            if (state.LocalModules.TryGetValue(expr, out var modFields)) return new ObjectShapeType(modFields);
            if (state.Catalog.Globals.TryGetValue(expr, out var globT)) return globT;
        }

        return EraType.Any;
    }

    private static bool TryInferKnownCallReturnType(
        string callee,
        AnalysisState state,
        Dictionary<string, EraType>? localEnv,
        out EraType returnType)
    {
        switch (callee)
        {
            case "tostring" or "type"
                or "string.format" or "string.sub" or "string.upper" or "string.lower"
                or "string.rep" or "string.reverse" or "string.gsub" or "string.char"
                or "table.concat":
                returnType = EraType.String;
                return true;

            case "math.floor" or "math.ceil" or "math.tointeger" or "string.len" or "string.byte":
                returnType = EraType.Int;
                return true;

            case "tonumber"
                or "math.abs" or "math.min" or "math.max" or "math.sqrt"
                or "math.sin" or "math.cos" or "math.tan" or "math.log" or "math.exp"
                or "math.random" or "math.fmod":
                returnType = EraType.Float;
                return true;
        }

        int dot = callee.IndexOf('.');
        if (dot > 0)
        {
            string owner = callee[..dot];
            string field = callee[(dot + 1)..];
            if (TryLookupMemberType(owner, field, state, localEnv, out var mem) && mem is FunctionType ft)
            {
                returnType = ft.ReturnType;
                return true;
            }
        }
        else if (IsIdent(callee))
        {
            if (localEnv is not null && localEnv.TryGetValue(callee, out var lt) && lt is FunctionType lft)
            {
                returnType = lft.ReturnType;
                return true;
            }

            if (state.LocalValues.TryGetValue(callee, out var mt) && mt is FunctionType mft)
            {
                returnType = mft.ReturnType;
                return true;
            }

            if (state.Catalog.Globals.TryGetValue(callee, out var gt) && gt is FunctionType gft)
            {
                returnType = gft.ReturnType;
                return true;
            }
        }

        returnType = EraType.Any;
        return false;
    }

    private static bool TryLookupMemberType(
        string owner,
        string field,
        AnalysisState state,
        Dictionary<string, EraType>? localEnv,
        out EraType memberType)
    {
        if (localEnv is not null && localEnv.TryGetValue(owner, out var lt))
        {
            if (lt is ObjectShapeType os && os.Fields.TryGetValue(field, out memberType!)) return true;
            if (lt is HostObjectType hot && hot.Members.TryGetValue(field, out memberType!)) return true;
        }

        if (state.LocalVarToClass.TryGetValue(owner, out var clsName) &&
            state.ResolvedClasses.TryGetValue(clsName, out var clsObj) &&
            clsObj.Members.TryGetValue(field, out memberType!))
        {
            return true;
        }

        if (state.LocalModules.TryGetValue(owner, out var locMod) && locMod.TryGetValue(field, out memberType!))
        {
            return true;
        }

        if (state.GlobalModules.TryGetValue(owner, out var globMod) && globMod.TryGetValue(field, out memberType!))
        {
            return true;
        }

        if (state.Catalog.Globals.TryGetValue(owner, out var gt) && gt is HostObjectType gHot &&
            gHot.Members.TryGetValue(field, out memberType!))
        {
            return true;
        }

        memberType = EraType.Any;
        return false;
    }

    // ------------------------------------------------------------------
    // EmmyLua / LuaLS 类型表达式解析
    // ------------------------------------------------------------------

    private static EraType ParseLuaType(
        string raw,
        AnalysisState state,
        IReadOnlyList<string>? activeGenerics) =>
        ParseLuaType(raw, state.Catalog, state.ResolvedClasses, state.Aliases, activeGenerics);

    internal static EraType ParseLuaType(
        string raw,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases,
        IReadOnlyList<string>? activeGenerics)
    {
        string s = raw.Trim();
        if (s.Length == 0) return EraType.Any;

        if (s.StartsWith('(') && s.EndsWith(')') && IsBalanced(s[1..^1]))
        {
            s = s[1..^1].Trim();
        }

        if (s.EndsWith('?'))
        {
            return ParseLuaType(s[..^1], catalog, resolvedClasses, aliases, activeGenerics).MakeNullable();
        }

        if (s.EndsWith("[]", StringComparison.Ordinal))
        {
            return new ArrayType(ParseLuaType(s[..^2], catalog, resolvedClasses, aliases, activeGenerics));
        }

        var unionParts = SplitTopLevel(s, '|');
        if (unionParts.Count > 1)
        {
            bool nullable = unionParts.Any(p => p.Equals("nil", StringComparison.OrdinalIgnoreCase));
            var nonNil = unionParts.Where(p => !p.Equals("nil", StringComparison.OrdinalIgnoreCase)).ToList();
            if (nonNil.Count == 1)
            {
                var inner = ParseLuaType(nonNil[0], catalog, resolvedClasses, aliases, activeGenerics);
                return nullable ? inner.MakeNullable() : inner;
            }

            if (nonNil.All(IsSingleStringLiteral))
            {
                return nullable ? EraType.String.MakeNullable() : EraType.String;
            }

            var first = ParseLuaType(nonNil[0], catalog, resolvedClasses, aliases, activeGenerics);
            return nullable ? first.MakeNullable() : first;
        }

        if (s.StartsWith("fun(", StringComparison.Ordinal))
        {
            int closeParen = FindMatchingClose(s, 3, '(', ')');
            if (closeParen > 3)
            {
                string paramPart = s[4..closeParen];
                string retPart = s[(closeParen + 1)..].Trim();
                EraType ret = EraType.Void;
                if (retPart.StartsWith(':'))
                {
                    ret = ParseLuaType(retPart[1..], catalog, resolvedClasses, aliases, activeGenerics);
                }

                var fParams = new List<(string Name, EraType Type, bool Optional)>();
                foreach (string p in SplitTopLevel(paramPart, ','))
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    int colon = p.IndexOf(':');
                    if (colon > 0)
                    {
                        string pName = p[..colon].Trim();
                        bool opt = pName.EndsWith('?');
                        if (opt) pName = pName[..^1].Trim();
                        var pType = ParseLuaType(p[(colon + 1)..], catalog, resolvedClasses, aliases, activeGenerics);
                        if (opt) pType = pType.MakeNullable();
                        fParams.Add((pName, pType, opt));
                    }
                    else
                    {
                        fParams.Add((p.Trim(), EraType.Any, false));
                    }
                }

                return new FunctionType(fParams, ret);
            }
        }

        if (s.StartsWith("table<", StringComparison.Ordinal) && s.EndsWith('>'))
        {
            var kv = SplitTopLevel(s[6..^1], ',');
            if (kv.Count == 2)
            {
                var kType = ParseLuaType(kv[0], catalog, resolvedClasses, aliases, activeGenerics);
                var vType = ParseLuaType(kv[1], catalog, resolvedClasses, aliases, activeGenerics);
                return kType == EraType.Int ? new ArrayType(vType) : new MapType(kType, vType);
            }
        }

        if (s.StartsWith('{') && s.EndsWith('}'))
        {
            var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
            foreach (string entry in SplitTopLevel(s[1..^1], ','))
            {
                int colon = entry.IndexOf(':');
                if (colon > 0)
                {
                    string fk = entry[..colon].Trim().TrimEnd('?');
                    var ft = ParseLuaType(entry[(colon + 1)..], catalog, resolvedClasses, aliases, activeGenerics);
                    if (entry[..colon].Trim().EndsWith('?')) ft = ft.MakeNullable();
                    fields[fk] = ft;
                }
            }

            if (fields.Count > 0) return new ObjectShapeType(fields);
        }

        if (activeGenerics is not null && activeGenerics.Contains(s))
        {
            return new TypeParamType(s);
        }

        if (aliases.TryGetValue(s, out var aliasTarget))
        {
            return ParseLuaType(aliasTarget, catalog, resolvedClasses, aliases, activeGenerics);
        }

        switch (s.ToLowerInvariant())
        {
            case "integer" or "int": return EraType.Int;
            case "number" or "float": return EraType.Float;
            case "boolean" or "bool": return EraType.Bool;
            case "string": return EraType.String;
            case "nil" or "void": return EraType.Void;
            case "any" or "unknown" or "table" or "function" or "thread" or "userdata": return EraType.Any;
        }

        string baseLookup = s.Contains('<') ? s[..s.IndexOf('<')].Trim() : s;
        if (resolvedClasses.TryGetValue(baseLookup, out var clsObj)) return clsObj;
        if (catalog.NamedTypes.TryGetValue(baseLookup, out var catType)) return catType;

        return EraType.Any;
    }

    // ------------------------------------------------------------------
    // 辅助工具
    // ------------------------------------------------------------------

    private static void AttachMemberToOwner(string owner, string memberName, EraType memberType, AnalysisState state)
    {
        if (state.LocalVarToClass.TryGetValue(owner, out var clsName) &&
            state.ResolvedClasses.TryGetValue(clsName, out var clsObj))
        {
            SetMember(clsObj, memberName, memberType);
            return;
        }

        if (state.ResolvedClasses.TryGetValue(owner, out var directCls))
        {
            SetMember(directCls, memberName, memberType);
            return;
        }

        if (state.LocalModules.TryGetValue(owner, out var locMod))
        {
            locMod[memberName] = memberType;
            return;
        }

        if (state.GlobalModules.TryGetValue(owner, out var globMod))
        {
            globMod[memberName] = memberType;
            return;
        }

        if (state.Catalog.Globals.TryGetValue(owner, out var existingGlobal) && existingGlobal is HostObjectType existingHot)
        {
            SetMember(existingHot, memberName, memberType);
            return;
        }

        var freshDict = new Dictionary<string, EraType>(StringComparer.Ordinal) { [memberName] = memberType };
        state.GlobalModules[owner] = freshDict;
        var freshObj = new HostObjectType(owner, freshDict);
        state.Catalog.RegisterType(owner, freshObj);
        state.Catalog.RegisterGlobal(owner, freshObj);
    }

    private static void SetMember(HostObjectType obj, string name, EraType type)
    {
        if (obj.Members is Dictionary<string, EraType> dict)
        {
            dict[name] = type;
        }
    }

}
