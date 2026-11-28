using System.Globalization;
using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

/// <summary>
/// 原生 Lua 文件 + EmmyLua / LuaLS 注解与无注解 Lua 自动静态类型推导加载器：
/// 直接读取任意 <c>.lua</c> 文件（含 <c>---@meta</c> 声明文件、EmmyLua/LuaLS 注解库或纯无注解 Lua 模块），
/// 自动解析 <c>---@class</c>/<c>---@field</c>/<c>---@alias</c>/<c>---@generic</c>/<c>---@param</c>/<c>---@return</c>/<c>---@type</c>
/// 并推导模块表、字段与函数返回类型，直接注入 <see cref="HostTypeCatalog"/>（彻底替代专有 <c>.d.ers</c>）。
/// </summary>
public static partial class LuaAnnotationLoader
{
    private sealed class ClassDraft(string name, string? baseName)
    {
        public string Name { get; } = name;
        public string? BaseName { get; } = baseName;
        public Dictionary<string, EraType> Members { get; } = new(StringComparer.Ordinal);
        public List<string> GenericParams { get; } = [];
    }

    private sealed class PendingAnnotations
    {
        public string? TypeExpr { get; set; }
        public List<string> Generics { get; } = [];
        public List<(string Name, string TypeExpr, bool Optional)> Params { get; } = [];
        public string? ReturnTypeExpr { get; set; }

        public bool HasAny => TypeExpr is not null || Generics.Count > 0 || Params.Count > 0 || ReturnTypeExpr is not null;

        public void Clear()
        {
            TypeExpr = null;
            Generics.Clear();
            Params.Clear();
            ReturnTypeExpr = null;
        }
    }

    public static void LoadFromFile(HostTypeCatalog catalog, string filePath)
    {
        string source = File.ReadAllText(filePath);
        LoadFromSource(catalog, source, filePath);
    }

