using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.LuaInterop;
using EraScript.Semantics;

namespace EraScript.CodeGen;

/// <summary>
/// 将校验通过的 <see cref="EraScriptFile"/> AST 降级发射为干净、零 Lua 标准库依赖的 Lua 代码，
/// 并同步生成 <see cref="EraSourceMap"/>。
/// </summary>
public sealed class LuaEmitter
{
    private enum ScopeKind { Block, Loop, Function }

    private sealed class FunctionLocalState
    {
        public int LocalCount;
        public int SpillSlot;
        public string? SpillTableVar;
    }

    private readonly StringBuilder _sb = new();
    private readonly EraSourceMap _sourceMap;
    private readonly TypeCheckResult _typeInfo;
    private readonly EraEmitOptions _options;
    private readonly Stack<(ScopeKind Kind, List<EraStmt> Defers)> _deferScopes = new();
    private readonly Stack<string> _fallthroughVarStack = new();
    private readonly Stack<(string? ContinueLabel, string? Lua51BreakFlag)> _loopControlStack = new();
    private readonly Stack<Dictionary<string, string>> _identRedirectScopes = new();
    private readonly Stack<FunctionLocalState> _fnStateStack = new();
    private readonly Dictionary<VarDeclStmt, (string ValVar, string InitVar)> _staticSlotMap = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<UsingStmt, string> _usingVarNames = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _exports = [];
    private readonly List<ConfigEntry> _fileDefaults = [];
    private int _indent;
    private int _currentLuaLine = 1;
    private int _tempCounter;

    private LuaEmitter(
        string filePath,
        TypeCheckResult typeInfo,
        EraEmitOptions? options = null,
        IReadOnlyList<ConfigEntry>? inheritedDefaults = null,
        EraSourceMap? sharedSourceMap = null)
    {
        _sourceMap = sharedSourceMap ?? new EraSourceMap(filePath);
        _typeInfo = typeInfo;
        _options = options ?? EraEmitOptions.Default;
        if (inheritedDefaults is not null)
        {
            _fileDefaults.AddRange(inheritedDefaults);
        }
    }

    private LuaEmitter CreateSubEmitter()
    {
        var sub = new LuaEmitter(_sourceMap.FilePath, _typeInfo, _options, sharedSourceMap: _sourceMap)
        {
            _tempCounter = _tempCounter,
        };
        // 继承外层词法重定向（static let / spill 局部变量）
        foreach (var scope in _identRedirectScopes.Reverse())
        {
            sub._identRedirectScopes.Push(new Dictionary<string, string>(scope, StringComparer.Ordinal));
        }

        return sub;
    }

    public static (string LuaCode, EraSourceMap SourceMap) Emit(
        EraScriptFile file,
        TypeCheckResult typeInfo,
        EraEmitOptions? options = null,
        IReadOnlyList<ConfigEntry>? inheritedDefaults = null)
    {
        var emitter = new LuaEmitter(file.FilePath, typeInfo, options, inheritedDefaults);
        emitter.EmitFile(file);
        return (emitter._sb.ToString(), emitter._sourceMap);
    }

    private string NextTemp(string prefix = "_t") => $"{prefix}_{++_tempCounter}";

    private void WriteLine(string text, SourceSpan? span = null)
    {
        if (span is { } s) _sourceMap.AddMapping(_currentLuaLine, s);
        if (_indent > 0 && text.Length > 0) _sb.Append(' ', _indent * 2);
        _sb.Append(text).Append('\n');
        _currentLuaLine++;
    }

    private void EmitFile(EraScriptFile file)
    {
        _deferScopes.Push((ScopeKind.Function, []));
        _identRedirectScopes.Push(new Dictionary<string, string>(StringComparer.Ordinal));
        var topState = new FunctionLocalState();
        int topLocalCount = CountTopLevelLocals(file.Declarations);
        if (_options.LocalSpillThreshold > 0 && topLocalCount > _options.LocalSpillThreshold)
        {
            topState.SpillTableVar = NextTemp("__era_locals");
            WriteLine($"local {topState.SpillTableVar} = {{}}");
        }

        _fnStateStack.Push(topState);
        bool endedWithReturn = false;

        try
        {
            foreach (var decl in file.Declarations)
            {
                EmitDecl(decl);
                endedWithReturn = decl is TopLevelStmtDecl { Statement: ReturnStmt };
            }

            if (!endedWithReturn)
            {
                EmitDefersInReverse(_deferScopes.Peek().Defers);
            }

            if (_exports.Count > 0)
            {
                WriteLine("return {");
                _indent++;
                foreach (var name in _exports)
                {
                    string luaExpr = ResolveIdent(name);
                    string luaIdent = SafeLuaIdent(name);
                    WriteLine(luaIdent == name && luaExpr == name ? $"{name} = {name}," : $"[{Quote(name)}] = {luaExpr},");
                }

                _indent--;
                WriteLine("}");
            }
        }
        finally
        {
            _fnStateStack.Pop();
            _identRedirectScopes.Pop();
            _deferScopes.Pop();
        }
    }

