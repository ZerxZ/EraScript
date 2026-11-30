using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.FileSystem;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

/// <summary>
/// 原生 Lua 文件 + EmmyLua / LuaLS 注解与**免注解 Lua 自动静态类型推导**加载器：
/// 直接读取任意 <c>.lua</c> 文件（含 <c>---@meta</c> 声明文件、EmmyLua/LuaLS 注解库或纯无注解 Lua 模块），
/// 自动解析 <c>---@class</c>/<c>---@field</c>/<c>---@alias</c>/<c>---@generic</c>/<c>---@param</c>/<c>---@return</c>/<c>---@type</c>，
/// 并对无注解 Lua 模块执行作用域感知的自动推导（多行表、匿名 <c>return { ... }</c>、函数赋值、局部常量/函数传播、参数用法推导与多分支返回值合并），
/// 直接注入 <see cref="HostTypeCatalog"/> 或产出 <see cref="EraModuleExports"/>（单点真源供编译器与 LSP 共享）。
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

        public void Clear()
        {
            TypeExpr = null;
            Generics.Clear();
            Params.Clear();
            ReturnTypeExpr = null;
        }
    }

    private sealed class AnalysisState(HostTypeCatalog catalog)
    {
        public HostTypeCatalog Catalog { get; } = catalog;
        public Dictionary<string, ClassDraft> ClassDrafts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HostObjectType> ResolvedClasses { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> LocalVarToClass { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, EraType>> LocalModules { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, EraType>> GlobalModules { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, EraType> LocalValues { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, EraType>? ReturnedModuleFields { get; set; }
        public HostObjectType? ReturnedClassType { get; set; }
    }

    public static void LoadFromFile(HostTypeCatalog catalog, string filePath)
    {
        string source = File.ReadAllText(filePath);
        LoadFromSource(catalog, source, filePath);
    }

    /// <summary>通过沙箱虚拟文件系统安全加载单个 <c>.lua</c> 文件。</summary>
    public static void LoadFromFileSystem(HostTypeCatalog catalog, IEraFileSystem fileSystem, string virtualPath)
    {
        string source = fileSystem.ReadAllText(virtualPath);
        LoadFromSource(catalog, source, virtualPath);
    }

    /// <summary>通过沙箱虚拟文件系统安全加载整个 Lua 目录。</summary>
    public static void LoadDirectoryFromFileSystem(
        HostTypeCatalog catalog,
        IEraFileSystem fileSystem,
        string virtualDirectory,
        bool recursive = true)
    {
        if (!fileSystem.DirectoryExists(virtualDirectory)) return;
        foreach (string file in fileSystem.EnumerateFiles(virtualDirectory, "*.lua", recursive))
        {
            LoadFromFileSystem(catalog, fileSystem, file);
        }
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

    /// <summary>
    /// 独立分析一份原生 <c>.lua</c> 模块源码并返回其导出符号表（<see cref="EraModuleExports"/>），
    /// 供 <see cref="EraScript.Workspace.EraWorkspace"/>、<see cref="EraTypeChecker"/> 与 LSP 统一消费。
    /// </summary>
    public static EraModuleExports AnalyzeModule(
        string luaSource,
        string filePath = "<memory>.lua",
        HostTypeCatalog? baseCatalog = null)
    {
        var tempCatalog = HostTypeCatalog.CreateStandalone();
        if (baseCatalog is not null)
        {
            foreach (var (k, v) in baseCatalog.NamedTypes)
            {
                if (!tempCatalog.NamedTypes.ContainsKey(k))
                {
                    tempCatalog.RegisterType(k, v);
                }
            }
        }

        var state = LoadCore(tempCatalog, luaSource, filePath);
        string stem = Path.GetFileNameWithoutExtension(filePath);

        var values = new Dictionary<string, EraType>(StringComparer.Ordinal);
        var namedTypes = new Dictionary<string, EraType>(StringComparer.Ordinal);

        if (state.ReturnedClassType is not null)
        {
            foreach (var (k, v) in state.ReturnedClassType.Members)
            {
                values[k] = v;
            }
        }
        else if (state.ReturnedModuleFields is not null)
        {
            foreach (var (k, v) in state.ReturnedModuleFields)
            {
                values[k] = v;
            }
        }
        else if (!string.IsNullOrWhiteSpace(stem) &&
                 tempCatalog.Globals.TryGetValue(stem, out var modObj) &&
                 modObj is HostObjectType hostMod)
        {
            foreach (var (k, v) in hostMod.Members)
            {
                values[k] = v;
            }
        }

        foreach (var (k, v) in tempCatalog.Globals)
        {
            if (!k.Equals(stem, StringComparison.Ordinal))
            {
                values.TryAdd(k, v);
            }
        }

        foreach (var (k, v) in state.ResolvedClasses)
        {
            namedTypes.TryAdd(k, v);
        }

        return new EraModuleExports(filePath, values, namedTypes);
    }

    public static void LoadFromSource(HostTypeCatalog catalog, string luaSource, string filePath = "<memory>.lua")
    {
        LoadCore(catalog, luaSource, filePath);
    }

    private static AnalysisState LoadCore(HostTypeCatalog catalog, string luaSource, string filePath)
    {
        string[] lines = luaSource.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var state = new AnalysisState(catalog);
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
                if (!state.ClassDrafts.TryGetValue(clsName, out var draft))
                {
                    draft = new ClassDraft(clsName, baseName);
                    state.ClassDrafts[clsName] = draft;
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
                state.Aliases[aliasName] = aliasExpr;

                if (aliasName.Equals("TalentKey", StringComparison.OrdinalIgnoreCase))
                {
                    var lits = ExtractStringLiterals(aliasExpr);
                    if (lits.Count > 0) catalog.AddTalents([.. lits]);
                }
                else if (aliasName.Equals("ExprKey", StringComparison.OrdinalIgnoreCase))
                {
                    var lits = ExtractStringLiterals(aliasExpr);
                    if (lits.Count > 0) catalog.AddDefaultExpressions([.. lits]);
                }
            }
        }

        // 先在 catalog 中占位全部 class（确保相互引用成员字段能解析为对应 HostObjectType）
        foreach (var (name, draft) in state.ClassDrafts)
        {
            if (catalog.NamedTypes.TryGetValue(name, out var existing) && existing is HostObjectType existingObj)
            {
                state.ResolvedClasses[name] = existingObj;
            }
            else
            {
                var created = new HostObjectType(name, draft.Members);
                state.ResolvedClasses[name] = created;
                catalog.RegisterType(name, created);
            }
        }

        // Pass 2: 作用域感知顶层解析（追踪 blockDepth，彻底避免函数体内部赋值与 return 污染模块导出！）
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("---@", StringComparison.Ordinal))
            {
                var clsMatch = ClassTagRegex().Match(trimmed);
                if (clsMatch.Success)
                {
                    currentClass = state.ClassDrafts[clsMatch.Groups["name"].Value];
                    pending.Clear();
                    continue;
                }

                var fieldMatch = FieldTagRegex().Match(trimmed);
                if (fieldMatch.Success && currentClass is not null)
                {
                    string fieldName = fieldMatch.Groups["name"].Value;
                    bool opt = fieldMatch.Groups["opt"].Value == "?";
                    string typeExpr = StripTrailingComment(fieldMatch.Groups["type"].Value);
                    var resolved = ParseLuaType(typeExpr, state, currentClass.GenericParams);
                    if (opt) resolved = resolved.MakeNullable();
                    SetMember(state.ResolvedClasses[currentClass.Name], fieldName, resolved);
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
                    pending.ReturnTypeExpr = StripTrailingComment(retMatch.Groups["type"].Value);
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

            string code = StripInlineLuaComment(trimmed);
            if (code.Length == 0) continue;

            // 1. 顶层函数声明：[local] function [owner.|: ]name(args) ... end
            var fnMatch = FunctionDeclRegex().Match(code);
            if (fnMatch.Success)
            {
                bool isLocal = fnMatch.Groups["local"].Success;
                string? owner = fnMatch.Groups["owner"].Success ? fnMatch.Groups["owner"].Value : null;
                string fnName = fnMatch.Groups["name"].Value;
                string rawParams = fnMatch.Groups["args"].Value;

                int endLine = FindMatchingBlockEnd(lines, i);
                var fnType = BuildFunctionType(rawParams, pending, lines, i, endLine, state);

                if (owner is not null)
                {
                    AttachMemberToOwner(owner, fnName, fnType, state);
                }
                else if (isLocal)
                {
                    state.LocalValues[fnName] = fnType;
                }
                else
                {
                    catalog.RegisterGlobal(fnName, fnType);
                }

                pending.Clear();
                currentClass = null;
                i = endLine;
                continue;
            }

            // 2. 成员函数/字段赋值：owner.field = expr 或 owner["field"] = expr
            var memberAssign = MemberAssignRegex().Match(code);
            var bracketAssign = !memberAssign.Success ? BracketMemberAssignRegex().Match(code) : null;
            if (memberAssign.Success || (bracketAssign is not null && bracketAssign.Success))
            {
                string owner = memberAssign.Success ? memberAssign.Groups["owner"].Value : bracketAssign!.Groups["owner"].Value;
                string field = memberAssign.Success ? memberAssign.Groups["field"].Value : bracketAssign!.Groups["field"].Value;
                string rhs = (memberAssign.Success ? memberAssign.Groups["rhs"].Value : bracketAssign!.Groups["rhs"].Value).Trim();

                EraType valType;
                int consumedEnd = i;

                var anonFn = AnonFunctionHeaderRegex().Match(rhs);
                if (anonFn.Success)
                {
                    consumedEnd = FindMatchingBlockEnd(lines, i);
                    valType = BuildFunctionType(anonFn.Groups["args"].Value, pending, lines, i, consumedEnd, state);
                }
                else if (pending.TypeExpr is not null)
                {
                    valType = ParseLuaType(pending.TypeExpr, state, null);
                    if (rhs.StartsWith('{')) consumedEnd = FindMatchingBraceEnd(lines, i);
                }
                else if (rhs.StartsWith('{'))
                {
                    var (tableFields, tableEnd) = ParseTableLiteralBlock(lines, i, rhs, state);
                    consumedEnd = tableEnd;
                    valType = tableFields.Count > 0
                        ? new ObjectShapeType(tableFields)
                        : new HostObjectType(field, tableFields);
                }
                else
                {
                    valType = InferLuaExprType(rhs, state, null);
                }

                AttachMemberToOwner(owner, field, valType, state);
                pending.Clear();
                currentClass = null;
                i = consumedEnd;
                continue;
            }

            // 3. 变量赋值：[local] name = expr（支持多行表字面量与匿名函数）
            var varAssign = VarAssignRegex().Match(code);
            if (varAssign.Success)
            {
                bool isLocal = varAssign.Groups["local"].Success;
                string varName = varAssign.Groups["name"].Value;
                string rhs = varAssign.Groups["rhs"].Value.Trim();
                int consumedEnd = i;

                var anonFn = AnonFunctionHeaderRegex().Match(rhs);
                if (anonFn.Success)
                {
                    consumedEnd = FindMatchingBlockEnd(lines, i);
                    var fnType = BuildFunctionType(anonFn.Groups["args"].Value, pending, lines, i, consumedEnd, state);
                    if (isLocal) state.LocalValues[varName] = fnType;
                    else catalog.RegisterGlobal(varName, fnType);
                    pending.Clear();
                    currentClass = null;
                    i = consumedEnd;
                    continue;
                }

                if (currentClass is not null && rhs.StartsWith('{'))
                {
                    var clsObj = state.ResolvedClasses[currentClass.Name];
                    var (tableFields, tableEnd) = ParseTableLiteralBlock(lines, i, rhs, state);
                    consumedEnd = tableEnd;
                    foreach (var (fk, fv) in tableFields) SetMember(clsObj, fk, fv);
                    if (isLocal) state.LocalVarToClass[varName] = currentClass.Name;
                    else catalog.RegisterGlobal(varName, clsObj);
                    currentClass = null;
                    pending.Clear();
                    i = consumedEnd;
                    continue;
                }

                if (pending.TypeExpr is not null)
                {
                    var t = ParseLuaType(pending.TypeExpr, state, null);
                    if (rhs.StartsWith('{')) consumedEnd = FindMatchingBraceEnd(lines, i);
                    if (isLocal)
                    {
                        if (t is HostObjectType hot) state.LocalVarToClass[varName] = hot.Name;
                        else state.LocalValues[varName] = t;
                    }
                    else
                    {
                        catalog.RegisterGlobal(varName, t);
                    }

                    pending.Clear();
                    currentClass = null;
                    i = consumedEnd;
                    continue;
                }

                if (rhs.StartsWith('{'))
                {
                    var (fields, tableEnd) = ParseTableLiteralBlock(lines, i, rhs, state);
                    consumedEnd = tableEnd;
                    if (isLocal)
                    {
                        state.LocalModules[varName] = fields;
                        state.LocalValues[varName] = new ObjectShapeType(fields);
                    }
                    else
                    {
                        state.GlobalModules[varName] = fields;
                        var modType = new HostObjectType(varName, fields);
                        catalog.RegisterType(varName, modType);
                        catalog.RegisterGlobal(varName, modType);
                    }
                }
                else
                {
                    var inferred = InferLuaExprType(rhs, state, null);
                    if (isLocal) state.LocalValues[varName] = inferred;
                    else catalog.RegisterGlobal(varName, inferred);
                }

                pending.Clear();
                currentClass = null;
                i = consumedEnd;
                continue;
            }

            // 4. 模块匿名表返回：return { a = 1, fn = function(x) return x + 1 end }
            if (code.StartsWith("return", StringComparison.Ordinal) &&
                code.Length > 6 &&
                char.IsWhiteSpace(code[6]))
            {
                string retExpr = code[6..].Trim();
                string stem = Path.GetFileNameWithoutExtension(filePath);

                if (retExpr.StartsWith('{'))
                {
                    var (fields, tableEnd) = ParseTableLiteralBlock(lines, i, retExpr, state);
                    state.ReturnedModuleFields = fields;
                    if (!string.IsNullOrWhiteSpace(stem) && !stem.StartsWith('<'))
                    {
                        var modObj = new HostObjectType(stem, fields);
                        catalog.RegisterType(stem, modObj);
                        catalog.RegisterGlobal(stem, modObj);
                    }

                    pending.Clear();
                    currentClass = null;
                    i = tableEnd;
                    continue;
                }

                // 5. 模块标识符返回：return M
                var retMod = ReturnIdentRegex().Match(code);
                if (retMod.Success)
                {
                    string retName = retMod.Groups["name"].Value;
                    if (state.LocalVarToClass.TryGetValue(retName, out var clsName) &&
                        state.ResolvedClasses.TryGetValue(clsName, out var clsObj))
                    {
                        state.ReturnedClassType = clsObj;
                        if (!string.IsNullOrWhiteSpace(stem) && !stem.StartsWith('<'))
                        {
                            catalog.RegisterGlobal(stem, clsObj);
                        }
                    }
                    else if (state.LocalModules.TryGetValue(retName, out var modFields))
                    {
                        state.ReturnedModuleFields = modFields;
                        if (!string.IsNullOrWhiteSpace(stem) && !stem.StartsWith('<'))
                        {
                            var modObj = new HostObjectType(stem, modFields);
                            catalog.RegisterType(stem, modObj);
                            catalog.RegisterGlobal(stem, modObj);
                        }
                    }
                    else if (state.GlobalModules.TryGetValue(retName, out var gModFields))
                    {
                        state.ReturnedModuleFields = gModFields;
                        if (!string.IsNullOrWhiteSpace(stem) && !stem.StartsWith('<'))
                        {
                            var modObj = new HostObjectType(stem, gModFields);
                            catalog.RegisterType(stem, modObj);
                            catalog.RegisterGlobal(stem, modObj);
                        }
                    }

                    pending.Clear();
                    currentClass = null;
                    continue;
                }
            }

            // 6. 顶层控制流块（if / for / while / do / repeat）：直接跳过其块体，避免内部语句误注册为模块全局
            if (CountBlockDelta(code) > 0)
            {
                i = FindMatchingBlockEnd(lines, i);
            }

            pending.Clear();
            currentClass = null;
        }

        // 处理 ---@class Child : Base 继承字段复制
        foreach (var (name, draft) in state.ClassDrafts)
        {
            if (draft.BaseName is not null &&
                state.ResolvedClasses.TryGetValue(name, out var childObj) &&
                (state.ResolvedClasses.TryGetValue(draft.BaseName, out var baseObj) ||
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

        return state;
    }

    // ------------------------------------------------------------------
    // 多行表字面量解析（支持嵌套表、内联与多行 function(...) ... end 与局部引用）
    // ------------------------------------------------------------------

    private static (Dictionary<string, EraType> Fields, int EndLine) ParseTableLiteralBlock(
        string[] lines,
        int startLine,
        string firstLineRhs,
        AnalysisState state)
    {
        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);

        // 单行完整表：{ a = 1, b = "hi", f = function(x) return x + 1 end }
        int openBraceOnFirst = firstLineRhs.IndexOf('{');
        if (openBraceOnFirst >= 0 && TryFindClosingBraceInSingleLine(firstLineRhs, openBraceOnFirst, out int closeOnFirst))
        {
            string singleTable = firstLineRhs[openBraceOnFirst..(closeOnFirst + 1)];
            PopulateInlineTableFields(singleTable, fields, state);
            return (fields, startLine);
        }

        // 多行表：逐行解析顶层字段，支持内嵌多行 function 与子表
        int braceDepth = CountBraceDelta(firstLineRhs);
        if (braceDepth <= 0)
        {
            PopulateInlineTableFields(firstLineRhs, fields, state);
            return (fields, startLine);
        }

        // 若首行 `{` 后同行已有条目（如 `local M = { a = 1,`），先解析首行内剩余部分
        if (openBraceOnFirst >= 0 && openBraceOnFirst + 1 < firstLineRhs.Length)
        {
            string rest = firstLineRhs[(openBraceOnFirst + 1)..].Trim().TrimEnd(',');
            if (rest.Length > 0) ParseSingleTableFieldSegment(rest, fields, state);
        }

        var fieldPending = new PendingAnnotations();
        int i = startLine + 1;
        for (; i < lines.Length && braceDepth > 0; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("---@", StringComparison.Ordinal))
            {
                CollectInlineAnnotation(trimmed, fieldPending);
                continue;
            }

            if (trimmed.StartsWith("--", StringComparison.Ordinal)) continue;

            string code = StripInlineLuaComment(trimmed);
            if (code.Length == 0) continue;

            if (braceDepth == 1)
            {
                // 匹配表内键值：key = expr 或 ["key"] = expr
                var kvMatch = TableFieldEntryRegex().Match(code);
                if (kvMatch.Success)
                {
                    string key = kvMatch.Groups["key"].Success ? kvMatch.Groups["key"].Value : kvMatch.Groups["bkey"].Value;
                    string val = kvMatch.Groups["val"].Value.Trim();

                    var anonFn = AnonFunctionHeaderRegex().Match(val);
                    if (anonFn.Success)
                    {
                        int fnEnd = FindMatchingBlockEnd(lines, i);
                        var fnType = BuildFunctionType(anonFn.Groups["args"].Value, fieldPending, lines, i, fnEnd, state);
                        fields[key] = fnType;
                        fieldPending.Clear();

                        // 统计函数最后一行 `end },` 中可能伴随的表闭合大括号
                        if (fnEnd > i)
                        {
                            string endCode = StripInlineLuaComment(lines[fnEnd]);
                            int endKw = endCode.LastIndexOf("end", StringComparison.Ordinal);
                            if (endKw >= 0 && endKw + 3 < endCode.Length)
                            {
                                braceDepth += CountBraceDelta(endCode[(endKw + 3)..]);
                            }
                        }
                        else
                        {
                            braceDepth += CountBraceDelta(code);
                        }

                        i = fnEnd;
                        if (braceDepth <= 0) return (fields, i);
                        continue;
                    }

                    if (val.StartsWith('{'))
                    {
                        var (subFields, subEnd) = ParseTableLiteralBlock(lines, i, val, state);
                        fields[key] = subFields.Count > 0 ? new ObjectShapeType(subFields) : EraType.Any;
                        fieldPending.Clear();
                        if (subEnd == i)
                        {
                            // 若闭合 `}` 后还有外层闭合 `}`
                            int afterSub = FindClosingBraceIndexInLine(val, 0);
                            if (afterSub >= 0 && afterSub + 1 < val.Length)
                            {
                                braceDepth += CountBraceDelta(val[(afterSub + 1)..]);
                            }
                        }
                        else
                        {
                            i = subEnd;
                        }

                        if (braceDepth <= 0) return (fields, i);
                        continue;
                    }

                    string cleanVal = val.TrimEnd(',', ';').Trim();
                    bool closesOuter = false;
                    if (cleanVal.EndsWith('}') && CountBraceDelta(cleanVal) < 0)
                    {
                        cleanVal = cleanVal[..^1].TrimEnd(',', ';').Trim();
                        closesOuter = true;
                    }

                    fields[key] = fieldPending.TypeExpr is not null
                        ? ParseLuaType(fieldPending.TypeExpr, state, null)
                        : InferLuaExprType(cleanVal, state, null);
                    fieldPending.Clear();

                    if (closesOuter)
                    {
                        braceDepth--;
                        if (braceDepth <= 0) return (fields, i);
                    }

                    continue;
                }
            }

            braceDepth += CountBraceDelta(code);
            if (braceDepth <= 0) return (fields, i);
        }

        return (fields, Math.Min(i, lines.Length - 1));
    }

    private static void CollectInlineAnnotation(string trimmed, PendingAnnotations pending)
    {
        var genericMatch = GenericTagRegex().Match(trimmed);
        if (genericMatch.Success)
        {
            foreach (string g in genericMatch.Groups["list"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                pending.Generics.Add(g.Trim());
            }

            return;
        }

        var paramMatch = ParamTagRegex().Match(trimmed);
        if (paramMatch.Success)
        {
            pending.Params.Add((
                paramMatch.Groups["name"].Value,
                StripTrailingComment(paramMatch.Groups["type"].Value),
                paramMatch.Groups["opt"].Value == "?"));
            return;
        }

        var retMatch = ReturnTagRegex().Match(trimmed);
        if (retMatch.Success)
        {
            pending.ReturnTypeExpr = StripTrailingComment(retMatch.Groups["type"].Value);
            return;
        }

        var typeMatch = TypeTagRegex().Match(trimmed);
        if (typeMatch.Success)
        {
            pending.TypeExpr = StripTrailingComment(typeMatch.Groups["type"].Value);
        }
    }

    // ------------------------------------------------------------------
    // 函数签名与函数体深度自动推导（参数用法推导 + 局部传播 + 多 return 合并）
    // ------------------------------------------------------------------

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

    private static void PopulateInlineTableFields(string tableText, Dictionary<string, EraType> target, AnalysisState state)
    {
        string trimmed = tableText.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}')) return;
        string inside = trimmed[1..^1].Trim();
        if (inside.Length == 0) return;

        foreach (string item in SplitTopLevel(inside, ','))
        {
            ParseSingleTableFieldSegment(item, target, state);
        }
    }

    private static void ParseSingleTableFieldSegment(string segment, Dictionary<string, EraType> target, AnalysisState state)
    {
        string item = segment.Trim();
        if (item.Length == 0) return;
        int eq = FindTopLevelChar(item, '=');
        if (eq <= 0) return;

        string rawKey = item[..eq].Trim();
        string val = item[(eq + 1)..].Trim();

        string? key = null;
        if (IsIdent(rawKey))
        {
            key = rawKey;
        }
        else if (rawKey.StartsWith('[') && rawKey.EndsWith(']'))
        {
            string inner = rawKey[1..^1].Trim();
            if (IsSingleStringLiteral(inner)) key = inner[1..^1];
        }

        if (key is not null)
        {
            target[key] = InferLuaExprType(val, state, null);
        }
    }

    private static int FindMatchingBlockEnd(string[] lines, int startLine)
    {
        int depth = 0;
        for (int i = startLine; i < lines.Length; i++)
        {
            string code = StripInlineLuaComment(lines[i]);
            if (code.Length == 0) continue;
            depth += CountBlockDelta(code);
            if (depth <= 0) return i;
        }

        return lines.Length - 1;
    }

    private static int FindMatchingBraceEnd(string[] lines, int startLine)
    {
        int depth = 0;
        for (int i = startLine; i < lines.Length; i++)
        {
            string code = StripInlineLuaComment(lines[i]);
            if (code.Length == 0) continue;
            depth += CountBraceDelta(code);
            if (depth <= 0) return i;
        }

        return lines.Length - 1;
    }

    private static int CountBlockDelta(string code)
    {
        string clean = StripStringLiterals(code);
        int delta = 0;
        foreach (Match m in BlockKeywordRegex().Matches(clean))
        {
            switch (m.Value)
            {
                case "function" or "then" or "do" or "repeat":
                    delta++;
                    break;
                case "end" or "until":
                    delta--;
                    break;
                case "elseif":
                    // `elseif ... then` 中的 `then` 会 +1，这里抵消 1，保持净增量为 0
                    delta--;
                    break;
            }
        }

        return delta;
    }

    private static int CountBraceDelta(string code)
    {
        int delta = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (c == '"' && !inSingle && (i == 0 || code[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || code[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c == '{') delta++;
            else if (c == '}') delta--;
        }

        return delta;
    }

    private static bool TryFindClosingBraceInSingleLine(string text, int openIndex, out int closeIndex)
    {
        closeIndex = FindClosingBraceIndexInLine(text, openIndex);
        return closeIndex >= 0;
    }

    private static int FindClosingBraceIndexInLine(string text, int openIndex)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = openIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static string StripStringLiterals(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && !inSingle && (i == 0 || text[i - 1] != '\\'))
            {
                inDouble = !inDouble;
                sb.Append(' ');
                continue;
            }

            if (c == '\'' && !inDouble && (i == 0 || text[i - 1] != '\\'))
            {
                inSingle = !inSingle;
                sb.Append(' ');
                continue;
            }

            sb.Append(inDouble || inSingle ? ' ' : c);
        }

        return sb.ToString();
    }

    private static bool IsSingleStringLiteral(string s)
    {
        if (s.Length < 2) return false;
        char q = s[0];
        if ((q != '"' && q != '\'') || s[^1] != q) return false;
        for (int i = 1; i < s.Length - 1; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }

            if (s[i] == q) return false;
        }

        return true;
    }

    private static bool ContainsTopLevelOperator(string expr, string op)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i <= expr.Length - op.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && expr.AsSpan(i, op.Length).SequenceEqual(op.AsSpan())) return true;
        }

        return false;
    }

    private static bool ContainsTopLevelSingleChar(string expr, char target)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && c == target)
            {
                // 跳过一元负号（位于开头）
                if (target == '-' && i == 0) continue;
                return true;
            }
        }

        return false;
    }

    private static int FindTopLevelKeyword(string expr, string keyword)
    {
        int depth = 0;
        bool inDouble = false;
        bool inSingle = false;
        for (int i = 0; i <= expr.Length - keyword.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && !inSingle && (i == 0 || expr[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble && (i == 0 || expr[i - 1] != '\\')) inSingle = !inSingle;
            if (inDouble || inSingle) continue;

            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && expr.AsSpan(i, keyword.Length).SequenceEqual(keyword.AsSpan()))
            {
                bool leftOk = i == 0 || !(char.IsLetterOrDigit(expr[i - 1]) || expr[i - 1] == '_');
                bool rightOk = i + keyword.Length >= expr.Length || !(char.IsLetterOrDigit(expr[i + keyword.Length]) || expr[i + keyword.Length] == '_');
                if (leftOk && rightOk) return i;
            }
        }

        return -1;
    }

    private static List<string> ExtractStringLiterals(string expr)
    {
        var result = new List<string>();
        foreach (string part in SplitTopLevel(expr, '|'))
        {
            string p = part.Trim();
            if (IsSingleStringLiteral(p))
            {
                result.Add(p[1..^1]);
            }
        }

        return result;
    }

    private static string StripTrailingComment(string text)
    {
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

    [GeneratedRegex(@"^function\s*\((?<args>[^)]*)\)")]
    private static partial Regex AnonFunctionHeaderRegex();

    [GeneratedRegex(@"\b(?:local\s+)?function\b")]
    private static partial Regex NestedFunctionStartRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\.(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex MemberAssignRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\[\s*[""'](?<field>[A-Za-z_][A-Za-z0-9_]*)[""']\s*\]\s*=\s*(?<rhs>.+)$")]
    private static partial Regex BracketMemberAssignRegex();

    [GeneratedRegex(@"^(?<local>local\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex VarAssignRegex();

    [GeneratedRegex(@"^local\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<rhs>.+)$")]
    private static partial Regex LocalVarAssignInFnRegex();

    [GeneratedRegex(@"^(?:(?<key>[A-Za-z_][A-Za-z0-9_]*)|\[\s*[""'](?<bkey>[A-Za-z_][A-Za-z0-9_]*)[""']\s*\])\s*=\s*(?<val>.+)$")]
    private static partial Regex TableFieldEntryRegex();

    [GeneratedRegex(@"^return\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*;?\s*$")]
    private static partial Regex ReturnIdentRegex();

    [GeneratedRegex(@"\b(?:function|then|do|repeat|end|until|elseif)\b")]
    private static partial Regex BlockKeywordRegex();

    [GeneratedRegex(@"^(?<callee>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)\s*\(.*\)$")]
    private static partial Regex CallExprRegex();

    [GeneratedRegex(@"^(?<owner>[A-Za-z_][A-Za-z0-9_]*)\.(?<field>[A-Za-z_][A-Za-z0-9_]*)$")]
    private static partial Regex MemberAccessExprRegex();
}
