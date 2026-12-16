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
public sealed partial class LuaEmitter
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
    private readonly EraFileKind _fileKind;
    private readonly TypeCheckResult _typeInfo;
    private readonly EraEmitOptions _options;
    private IReadOnlyDictionary<string, string>? _kojoTexts;
    private readonly IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? _baseConfigEntries;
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
        EraFileKind fileKind,
        TypeCheckResult typeInfo,
        EraEmitOptions? options = null,
        IReadOnlyList<ConfigEntry>? inheritedDefaults = null,
        EraSourceMap? sharedSourceMap = null,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? baseConfigEntries = null)
    {
        _sourceMap = sharedSourceMap ?? new EraSourceMap(filePath);
        _fileKind = fileKind;
        _typeInfo = typeInfo;
        _options = options ?? EraEmitOptions.Default;
        _baseConfigEntries = baseConfigEntries;
        if (inheritedDefaults is not null)
        {
            _fileDefaults.AddRange(inheritedDefaults);
        }
    }

    private LuaEmitter CreateSubEmitter()
    {
        var sub = new LuaEmitter(_sourceMap.FilePath, _fileKind, _typeInfo, _options, sharedSourceMap: _sourceMap, baseConfigEntries: _baseConfigEntries)
        {
            _tempCounter = _tempCounter,
            _kojoTexts = _kojoTexts,
            _kojoChoiceHandler = _kojoChoiceHandler,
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
        IReadOnlyList<ConfigEntry>? inheritedDefaults = null,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? baseConfigEntries = null)
    {
        var emitter = new LuaEmitter(file.FilePath, file.FileKind, typeInfo, options, inheritedDefaults, baseConfigEntries: baseConfigEntries);
        if (file.KojoTextReferences.Count > 0)
            emitter._kojoTexts = file.Declarations.OfType<KojoTextDecl>().ToDictionary(t => t.Key, t => t.Text, StringComparer.Ordinal);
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
            // 脚本模块和配置按加载时的偏好安装，先于导入、初始化和注册。
            // 返回空导出表，允许导入方在使用可选模块之前检查同一开关。
            if (file.FileKind != EraFileKind.Kojo && file.FileTags.Count > 0)
                WriteLine($"if not {EmitEventTagCheck(file.FileTags)} then return {{}} end");
            if (file.HasKojoChoices) EmitKojoChoiceHandler();
            var declarations = _fileKind == EraFileKind.Kojo
                ? BindKojoSections(file)
                : file.Declarations;
            foreach (var decl in declarations)
            {
                EmitDecl(decl);
                endedWithReturn = decl is TopLevelStmtDecl { Statement: ReturnStmt };
                if (endedWithReturn && _fileKind == EraFileKind.Kojo) break;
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