    private string SafeLuaIdent(string name)
    {
        string mangled = MangleLuaIdent(name);
        if (mangled != name)
        {
            _sourceMap.AddIdentifierMapping(mangled, name);
        }

        return mangled;
    }

    private string ResolveIdent(string name)
    {
        foreach (var scope in _identRedirectScopes)
        {
            if (scope.TryGetValue(name, out var mapped))
            {
                return mapped;
            }
        }

        return SafeLuaIdent(name);
    }

    private static string MangleLuaIdent(string name)
    {
        bool ascii = name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_');
        if (ascii)
        {
            for (int i = 1; i < name.Length; i++)
            {
                if (!(char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_')) { ascii = false; break; }
            }
        }

        if (ascii) return name;
        var sb = new StringBuilder("_u_");
        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
            else sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private void EmitDecl(EraDecl decl)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
                if (_options.EmitLuaAnnotations)
                {
                    EmitInterfaceLuaAnnotations(iface);
                }
                // 纯编译期契约，运行期零字节产物（启用注解时仅输出 EmmyLua/LuaLS 注释）
                break;

            case EnumDecl en:
                EmitEnumDecl(en);
                break;

            case ImportDecl imp:
            {
                string modVar = NextTemp("_mod");
                WriteLine($"local {modVar} = __era_import({Quote(imp.ModulePath)})", imp.Span);
                foreach (var name in imp.Names)
                {
                    WriteLine($"local {name} = {modVar}.{name}", imp.Span);
                }

                break;
            }

            case IncludeDecl inc:
                WriteLine($"__era_include({Quote(inc.Path)})", inc.Span);
                break;

            case DefaultsDecl def:
                _fileDefaults.AddRange(def.Entries);
                break;

            case ConfigDecl cfg:
                EmitConfigDecl(cfg);
                break;

            case RecordDecl rec:
                EmitRecordDecl(rec);
                break;

            case ClassDecl cls:
                EmitClassDecl(cls);
                break;

            case FunctionDecl fn:
                EmitFunctionDecl(fn);
                break;

            case TopLevelStmtDecl top:
                EmitStmt(top.Statement);
                if (top.IsExport && top.Statement is VarDeclStmt exportedVar)
                {
                    _exports.Add(exportedVar.Name);
                }

                break;
        }
    }

    private void EmitConfigDecl(ConfigDecl cfg)
    {
        var merged = new Dictionary<string, EraExpr>(StringComparer.Ordinal);
        foreach (var d in _fileDefaults) ApplyConfigEntry(merged, d);
        foreach (var e in cfg.Entries) ApplyConfigEntry(merged, e);

        string keyExpr = cfg.Key is not null ? Quote(cfg.Key) : "nil";
        WriteLine($"__era_register_config({Quote(cfg.Kind)}, {keyExpr}, {{", cfg.Span);
        _indent++;
        foreach (var (k, v) in merged)
        {
            WriteLine($"[{Quote(k)}] = {EmitExpr(v)},", v.Span);
        }

        foreach (var m in cfg.Methods)
        {
            string ps = EmitParamList(m.Parameters);
            WriteLine($"[{Quote(m.Name)}] = function({ps})", m.Span);
            _indent++;
            EmitFunctionBodyWithLocalTracking(m.Parameters, m.Body, m.Span, emitSandboxTick: false);
            _indent--;
            WriteLine("end,");
        }

        _indent--;
        WriteLine("})");
    }

    private static void ApplyConfigEntry(Dictionary<string, EraExpr> merged, ConfigEntry e)
    {
        if (e.Key.StartsWith("add_", StringComparison.Ordinal) && e.Key.Length > 4)
        {
            string baseKey = e.Key[4..];
            if (merged.TryGetValue(baseKey, out var existing))
            {
                if (existing is ObjectLiteralExpr || e.Value is ObjectLiteralExpr)
                {
                    var entries = new List<ObjectEntry>();
                    AppendAsObjectEntries(entries, existing, e.Span);
                    AppendAsObjectEntries(entries, e.Value, e.Span);
                    merged[baseKey] = new ObjectLiteralExpr(DeduplicateObjectEntries(entries), e.Span);
                }
                else
                {
                    merged[baseKey] = new ArrayLiteralExpr([new ArrayElement(true, existing), new ArrayElement(true, e.Value)], e.Span);
                }
            }
            else
            {
                merged[baseKey] = e.Value;
            }

            return;
        }

        if (e.Key.StartsWith("remove_", StringComparison.Ordinal) && e.Key.Length > 7 && e.Value is ArrayLiteralExpr removeArr)
        {
            string baseKey = e.Key[7..];
            if (merged.TryGetValue(baseKey, out var existingVal))
            {
                var toRemove = new HashSet<string>(
                    removeArr.Elements.Select(el => el.Expression is StringLiteralExpr sv ? sv.Value : null).Where(v => v is not null)!,
                    StringComparer.Ordinal);

                if (existingVal is ArrayLiteralExpr existingArr)
                {
                    var flattened = new List<ArrayElement>();
                    FlattenArrayElements(flattened, existingArr);
                    var kept = flattened
                        .Where(el => !(el.Expression is StringLiteralExpr sv && toRemove.Contains(sv.Value)))
                        .ToArray();
                    merged[baseKey] = new ArrayLiteralExpr(kept, existingArr.Span);
                    return;
                }

                if (existingVal is ObjectLiteralExpr existingObj)
                {
                    var kept = existingObj.Entries
                        .Where(oe => !(!oe.IsSpread && oe.Key is not null && toRemove.Contains(oe.Key)))
                        .ToArray();
                    merged[baseKey] = new ObjectLiteralExpr(kept, existingObj.Span);
                    return;
                }
            }

            return;
        }

        merged[e.Key] = e.Value;
    }

    private static void FlattenArrayElements(List<ArrayElement> target, ArrayLiteralExpr arr)
    {
        foreach (var el in arr.Elements)
        {
            if (el.IsSpread && el.Expression is ArrayLiteralExpr inner)
            {
                FlattenArrayElements(target, inner);
            }
            else
            {
                target.Add(el);
            }
        }
    }

    private static void AppendAsObjectEntries(List<ObjectEntry> target, EraExpr expr, SourceSpan span)
    {
        if (expr is ObjectLiteralExpr obj)
        {
            target.AddRange(obj.Entries);
        }
        else if (expr is ArrayLiteralExpr arr)
        {
            foreach (var el in arr.Elements)
            {
                if (el.IsSpread)
                {
                    AppendAsObjectEntries(target, el.Expression, span);
                }
                else if (el.Expression is StringLiteralExpr sv)
                {
                    target.Add(new ObjectEntry(false, sv.Value, new BoolLiteralExpr(true, sv.Span), sv.Span));
                }
            }
        }
        else
        {
            target.Add(new ObjectEntry(true, null, expr, span));
        }
    }

    private static IReadOnlyList<ObjectEntry> DeduplicateObjectEntries(List<ObjectEntry> entries)
    {
        var result = new List<ObjectEntry>(entries.Count);
        var keyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!entry.IsSpread && entry.Key is not null)
            {
                if (keyIndex.TryGetValue(entry.Key, out int idx))
                {
                    result[idx] = entry;
                }
                else
                {
                    keyIndex[entry.Key] = result.Count;
                    result.Add(entry);
                }
            }
            else
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private void EmitEnumDecl(EnumDecl en)
    {
        var entries = new List<string>(en.Members.Count);
        long nextVal = 0;
        foreach (var m in en.Members)
        {
            if (m.ExplicitValue is IntLiteralExpr iv)
            {
                nextVal = iv.Value;
                entries.Add($"{m.Name} = {nextVal++}");
            }
            else if (m.ExplicitValue is not null)
            {
                entries.Add($"{m.Name} = {EmitExpr(m.ExplicitValue)}");
            }
            else
            {
                entries.Add($"{m.Name} = {nextVal++}");
            }
        }

        if (_options.EmitLuaAnnotations)
        {
            WriteLine($"---@enum {en.Name}");
        }

        WriteLine($"local {en.Name} = {{ {string.Join(", ", entries)} }}", en.Span);
        if (en.IsExport) _exports.Add(en.Name);
    }

    private void EmitInterfaceLuaAnnotations(InterfaceDecl iface)
    {
        string genericSuffix = iface.TypeParameters is { Count: > 0 }
            ? $"<{string.Join(", ", iface.TypeParameters.Select(tp => tp.Name))}>"
            : "";
        WriteLine($"---@class {iface.Name}{genericSuffix}");
        foreach (var m in iface.Methods)
        {
            string ps = string.Join(", ", m.Parameters.Select(p => $"{p.Name}{(p.DefaultValue is not null ? "?" : "")}: {FormatTypeRefForLua(p.Type)}"));
            string ret = m.ReturnType is not null ? $": {FormatTypeRefForLua(m.ReturnType)}" : "";
            WriteLine($"---@field {m.Name} fun(self: {iface.Name}{genericSuffix}{(ps.Length > 0 ? ", " + ps : "")}){ret}");
        }
    }

    private void EmitRecordDecl(RecordDecl rec)
    {
        if (_options.EmitLuaAnnotations)
        {
            _typeInfo.Records.TryGetValue(rec.Name, out var recType);
            string genericSuffix = rec.TypeParameters is { Count: > 0 }
                ? $"<{string.Join(", ", rec.TypeParameters.Select(tp => tp.Name))}>"
                : "";
            WriteLine($"---@class {rec.Name}{genericSuffix}");
            foreach (var f in rec.Fields)
            {
                string fType = recType is not null && recType.Fields.TryGetValue(f.Name, out var ft)
                    ? LuaAnnotationEmitter.FormatLuaType(ft)
                    : FormatTypeRefForLua(f.Type);
                WriteLine($"---@field {f.Name} {fType}");
            }

            if (rec.TypeParameters is { Count: > 0 })
            {
                WriteLine($"---@generic {string.Join(", ", rec.TypeParameters.Select(tp => tp.Name))}");
            }

            foreach (var f in rec.Fields)
            {
                string fType = recType is not null && recType.Fields.TryGetValue(f.Name, out var ft)
                    ? LuaAnnotationEmitter.FormatLuaType(ft)
                    : FormatTypeRefForLua(f.Type);
                WriteLine($"---@param {f.Name}{(f.DefaultValue is not null ? "?" : "")} {fType}");
            }

            WriteLine($"---@return {rec.Name}{genericSuffix}");
        }

        string ps = string.Join(", ", rec.Fields.Select(f => f.Name));
        WriteLine($"local function {rec.Name}({ps})", rec.Span);
        _indent++;
        EmitParamDefaults(rec.Fields);
        var pairs = rec.Fields.Select(f => $"{f.Name} = {f.Name}");
        WriteLine($"return {{ __type = {Quote(rec.Name)}, {string.Join(", ", pairs)} }}", rec.Span);
        _indent--;
        WriteLine("end");
        if (rec.IsExport) _exports.Add(rec.Name);
    }

    private void EmitClassDecl(ClassDecl cls)
    {
        _typeInfo.Classes.TryGetValue(cls.Name, out var clsType);
        string clsGenericSuffix = cls.TypeParameters is { Count: > 0 }
            ? $"<{string.Join(", ", cls.TypeParameters.Select(tp => tp.Name))}>"
            : "";

        if (_options.EmitLuaAnnotations)
        {
            string ifaceSuffix = cls.ImplementedInterfaces.Count > 0
                ? $" : {string.Join(", ", cls.ImplementedInterfaces)}"
                : "";
            WriteLine($"---@class {cls.Name}{clsGenericSuffix}{ifaceSuffix}");
            foreach (var p in cls.PrimaryCtorParams)
            {
                string pType = clsType is not null && clsType.Members.TryGetValue(p.Name, out var pm)
                    ? LuaAnnotationEmitter.FormatLuaType(pm.Type)
                    : FormatTypeRefForLua(p.Type);
                WriteLine($"---@field {p.Name} {pType}");
            }

            foreach (var f in cls.Members.OfType<ClassFieldMember>())
            {
                string fType = clsType is not null && clsType.Members.TryGetValue(f.Name, out var fm)
                    ? LuaAnnotationEmitter.FormatLuaType(fm.Type)
                    : FormatTypeRefForLua(f.Type);
                WriteLine($"---@field {f.Name} {fType}");
            }
        }

        WriteLine($"local {cls.Name} = {{}}", cls.Span);
        WriteLine($"{cls.Name}.__index = {cls.Name}");

        // 主构造函数（或显式 constructor）
        var explicitCtor = cls.Members.OfType<ClassMethodMember>().FirstOrDefault(m => m.Name == "constructor");
        var ctorParams = explicitCtor is not null ? explicitCtor.Parameters : cls.PrimaryCtorParams;
        string ps = string.Join(", ", ctorParams.Select(p => p.Name));

        if (_options.EmitLuaAnnotations)
        {
            if (cls.TypeParameters is { Count: > 0 })
            {
                WriteLine($"---@generic {string.Join(", ", cls.TypeParameters.Select(tp => tp.Name))}");
            }

            foreach (var p in ctorParams)
            {
                string pType = clsType is not null && clsType.Members.TryGetValue(p.Name, out var pm)
                    ? LuaAnnotationEmitter.FormatLuaType(pm.Type)
                    : FormatTypeRefForLua(p.Type);
                WriteLine($"---@param {p.Name}{(p.DefaultValue is not null ? "?" : "")} {pType}");
            }

            WriteLine($"---@return {cls.Name}{clsGenericSuffix}");
        }

        WriteLine($"function {cls.Name}.new({ps})", cls.Span);
        _indent++;
        EmitParamDefaults(ctorParams);
        WriteLine($"local self = setmetatable({{ __type = {Quote(cls.Name)} }}, {cls.Name})");

        foreach (var p in cls.PrimaryCtorParams)
        {
            WriteLine($"self.{p.Name} = {p.Name}", p.Span);
        }

        foreach (var f in cls.Members.OfType<ClassFieldMember>().Where(f => !f.IsStatic && f.Initializer is not null))
        {
            WriteLine($"self.{f.Name} = {EmitExpr(f.Initializer!)}", f.Span);
        }

        if (explicitCtor is not null)
        {
            EmitBlockBody(explicitCtor.Body);
        }

        WriteLine("return self");
        _indent--;
        WriteLine("end");

        // 静态字段
        foreach (var sf in cls.Members.OfType<ClassFieldMember>().Where(f => f.IsStatic && f.Initializer is not null))
        {
            WriteLine($"{cls.Name}.{sf.Name} = {EmitExpr(sf.Initializer!)}", sf.Span);
        }

        // 计算属性 getter
        foreach (var prop in cls.Members.OfType<ClassPropertyMember>())
        {
            string sig = prop.IsStatic ? $"{cls.Name}.__get_{prop.Name}()" : $"{cls.Name}:__get_{prop.Name}()";
            WriteLine($"function {sig}", prop.Span);
            _indent++;
            if (prop.GetterExpr is not null)
            {
                WriteLine($"return {EmitExpr(prop.GetterExpr)}", prop.Span);
            }
            else if (prop.GetterBlock is not null)
            {
                EmitBlockBody(prop.GetterBlock, ScopeKind.Function);
            }

            _indent--;
            WriteLine("end");
        }

        // 实例方法与静态方法
        foreach (var method in cls.Members.OfType<ClassMethodMember>().Where(m => m.Name != "constructor"))
        {
            EmitHoistedStaticSlots(method.Body);
            if (_options.EmitLuaAnnotations)
            {
                FunctionType? mFnType = clsType is not null && clsType.Members.TryGetValue(method.Name, out var mm)
                    ? mm.Type as FunctionType
                    : null;
                EmitLuaFunctionHeaderAnnotations(method.Parameters, method.TypeParameters, method.ReturnType, mFnType);
            }

            string mps = EmitParamList(method.Parameters);
            string sig = method.IsStatic ? $"{cls.Name}.{method.Name}({mps})" : $"{cls.Name}:{method.Name}({mps})";
            WriteLine($"function {sig}", method.Span);
            _indent++;
            EmitFunctionBodyWithLocalTracking(method.Parameters, method.Body, method.Span, emitSandboxTick: _options.EmitSandboxGuard);
            _indent--;
            WriteLine("end");
        }

        if (cls.IsExport) _exports.Add(cls.Name);
    }

    private void EmitFunctionDecl(FunctionDecl fn)
    {
        EmitHoistedStaticSlots(fn.Body);
        if (_options.EmitLuaAnnotations)
        {
            _typeInfo.Functions.TryGetValue(fn.Name, out var fnType);
            EmitLuaFunctionHeaderAnnotations(fn.Parameters, fn.TypeParameters, fn.ReturnType, fnType);
        }

        string safeFnName = SafeLuaIdent(fn.Name);
        string ps = EmitParamList(fn.Parameters);
        WriteLine($"local function {safeFnName}({ps})", fn.Span);
        _indent++;
        EmitFunctionBodyWithLocalTracking(fn.Parameters, fn.Body, fn.Span, emitSandboxTick: _options.EmitSandboxGuard);
        _indent--;
        WriteLine("end");

        // 发射 C# 风格特性注册钩子：[Talk(priority: 250, once: true)] / [Duel("summon")]
        foreach (var attr in fn.Attributes)
        {
            var argEntries = new List<string>();
            int posIdx = 1;
            foreach (var arg in attr.Arguments)
            {
                if (arg.Name is not null)
                {
                    argEntries.Add($"{arg.Name} = {EmitExpr(arg.Value)}");
                }
                else
                {
                    argEntries.Add($"[{posIdx++}] = {EmitExpr(arg.Value)}");
                }
            }

            WriteLine($"__era_register_hook({Quote(attr.Name)}, {Quote(fn.Name)}, {{ {string.Join(", ", argEntries)} }}, {safeFnName})", attr.Span);
        }

        if (fn.IsExport) _exports.Add(fn.Name);
    }

    private void EmitLuaFunctionHeaderAnnotations(
        IReadOnlyList<EraParam> parameters,
        IReadOnlyList<EraTypeParam>? typeParams,
        EraTypeRef? explicitRet,
        FunctionType? inferredFn)
    {
        if (typeParams is { Count: > 0 })
        {
            string gList = string.Join(", ", typeParams.Select(tp =>
                tp.Constraint is not null ? $"{tp.Name} : {FormatTypeRefForLua(tp.Constraint)}" : tp.Name));
            WriteLine($"---@generic {gList}");
        }

        for (int i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            string pType = inferredFn is not null && i < inferredFn.Parameters.Count
                ? LuaAnnotationEmitter.FormatLuaType(inferredFn.Parameters[i].Type)
                : FormatTypeRefForLua(p.Type);
            WriteLine($"---@param {p.Name}{(p.DefaultValue is not null ? "?" : "")} {pType}");
        }

        if (inferredFn is not null && inferredFn.ReturnType != EraType.Void)
        {
            WriteLine($"---@return {LuaAnnotationEmitter.FormatLuaType(inferredFn.ReturnType)}");
        }
        else if (explicitRet is not null)
        {
            string r = FormatTypeRefForLua(explicitRet);
            if (r != "nil") WriteLine($"---@return {r}");
        }
    }

    private static string FormatTypeRefForLua(EraTypeRef? typeRef) => typeRef switch
    {
        null => "any",
        SimpleTypeRef s => s.Name switch
        {
            "int" => "integer",
            "float" => "number",
            "bool" => "boolean",
            "string" => "string",
            "void" => "nil",
            _ => s.Name,
        },
        NullableTypeRef n => $"{FormatTypeRefForLua(n.Inner)}?",
        ArrayTypeRef a => $"{FormatTypeRefForLua(a.Element)}[]",
        GenericTypeRef g when g.Name == "Map" && g.TypeArguments.Count == 2 =>
            $"table<{FormatTypeRefForLua(g.TypeArguments[0])}, {FormatTypeRefForLua(g.TypeArguments[1])}>",
        GenericTypeRef g => $"{g.Name}<{string.Join(", ", g.TypeArguments.Select(FormatTypeRefForLua))}>",
        FunctionTypeRef f =>
            $"fun({string.Join(", ", f.ParameterTypes.Select((pt, idx) => $"p{idx}: {FormatTypeRefForLua(pt)}"))}): {FormatTypeRefForLua(f.ReturnType)}",
        _ => "any",
    };

    private string EmitParamList(IReadOnlyList<EraParam> parameters) =>
        string.Join(", ", parameters.Select(p => p.IsParams ? "..." : SafeLuaIdent(p.Name)));

    private void EmitParamDefaults(IReadOnlyList<EraParam> parameters)
    {
        foreach (var p in parameters)
        {
            string safeName = SafeLuaIdent(p.Name);
            if (_identRedirectScopes.Count > 0)
            {
                _identRedirectScopes.Peek()[p.Name] = safeName;
            }

            if (p.IsParams)
            {
                WriteLine($"local {safeName} = {{ ... }}", p.Span);
            }
            else if (p.DefaultValue is not null)
            {
                WriteLine($"if {safeName} == nil then {safeName} = {EmitExpr(p.DefaultValue)} end", p.Span);
            }
        }
    }

    private void EmitHoistedStaticSlots(BlockStmt body)
    {
        var statics = new List<VarDeclStmt>();
        CollectStaticDecls(body.Statements, statics);
        foreach (var sd in statics)
        {
            string valVar = NextTemp($"__era_st_{SafeLuaIdent(sd.Name)}");
            string initVar = NextTemp("__era_st_init");
            _staticSlotMap[sd] = (valVar, initVar);
            WriteLine($"local {valVar} = nil", sd.Span);
            WriteLine($"local {initVar} = false", sd.Span);
        }
    }

    private static void CollectStaticDecls(IReadOnlyList<EraStmt> stmts, List<VarDeclStmt> acc)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case VarDeclStmt { IsStatic: true } v:
                    acc.Add(v);
                    break;
                case BlockStmt b:
                    CollectStaticDecls(b.Statements, acc);
                    break;
                case IfStmt i:
                    CollectStaticDecls([i.ThenBranch], acc);
                    if (i.ElseBranch is not null) CollectStaticDecls([i.ElseBranch], acc);
                    break;
                case WhileStmt w:
                    CollectStaticDecls(w.Body.Statements, acc);
                    break;
                case ForOfStmt f:
                    CollectStaticDecls(f.Body.Statements, acc);
                    break;
                case ForRangeStmt fr:
                    CollectStaticDecls(fr.Body.Statements, acc);
                    break;
                case LuaForNumericStmt lf:
                    CollectStaticDecls(lf.Body.Statements, acc);
                    break;
                case LuaForInStmt lfi:
                    CollectStaticDecls(lfi.Body.Statements, acc);
                    break;
                case RepeatUntilStmt ru:
                    CollectStaticDecls(ru.Body.Statements, acc);
                    break;
                case SwitchStmt sw:
                    foreach (var c in sw.Cases) CollectStaticDecls(c.Statements, acc);
                    break;
            }
        }
    }

    private void EmitFunctionBodyWithLocalTracking(
        IReadOnlyList<EraParam> parameters,
        BlockStmt body,
        SourceSpan span,
        bool emitSandboxTick)
    {
        int paramCount = parameters.Count + (parameters.Any(p => p.IsParams) ? 1 : 0);
        int estimatedLocals = paramCount + CountDeclaredLocals(body.Statements);
        var fnState = new FunctionLocalState { LocalCount = paramCount };

        _fnStateStack.Push(fnState);
        _identRedirectScopes.Push(new Dictionary<string, string>(StringComparer.Ordinal));
        try
        {
            if (emitSandboxTick) WriteLine($"__era_tick({span.Line})", span);
            if (_options.LocalSpillThreshold > 0 && estimatedLocals > _options.LocalSpillThreshold)
            {
                fnState.SpillTableVar = NextTemp("__era_locals");
                WriteLine($"local {fnState.SpillTableVar} = {{}}", span);
            }

            EmitParamDefaults(parameters);
            EmitBlockBody(body, ScopeKind.Function);
        }
        finally
        {
            _identRedirectScopes.Pop();
            _fnStateStack.Pop();
        }
    }

    private void EmitLocalBinding(string name, string initLua, bool isConst, SourceSpan span)
    {
        var fnState = _fnStateStack.Count > 0 ? _fnStateStack.Peek() : null;
        if (fnState is not null)
        {
            fnState.LocalCount++;
            if (fnState.SpillTableVar is not null && fnState.LocalCount > _options.LocalSpillThreshold)
            {
                string key = $"_{++fnState.SpillSlot}_{SafeLuaIdent(name)}";
                string target = $"{fnState.SpillTableVar}.{key}";
                WriteLine($"{target} = {initLua}", span);
                if (_identRedirectScopes.Count > 0)
                {
                    _identRedirectScopes.Peek()[name] = target;
                }

                return;
            }
        }

        string safeName = SafeLuaIdent(name);
        string constAttr = isConst && _options.Target.SupportsConstAttribute() && _options.EmitLua54ConstAttributes
            ? " <const>"
            : "";
        WriteLine($"local {safeName}{constAttr} = {initLua}", span);
        if (_identRedirectScopes.Count > 0)
        {
            _identRedirectScopes.Peek()[name] = safeName;
        }
    }

    private static int CountTopLevelLocals(IReadOnlyList<EraDecl> decls)
    {
        int count = 0;
        foreach (var d in decls)
        {
            switch (d)
            {
                case FunctionDecl or RecordDecl or ClassDecl or EnumDecl:
                    count++;
                    break;
                case ImportDecl imp:
                    count += 1 + imp.Names.Count;
                    break;
                case TopLevelStmtDecl t:
                    count += CountDeclaredLocals([t.Statement]);
                    break;
            }
        }

        return count;
    }

    private static int CountDeclaredLocals(IReadOnlyList<EraStmt> stmts)
    {
        int count = 0;
        foreach (var s in stmts)
        {
            switch (s)
            {
                case VarDeclStmt { IsStatic: false }:
                    count++;
                    break;
                case DestructureObjectStmt dobj:
                    count += 1 + dobj.Names.Count;
                    break;
                case DestructureArrayStmt darr:
                    count += 1 + darr.Names.Count + (darr.RestName is not null ? 1 : 0);
                    break;
                case UsingStmt:
                    count++;
                    break;
                case BlockStmt b:
                    count += CountDeclaredLocals(b.Statements);
                    break;
                case IfStmt i:
                    count += CountDeclaredLocals([i.ThenBranch]);
                    if (i.ElseBranch is not null) count += CountDeclaredLocals([i.ElseBranch]);
                    break;
                case WhileStmt w:
                    count += CountDeclaredLocals(w.Body.Statements);
                    break;
                case ForOfStmt f:
                    count += 3 + CountDeclaredLocals(f.Body.Statements);
                    break;
                case ForRangeStmt fr:
                    count += 4 + CountDeclaredLocals(fr.Body.Statements);
                    break;
                case LuaForNumericStmt lf:
                    count += 1 + CountDeclaredLocals(lf.Body.Statements);
                    break;
                case LuaForInStmt lfi:
                    count += lfi.VarNames.Count + CountDeclaredLocals(lfi.Body.Statements);
                    break;
                case RepeatUntilStmt ru:
                    count += CountDeclaredLocals(ru.Body.Statements);
                    break;
                case SwitchStmt sw:
                    count += 3;
                    foreach (var c in sw.Cases) count += CountDeclaredLocals(c.Statements);
                    break;
            }
        }

        return count;
    }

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

        if (_options.Target.SupportsGoto())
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

        // Lua 5.1 降级：repeat ... until true + 外部 break 标志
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

    private string EmitExpr(EraExpr expr) => expr switch
    {
        IntLiteralExpr i => i.Value.ToString(CultureInfo.InvariantCulture),
        FloatLiteralExpr f => f.Value.ToString("R", CultureInfo.InvariantCulture),
        BoolLiteralExpr b => b.Value ? "true" : "false",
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
        var parts = tpl.Parts.Select(p => p.IsExpression && p.Expression is not null
            ? $"__era_str({EmitExpr(p.Expression)})"
            : Quote(p.RawText));
        return $"({string.Join(" .. ", parts)})";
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

    private string EmitObjectLiteral(ObjectLiteralExpr obj) => EmitObjectEntries(obj.Entries);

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

    private static string EmitComptimeValue(object? val) => val switch
    {
        null => "nil",
        bool b => b ? "true" : "false",
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        string s => Quote(s),
        IEnumerable<object?> list => $"{{ {string.Join(", ", list.Select(EmitComptimeValue))} }}",
        _ => "nil",
    };

    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }

        sb.Append('"');
        return sb.ToString();
    }
}