    public static void LoadFromDirectory(
        HostTypeCatalog catalog,
        string directoryPath,
        IReadOnlySet<string>? ignoreDirs = null,
        bool recursive = true)
    {
        if (!Directory.Exists(directoryPath)) return;

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(directoryPath, "*.lua", option)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            if (ignoreDirs is not null && ignoreDirs.Count > 0 && IsIgnored(directoryPath, file, ignoreDirs))
            {
                continue;
            }

            LoadFromFile(catalog, file);
        }
    }

    public static void LoadFromSource(HostTypeCatalog catalog, string luaSource, string filePath = "<memory>.lua")
    {
        string[] lines = luaSource.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        var classDrafts = new Dictionary<string, ClassDraft>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var localVarToClass = new Dictionary<string, string>(StringComparer.Ordinal);
        var localModules = new Dictionary<string, Dictionary<string, EraType>>(StringComparer.Ordinal);
        var globalModules = new Dictionary<string, Dictionary<string, EraType>>(StringComparer.Ordinal);
        var pending = new PendingAnnotations();

        ClassDraft? currentClass = null;

        // Pass 1: 预先收集 ---@class 与 ---@alias（支持文件内前向引用）
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (!trimmed.StartsWith("---@", StringComparison.Ordinal)) continue;

            var clsMatch = ClassTagRegex().Match(trimmed);
            if (clsMatch.Success)
            {
                string clsName = clsMatch.Groups["name"].Value;
                string? baseName = clsMatch.Groups["base"].Success ? clsMatch.Groups["base"].Value.Trim() : null;
                if (!classDrafts.TryGetValue(clsName, out var draft))
                {
                    draft = new ClassDraft(clsName, baseName);
                    classDrafts[clsName] = draft;
                }

                if (clsMatch.Groups["generics"].Success)
                {
                    foreach (string gp in clsMatch.Groups["generics"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string gName = gp.Split(':')[0].Trim();
                        if (!string.IsNullOrEmpty(gName) && !draft.GenericParams.Contains(gName))
                        {
                            draft.GenericParams.Add(gName);
                        }
                    }
                }

                continue;
            }

            var aliasMatch = AliasTagRegex().Match(trimmed);
            if (aliasMatch.Success)
            {
                string aliasName = aliasMatch.Groups["name"].Value;
                string aliasExpr = aliasMatch.Groups["expr"].Value.Trim();
                aliases[aliasName] = aliasExpr;

                // 自动将 TraitKey / ExprKey 字面量联合别名同步至 HostTypeCatalog 白名单
                if (aliasName.Equals("TraitKey", StringComparison.OrdinalIgnoreCase))
                {
                    var lits = ExtractStringLiterals(aliasExpr);
                    if (lits.Count > 0) catalog.AddTraits([.. lits]);
                }
                else if (aliasName.Equals("ExprKey", StringComparison.OrdinalIgnoreCase))
                {
                    var lits = ExtractStringLiterals(aliasExpr);
                    if (lits.Count > 0) catalog.AddDefaultExpressions([.. lits]);
                }
            }
        }

        // 先在 catalog 中占位全部 class（确保相互引用成员字段能解析为对应 HostObjectType）
        var resolvedClasses = new Dictionary<string, HostObjectType>(StringComparer.Ordinal);
        foreach (var (name, draft) in classDrafts)
        {
            if (catalog.NamedTypes.TryGetValue(name, out var existing) && existing is HostObjectType existingObj)
            {
                resolvedClasses[name] = existingObj;
            }
            else
            {
                var created = new HostObjectType(name, draft.Members);
                resolvedClasses[name] = created;
                catalog.RegisterType(name, created);
            }
        }

        // Pass 2: 逐行解析 EmmyLua/LuaLS 注解 + 无注解 Lua 定义并推导类型
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("---@", StringComparison.Ordinal))
            {
                var clsMatch = ClassTagRegex().Match(trimmed);
                if (clsMatch.Success)
                {
                    currentClass = classDrafts[clsMatch.Groups["name"].Value];
                    pending.Clear();
                    continue;
                }

                var fieldMatch = FieldTagRegex().Match(trimmed);
                if (fieldMatch.Success && currentClass is not null)
                {
                    string fieldName = fieldMatch.Groups["name"].Value;
                    bool opt = fieldMatch.Groups["opt"].Value == "?";
                    string typeExpr = StripTrailingComment(fieldMatch.Groups["type"].Value);
                    var resolved = ParseLuaType(typeExpr, catalog, resolvedClasses, aliases, currentClass.GenericParams);
                    if (opt) resolved = resolved.MakeNullable();
                    SetMember(resolvedClasses[currentClass.Name], fieldName, resolved);
                    continue;
                }

                var genericMatch = GenericTagRegex().Match(trimmed);
                if (genericMatch.Success)
                {
                    foreach (string g in genericMatch.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        pending.Generics.Add(g.Trim());
                    }

                    continue;
                }

                var paramMatch = ParamTagRegex().Match(trimmed);
                if (paramMatch.Success)
                {
                    string pName = paramMatch.Groups["name"].Value;
                    bool opt = paramMatch.Groups["opt"].Value == "?";
                    string typeExpr = StripTrailingComment(paramMatch.Groups["type"].Value);
                    pending.Params.Add((pName, typeExpr, opt));
                    continue;
                }

                var retMatch = ReturnTagRegex().Match(trimmed);
                if (retMatch.Success)
                {
                    string typeExpr = StripTrailingComment(retMatch.Groups["type"].Value);
                    pending.ReturnTypeExpr = typeExpr;
                    continue;
                }

                var typeMatch = TypeTagRegex().Match(trimmed);
                if (typeMatch.Success)
                {
                    pending.TypeExpr = StripTrailingComment(typeMatch.Groups["type"].Value);
                    continue;
                }

                continue;
            }

            if (trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            // 1. 函数声明：[local] function [owner.|: ]name(args)
            var fnMatch = FunctionDeclRegex().Match(trimmed);
            if (fnMatch.Success)
            {
                bool isLocal = fnMatch.Groups["local"].Success;
                string? owner = fnMatch.Groups["owner"].Success ? fnMatch.Groups["owner"].Value : null;
                string fnName = fnMatch.Groups["name"].Value;
                string rawParams = fnMatch.Groups["args"].Value;

                var fnType = BuildFunctionType(rawParams, pending, lines, i, catalog, resolvedClasses, aliases);

                if (owner is not null)
                {
                    AttachMemberToOwner(owner, fnName, fnType, localVarToClass, localModules, globalModules, resolvedClasses, catalog);
                }
                else if (!isLocal)
                {
                    catalog.RegisterGlobal(fnName, fnType);
                }

                pending.Clear();
                currentClass = null;
                continue;
            }

            // 2. 表/变量赋值：[local] name = expr 或 owner.field = expr
            var memberAssign = MemberAssignRegex().Match(trimmed);
            if (memberAssign.Success)
            {
                string owner = memberAssign.Groups["owner"].Value;
                string field = memberAssign.Groups["field"].Value;
                string rhs = StripInlineLuaComment(memberAssign.Groups["rhs"].Value);
                EraType valType = pending.TypeExpr is not null
                    ? ParseLuaType(pending.TypeExpr, catalog, resolvedClasses, aliases, null)
                    : InferLuaLiteralOrExprType(rhs, catalog, resolvedClasses, aliases);

                AttachMemberToOwner(owner, field, valType, localVarToClass, localModules, globalModules, resolvedClasses, catalog);
                pending.Clear();
                continue;
            }

            var varAssign = VarAssignRegex().Match(trimmed);
            if (varAssign.Success)
            {
                bool isLocal = varAssign.Groups["local"].Success;
                string varName = varAssign.Groups["name"].Value;
                string rhs = StripInlineLuaComment(varAssign.Groups["rhs"].Value);

                if (currentClass is not null && rhs.StartsWith('{'))
                {
                    var clsObj = resolvedClasses[currentClass.Name];
                    PopulateInlineTableFields(rhs, clsObj, catalog, resolvedClasses, aliases);
                    if (isLocal) localVarToClass[varName] = currentClass.Name;
                    else catalog.RegisterGlobal(varName, clsObj);
                    currentClass = null;
                    pending.Clear();
                    continue;
                }

                if (pending.TypeExpr is not null)
                {
                    var t = ParseLuaType(pending.TypeExpr, catalog, resolvedClasses, aliases, null);
                    if (isLocal && t is HostObjectType hot) localVarToClass[varName] = hot.Name;
                    else if (!isLocal) catalog.RegisterGlobal(varName, t);
                    pending.Clear();
                    continue;
                }

                if (rhs.StartsWith('{'))
                {
                    var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
                    PopulateInlineTableFields(rhs, fields, catalog, resolvedClasses, aliases);
                    if (isLocal)
                    {
                        localModules[varName] = fields;
                    }
                    else
                    {
                        globalModules[varName] = fields;
                        var modType = new HostObjectType(varName, fields);
                        catalog.RegisterType(varName, modType);
                        catalog.RegisterGlobal(varName, modType);
                    }
                }
                else if (!isLocal)
                {
                    var inferred = InferLuaLiteralOrExprType(rhs, catalog, resolvedClasses, aliases);
                    catalog.RegisterGlobal(varName, inferred);
                }

                pending.Clear();
                currentClass = null;
                continue;
            }

            // 3. 模块返回：return M（将局部模块自动按文件名注册，便于无注解 Lua 模块推导！）
            var retMod = ReturnIdentRegex().Match(trimmed);
            if (retMod.Success)
            {
                string retName = retMod.Groups["name"].Value;
                string stem = Path.GetFileNameWithoutExtension(filePath);
                if (!string.IsNullOrWhiteSpace(stem) && !stem.StartsWith('<'))
                {
                    if (localVarToClass.TryGetValue(retName, out var clsName) && resolvedClasses.TryGetValue(clsName, out var clsObj))
                    {
                        catalog.RegisterGlobal(stem, clsObj);
                    }
                    else if (localModules.TryGetValue(retName, out var modFields))
                    {
                        var modObj = new HostObjectType(stem, modFields);
                        catalog.RegisterType(stem, modObj);
                        catalog.RegisterGlobal(stem, modObj);
                    }
                }

                pending.Clear();
                continue;
            }

            pending.Clear();
            currentClass = null;
        }

        // 处理 ---@class Child : Base 继承字段复制
        foreach (var (name, draft) in classDrafts)
        {
            if (draft.BaseName is not null &&
                resolvedClasses.TryGetValue(name, out var childObj) &&
                (resolvedClasses.TryGetValue(draft.BaseName, out var baseObj) ||
                 (catalog.NamedTypes.TryGetValue(draft.BaseName, out var existingBase) && existingBase is HostObjectType existingHot && (baseObj = existingHot) is not null)))
            {
                foreach (var (mk, mv) in baseObj.Members)
                {
                    if (!childObj.Members.ContainsKey(mk))
                    {
                        SetMember(childObj, mk, mv);
                    }
                }
            }
        }
    }

    private static FunctionType BuildFunctionType(
        string rawParams,
        PendingAnnotations pending,
        string[] lines,
        int fnLineIndex,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases)
    {
        var genericTypeParams = new List<TypeParamType>();
        var genericNames = new List<string>();
        foreach (string g in pending.Generics)
        {
            string[] parts = g.Split(':', 2, StringSplitOptions.TrimEntries);
            string gName = parts[0];
            EraType? constraint = parts.Length > 1
                ? ParseLuaType(parts[1], catalog, resolvedClasses, aliases, genericNames)
                : null;
            genericNames.Add(gName);
            genericTypeParams.Add(new TypeParamType(gName, constraint));
        }

        var paramNames = rawParams.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var paramAnnotationMap = pending.Params.ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
        var finalParams = new List<(string Name, EraType Type, bool Optional)>();

        if (paramNames.Length > 0)
        {
            foreach (string pn in paramNames)
            {
                if (pn == "self") continue;
                if (pn == "...")
                {
                    EraType varargType = paramAnnotationMap.TryGetValue("...", out var va)
                        ? ParseLuaType(va.TypeExpr, catalog, resolvedClasses, aliases, genericNames)
                        : EraType.Any;
                    finalParams.Add(("...", varargType, true));
                    continue;
                }

                if (paramAnnotationMap.TryGetValue(pn, out var pa))
                {
                    var pt = ParseLuaType(pa.TypeExpr, catalog, resolvedClasses, aliases, genericNames);
                    if (pa.Optional) pt = pt.MakeNullable();
                    finalParams.Add((pn, pt, pa.Optional));
                }
                else
                {
                    finalParams.Add((pn, EraType.Any, false));
                }
            }
        }
        else if (pending.Params.Count > 0)
        {
            foreach (var pa in pending.Params)
            {
                var pt = ParseLuaType(pa.TypeExpr, catalog, resolvedClasses, aliases, genericNames);
                if (pa.Optional) pt = pt.MakeNullable();
                finalParams.Add((pa.Name, pt, pa.Optional));
            }
        }

        EraType retType;
        if (pending.ReturnTypeExpr is not null)
        {
            retType = ParseLuaType(pending.ReturnTypeExpr, catalog, resolvedClasses, aliases, genericNames);
        }
        else
        {
            // 纯无注解 Lua 函数：扫描函数体内的 return 语句自动推导返回类型！
            retType = InferLuaFunctionReturnType(lines, fnLineIndex, catalog, resolvedClasses, aliases);
        }

        return new FunctionType(
            finalParams,
            retType,
            genericTypeParams.Count > 0 ? genericTypeParams : null);
    }

    private static EraType InferLuaFunctionReturnType(
        string[] lines,
        int fnLineIndex,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases)
    {
        // 单行函数：function M.add(a, b) return a + b end
        string firstLine = StripInlineLuaComment(lines[fnLineIndex]);
        int singleRetIdx = firstLine.IndexOf("return ", StringComparison.Ordinal);
        if (singleRetIdx >= 0)
        {
            string expr = firstLine[(singleRetIdx + 7)..].Trim();
            if (expr.EndsWith(" end", StringComparison.Ordinal)) expr = expr[..^4].Trim();
            return InferLuaLiteralOrExprType(expr, catalog, resolvedClasses, aliases);
        }

        int depth = 1;
        for (int i = fnLineIndex + 1; i < lines.Length && depth > 0; i++)
        {
            string line = StripInlineLuaComment(lines[i]).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("return ", StringComparison.Ordinal))
            {
                string expr = line[7..].Trim();
                return InferLuaLiteralOrExprType(expr, catalog, resolvedClasses, aliases);
            }

            if (line == "return")
            {
                return EraType.Void;
            }

            if (line.StartsWith("function ", StringComparison.Ordinal) ||
                line.StartsWith("local function ", StringComparison.Ordinal) ||
                line.EndsWith(" then", StringComparison.Ordinal) ||
                line.EndsWith(" do", StringComparison.Ordinal))
            {
                depth++;
            }

            if (line == "end" || line.StartsWith("end ", StringComparison.Ordinal) || line.EndsWith(" end", StringComparison.Ordinal))
            {
                depth--;
            }
        }

        return EraType.Void;
    }

    private static EraType InferLuaLiteralOrExprType(
        string expr,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases)
    {
        expr = expr.Trim().TrimEnd(',', ';');
        if (expr.Length == 0 || expr == "nil") return EraType.Null;
        if (expr is "true" or "false") return EraType.Bool;
        if ((expr.StartsWith('"') && expr.EndsWith('"')) || (expr.StartsWith('\'') && expr.EndsWith('\''))) return EraType.String;
        if (long.TryParse(expr, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return EraType.Int;
        if (double.TryParse(expr, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return EraType.Float;

        if (expr.Contains("..", StringComparison.Ordinal)) return EraType.String;
        if (expr.Contains("==", StringComparison.Ordinal) ||
            expr.Contains("~=", StringComparison.Ordinal) ||
            expr.Contains("<=", StringComparison.Ordinal) ||
            expr.Contains(">=", StringComparison.Ordinal) ||
            expr.StartsWith("not ", StringComparison.Ordinal))
        {
            return EraType.Bool;
        }

        if (expr.Contains('+') || expr.Contains('-') || expr.Contains('*') || expr.Contains('/'))
        {
            return EraType.Float;
        }

        if (expr.StartsWith('{') && expr.EndsWith('}'))
        {
            var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
            PopulateInlineTableFields(expr, fields, catalog, resolvedClasses, aliases);
            if (fields.Count > 0) return new ObjectShapeType(fields);
        }

        return EraType.Any;
    }

    internal static EraType ParseLuaType(
        string raw,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases,
        IReadOnlyList<string>? activeGenerics)
    {
        string s = raw.Trim();
        if (s.Length == 0) return EraType.Any;

        // 剥离外层括号
        if (s.StartsWith('(') && s.EndsWith(')') && IsBalanced(s[1..^1]))
        {
            s = s[1..^1].Trim();
        }

        // 处理可空后缀 T?
        if (s.EndsWith('?'))
        {
            return ParseLuaType(s[..^1], catalog, resolvedClasses, aliases, activeGenerics).MakeNullable();
        }

        // 处理数组后缀 T[]
        if (s.EndsWith("[]", StringComparison.Ordinal))
        {
            return new ArrayType(ParseLuaType(s[..^2], catalog, resolvedClasses, aliases, activeGenerics));
        }

        // 处理联合类型 A | B（特别处理 T | nil -> T?，字面量联合 -> string）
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

            if (nonNil.All(p => (p.StartsWith('"') && p.EndsWith('"')) || (p.StartsWith('\'') && p.EndsWith('\''))))
            {
                return nullable ? EraType.String.MakeNullable() : EraType.String;
            }

            var first = ParseLuaType(nonNil[0], catalog, resolvedClasses, aliases, activeGenerics);
            return nullable ? first.MakeNullable() : first;
        }

        // 处理函数类型：fun(a: integer, b?: string): boolean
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

        // 处理 table<K, V>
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

        // 处理结构化表类型 { x: integer, y: number }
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

        // 泛型参数名（如 T / R）
        if (activeGenerics is not null && activeGenerics.Contains(s))
        {
            return new TypeParamType(s);
        }

        // 别名展开
        if (aliases.TryGetValue(s, out var aliasTarget))
        {
            return ParseLuaType(aliasTarget, catalog, resolvedClasses, aliases, activeGenerics);
        }

        // 内建原始类型
        switch (s.ToLowerInvariant())
        {
            case "integer" or "int": return EraType.Int;
            case "number" or "float": return EraType.Float;
            case "boolean" or "bool": return EraType.Bool;
            case "string": return EraType.String;
            case "nil" or "void": return EraType.Void;
            case "any" or "unknown" or "table" or "function" or "thread" or "userdata": return EraType.Any;
        }

        // 去掉泛型实参部分查找宿主类（如 Box<integer> -> Box）
        string baseLookup = s.Contains('<') ? s[..s.IndexOf('<')].Trim() : s;
        if (resolvedClasses.TryGetValue(baseLookup, out var clsObj)) return clsObj;
        if (catalog.NamedTypes.TryGetValue(baseLookup, out var catType)) return catType;

        return EraType.Any;
    }

    private static void AttachMemberToOwner(
        string owner,
        string memberName,
        EraType memberType,
        Dictionary<string, string> localVarToClass,
        Dictionary<string, Dictionary<string, EraType>> localModules,
        Dictionary<string, Dictionary<string, EraType>> globalModules,
        Dictionary<string, HostObjectType> resolvedClasses,
        HostTypeCatalog catalog)
    {
        if (localVarToClass.TryGetValue(owner, out var clsName) && resolvedClasses.TryGetValue(clsName, out var clsObj))
        {
            SetMember(clsObj, memberName, memberType);
            return;
        }

        if (resolvedClasses.TryGetValue(owner, out var directCls))
        {
            SetMember(directCls, memberName, memberType);
            return;
        }

        if (localModules.TryGetValue(owner, out var locMod))
        {
            locMod[memberName] = memberType;
            return;
        }

        if (globalModules.TryGetValue(owner, out var globMod))
        {
            globMod[memberName] = memberType;
            return;
        }

        if (catalog.Globals.TryGetValue(owner, out var existingGlobal) && existingGlobal is HostObjectType existingHot)
        {
            SetMember(existingHot, memberName, memberType);
            return;
        }

        var freshDict = new Dictionary<string, EraType>(StringComparer.Ordinal) { [memberName] = memberType };
        globalModules[owner] = freshDict;
        var freshObj = new HostObjectType(owner, freshDict);
        catalog.RegisterType(owner, freshObj);
        catalog.RegisterGlobal(owner, freshObj);
    }

    private static void SetMember(HostObjectType obj, string name, EraType type)
    {
        if (obj.Members is Dictionary<string, EraType> dict)
        {
            dict[name] = type;
        }
    }

    private static void PopulateInlineTableFields(
        string tableText,
        HostObjectType target,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases)
    {
        if (target.Members is Dictionary<string, EraType> dict)
        {
            PopulateInlineTableFields(tableText, dict, catalog, resolvedClasses, aliases);
        }
    }

    private static void PopulateInlineTableFields(
        string tableText,
        Dictionary<string, EraType> target,
        HostTypeCatalog catalog,
        Dictionary<string, HostObjectType> resolvedClasses,
        Dictionary<string, string> aliases)
    {
        string trimmed = tableText.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return;
        string inside = trimmed[1..^1].Trim();
        if (inside.Length == 0) return;

        foreach (string item in SplitTopLevel(inside, ','))
        {
            int eq = item.IndexOf('=');
            if (eq <= 0) continue;
            string k = item[..eq].Trim();
            string v = item[(eq + 1)..].Trim();
            if (IsIdent(k))
            {
                target[k] = InferLuaLiteralOrExprType(v, catalog, resolvedClasses, aliases);
            }
        }
    }

    private static List<string> ExtractStringLiterals(string expr)
    {
        var result = new List<string>();
        foreach (string part in SplitTopLevel(expr, '|'))
        {
            string p = part.Trim();
            if (p.Length >= 2 && ((p[0] == '"' && p[^1] == '"') || (p[0] == '\'' && p[^1] == '\'')))
            {
                result.Add(p[1..^1]);
            }
        }

        return result;
    }

    private static string StripTrailingComment(string text)
    {
        // 去掉 EmmyLua/LuaLS 类型后面的 `# 描述` 或 `-- 描述` 或空格后的纯说明文字
        string s = text.Trim();
        int hash = FindTopLevelChar(s, '#');
        if (hash >= 0) s = s[..hash].Trim();
        int comment = s.IndexOf("--", StringComparison.Ordinal);
        if (comment >= 0) s = s[..comment].Trim();
        int at = FindTopLevelChar(s, '@');
        if (at >= 0) s = s[..at].Trim();
        return s;
    }

    private static string StripInlineLuaComment(string text)
    {
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            else if (!inDouble && !inSingle && c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                return text[..i].Trim();
            }
        }

        return text.Trim();
    }

    private static List<string> SplitTopLevel(string text, char sep)
    {
        var parts = new List<string>();
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '<' or '{' or '[') depth++;
            else if (c is ')' or '>' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (c == sep && depth == 0)
            {
                parts.Add(text[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(text[start..].Trim());
        return parts;
    }

    private static int FindTopLevelChar(string text, char target)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '<' or '{' or '[') depth++;
            else if (c is ')' or '>' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (c == target && depth == 0) return i;
        }

        return -1;
    }

    private static int FindMatchingClose(string text, int openIndex, char open, char close)
    {
        int depth = 0;
        for (int i = openIndex; i < text.Length; i++)
        {
            if (text[i] == open) depth++;
            else if (text[i] == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static bool IsBalanced(string text)
    {
        int depth = 0;
        foreach (char c in text)
        {
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth < 0) return false;
            }
        }

        return depth == 0;
    }

    private static bool IsIdent(string s)
    {
        if (s.Length == 0 || !(char.IsLetter(s[0]) || s[0] == '_')) return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_')) return false;
        }

        return true;
    }

    private static bool IsIgnored(string rootDir, string filePath, IReadOnlySet<string> ignoreDirs)
    {
        string rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments[..^1])
        {
            if (ignoreDirs.Contains(seg)) return true;
        }

        return false;
    }

    [GeneratedRegex(@"^---@class\s+(?:\(exact\)\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<(?<generics>[^>]+)>)?(?:\s*:\s*(?<base>[A-Za-z_][A-Za-z0-9_]*))?")]
    private static partial Regex ClassTagRegex();

    [GeneratedRegex(@"^---@field\s+(?:(?:public|private|protected|package|readonly)\s+)*(?<name>[A-Za-z_][A-Za-z0-9_]*)(?<opt>\??)\s+(?<type>.+)$")]
    private static partial Regex FieldTagRegex();

    [GeneratedRegex(@"^---@alias\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s+(?<expr>.+)$")]
    private static partial Regex AliasTagRegex();

    [GeneratedRegex(@"^---@generic\s+(?<list>.+)$")]
    private static partial Regex GenericTagRegex();

    [GeneratedRegex(@"^---@param\s+(?<name>[A-Za-z_][A-Za-z0-9_]*|\.\.\.)(?<opt>\??)\s+(?<type>.+)$")]
    private static partial Regex ParamTagRegex();

    [GeneratedRegex(@"^---@return\s+(?<type>.+)$")]
    private static partial Regex ReturnTagRegex();

    [GeneratedRegex(@"^---@type\s+(?<type>.+)$")]
    private static partial Regex TypeTagRegex();

    [GeneratedRegex(@"^(?<local>local\s+)?function\s+(?:(?<owner>[A-Za-z_][A-Za-z0-9_]*)[.:])?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\((?<args>[^)]*)\)")]
    private static partial Regex FunctionDeclRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\.(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex MemberAssignRegex();

    [GeneratedRegex(@"^(?<local>local\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex VarAssignRegex();

    [GeneratedRegex(@"^return\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*$")]
    private static partial Regex ReturnIdentRegex();
}
