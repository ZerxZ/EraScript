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

}
