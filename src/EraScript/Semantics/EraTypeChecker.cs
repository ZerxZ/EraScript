using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Lexing;

namespace EraScript.Semantics;

public sealed record UsingBindingInfo(UsingStmt Source, bool IsCharacterExpression);

public sealed class TypeCheckResult
{
    public IReadOnlyList<EraDiagnostic> Diagnostics { get; }
    public IReadOnlyDictionary<EraExpr, EraType> ExprTypes { get; }
    public IReadOnlyDictionary<string, ClassType> Classes { get; }
    public IReadOnlyDictionary<string, RecordType> Records { get; }
    public IReadOnlyDictionary<EraExpr, object?> ComptimeValues { get; }
    public IReadOnlyDictionary<IdentExpr, UsingBindingInfo> UsingBindings { get; }
    public IReadOnlyList<InferredTypeHint> TypeHints { get; }
    public IReadOnlyDictionary<string, FunctionType> Functions { get; }
    public IReadOnlyDictionary<string, EraType> TopLevelSymbols { get; }
    public EraModuleExports Exports { get; }
    internal IReadOnlyDictionary<CallExpr, IReadOnlyList<EraCallArg>> FragmentArguments { get; init; } = new Dictionary<CallExpr, IReadOnlyList<EraCallArg>>();

    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public TypeCheckResult(
        IReadOnlyList<EraDiagnostic> diagnostics,
        IReadOnlyDictionary<EraExpr, EraType> exprTypes,
        IReadOnlyDictionary<string, ClassType> classes,
        IReadOnlyDictionary<string, RecordType> records,
        IReadOnlyDictionary<EraExpr, object?> comptimeValues,
        IReadOnlyDictionary<IdentExpr, UsingBindingInfo> usingBindings,
        IReadOnlyList<InferredTypeHint>? typeHints = null,
        IReadOnlyDictionary<string, FunctionType>? functions = null,
        IReadOnlyDictionary<string, EraType>? topLevelSymbols = null,
        EraModuleExports? exports = null)
    {
        Diagnostics = diagnostics;
        ExprTypes = exprTypes;
        Classes = classes;
        Records = records;
        ComptimeValues = comptimeValues;
        UsingBindings = usingBindings;
        TypeHints = typeHints ?? [];
        Functions = functions ?? new Dictionary<string, FunctionType>(StringComparer.Ordinal);
        TopLevelSymbols = topLevelSymbols ?? new Dictionary<string, EraType>(StringComparer.Ordinal);
        Exports = exports ?? EraModuleExports.Empty("<unknown>");
    }
}

/// <summary>
/// 渐进式双向类型推导与泛型静态检查器：
/// 兼具动态语言的书写自由（所有类型标注均非强制，变量/返回值/对象形状/泛型实参自动推导）
/// 与静态语言的精准提示（成员拼写检查、空安全窄化、不可变保护、泛型约束校验与 Inlay Type Hints）。
/// </summary>
public sealed partial class EraTypeChecker
{
    private sealed record SymbolInfo(string Name, EraType Type, bool IsConst);

    private sealed class Scope(Scope? parent, CatalogReads? reads = null)
    {
        private readonly Dictionary<string, SymbolInfo> _symbols = new(StringComparer.Ordinal);
        public Scope? Parent { get; } = parent;
        public List<(UsingStmt Stmt, EraType TargetType)> Usings { get; } = [];

        public void Define(string name, EraType type, bool isConst = false) =>
            _symbols[name] = new SymbolInfo(name, type, isConst);

        public bool UpdateExisting(string name, EraType newType)
        {
            if (_symbols.TryGetValue(name, out var existing))
            {
                _symbols[name] = existing with { Type = newType };
                return true;
            }

            return Parent?.UpdateExisting(name, newType) ?? false;
        }

        public SymbolInfo? Lookup(string name)
        {
            // 只有全局作用域带有读取记录，局部变量不会产生项目依赖。
            reads?.Globals.Add(name);
            return _symbols.TryGetValue(name, out var symbol) ? symbol : Parent?.Lookup(name);
        }

        public IReadOnlyDictionary<string, EraType> SnapshotLocalTypes() =>
            _symbols.ToDictionary(kv => kv.Key, kv => kv.Value.Type, StringComparer.Ordinal);

        public IEnumerable<(UsingStmt Stmt, EraType TargetType)> EnumerateUsings()
        {
            foreach (var u in Usings) yield return u;
            if (Parent is not null)
            {
                foreach (var pu in Parent.EnumerateUsings()) yield return pu;
            }
        }
    }

    internal CatalogReads? Reads { get; init; }

    private readonly HostTypeCatalog _catalog;
    private readonly IReadOnlyDictionary<string, object?>? _comptimeDefines;
    private readonly bool _strictFileSeparation;
    private readonly IReadOnlyDictionary<string, EraModuleExports>? _importedModules;
    private readonly bool _strictRelativeImports;
    private readonly IEraFileSystem? _fileSystem;
    private readonly bool _enforceWorkspaceBoundary;
    private readonly string? _virtualFilePathOverride;
    private string _currentFilePath = "<memory>.ers";
    private readonly List<EraDiagnostic> _diagnostics = [];
    private readonly List<InferredTypeHint> _typeHints = [];
    private readonly Dictionary<EraExpr, EraType> _exprTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, ClassType> _classes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClassDecl> _classDecls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecordType> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InterfaceType> _interfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EnumType> _enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FunctionType> _functions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FunctionDecl> _functionDecls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraTalentDefinition> _localTalents = new(StringComparer.Ordinal);
    private readonly Dictionary<EraExpr, object?> _comptimeValues = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IdentExpr, UsingBindingInfo> _usingBindings = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Dictionary<string, TypeParamType>> _typeParamScopes = new();
    private readonly Stack<List<EraType>> _returnTypeCollectors = new();
    private readonly HashSet<string> _speculativeCallStack = new(StringComparer.Ordinal);
    private readonly ComptimeEvaluator _comptime = new();
    private Scope _globalScope = new(null);
    private ClassType? _currentClass;
    private int _switchStmtDepth;
    private bool _suppressDiagnostics;

    public EraTypeChecker(
        HostTypeCatalog? catalog = null,
        IReadOnlyDictionary<string, object?>? comptimeDefines = null,
        bool strictFileSeparation = false,
        IReadOnlyDictionary<string, EraModuleExports>? importedModules = null,
        bool strictRelativeImports = false,
        IEraFileSystem? fileSystem = null,
        bool enforceWorkspaceBoundary = false,
        string? virtualFilePath = null)
    {
        _catalog = catalog ?? HostTypeCatalog.CreateDefault();
        _comptimeDefines = comptimeDefines;
        _strictFileSeparation = strictFileSeparation;
        _importedModules = importedModules;
        _strictRelativeImports = strictRelativeImports;
        _fileSystem = fileSystem;
        _enforceWorkspaceBoundary = enforceWorkspaceBoundary || fileSystem is not null;
        _virtualFilePathOverride = virtualFilePath;
        if (comptimeDefines is not null)
        {
            foreach (var (k, v) in comptimeDefines)
            {
                _comptime.RegisterConst(k, v);
            }
        }
    }

    public TypeCheckResult Check(EraScriptFile file)
    {
        _globalScope = new Scope(null, Reads);
        foreach (var (name, type) in _catalog.Globals)
        {
            _globalScope.Define(name, type, isConst: true);
        }

        // .erk 口上文件约定：若位于 kojo/<chara_key>/...erk 下，自动将 self 与 <chara_key> 绑定为 Chara 类型
        if (file.FileKind == EraFileKind.Kojo && _catalog.NamedTypes.TryGetValue("Chara", out var kojoCharaType))
        {
            if (_globalScope.Lookup("self") is null)
            {
                _globalScope.Define("self", kojoCharaType, isConst: true);
            }

            string? boundChara = EraFileKindExtensions.InferKojoCharacterKey(file.FilePath);
            if (!string.IsNullOrEmpty(boundChara) && _globalScope.Lookup(boundChara) is null)
            {
                _globalScope.Define(boundChara, kojoCharaType, isConst: true);
            }
        }

        if (_comptimeDefines is not null)
        {
            foreach (var (name, val) in _comptimeDefines)
            {
                EraType t = val switch
                {
                    long or int => EraType.Int,
                    double or float => EraType.Float,
                    bool => EraType.Bool,
                    string => EraType.String,
                    _ => EraType.Any,
                };
                _globalScope.Define(name, t, isConst: true);
            }
        }

        // 第 0 遍：按文件后缀（.erc / .erk / .ers）校验架构分层边界、废弃方括号特性写法以及禁止自定义泛型/类型体操（ERA223）
        ValidateFileRoleBoundaries(file);
        ValidateLegacyBracketAttributes(file);
        ValidateReadabilityAndNoTypeGymnastics(file);

        // 第 1 遍：预登记所有枚举、接口、记录、类、函数与配置角色符号（支持前向引用与泛型互引用）
        PredeclareTypesAndSymbols(file, _globalScope);

        var locals = file.KojoLocals.ToLookup(v => v.SectionLine, v => v.Name);
        // 第 2 遍：按源码顺序检查声明体与顶层语句（保留闭包捕获顶层变量的准确类型，并支持顶层早返回空安全窄化）
        foreach (var decl in file.Declarations)
        {
            if (locals.Count != 0 && decl is FunctionDecl fn)
                _sectionLocals = locals[fn.Span.Line].ToHashSet(StringComparer.Ordinal);
            CheckDecl(decl, _globalScope);
            _sectionLocals = null;
            if (decl is TopLevelStmtDecl { Statement: IfStmt ifNull } && AlwaysExits(ifNull.ThenBranch))
            {
                ApplyEarlyReturnNullNarrowing(ifNull.Condition, _globalScope);
            }
        }

        foreach (var condition in file.KojoConditions) CheckCondition(condition, condition.Value);
        if (file.FileKind == EraFileKind.Kojo) CheckStoryFlow(file);
        var exports = BuildModuleExports(file, _globalScope);

        return new TypeCheckResult(
            _diagnostics,
            _exprTypes,
            _classes,
            _records,
            _comptimeValues,
            _usingBindings,
            _typeHints,
            _functions,
            _globalScope.SnapshotLocalTypes(),
            exports) { FragmentArguments = _fragmentArguments };
    }

    private EraModuleExports BuildModuleExports(EraScriptFile file, Scope globalScope)
    {
        var values = new Dictionary<string, EraType>(StringComparer.Ordinal);
        var namedTypes = new Dictionary<string, EraType>(StringComparer.Ordinal);
        var classDecls = new Dictionary<string, ClassDecl>(StringComparer.Ordinal);
        var functionDecls = new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);

        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl { IsExport: true } fn:
                    if (_functions.TryGetValue(fn.Name, out var fnType)) values[fn.Name] = fnType;
                    else if (globalScope.Lookup(fn.Name) is { } fnSym) values[fn.Name] = fnSym.Type;
                    functionDecls[fn.Name] = fn;
                    break;

                case RecordDecl { IsExport: true } rec:
                    if (_records.TryGetValue(rec.Name, out var recType)) namedTypes[rec.Name] = recType;
                    if (globalScope.Lookup(rec.Name) is { } recCtor) values[rec.Name] = recCtor.Type;
                    break;

                case ClassDecl { IsExport: true } cls:
                    if (_classes.TryGetValue(cls.Name, out var clsType))
                    {
                        namedTypes[cls.Name] = clsType;
                        values[cls.Name] = clsType;
                    }

                    classDecls[cls.Name] = cls;
                    break;

                case InterfaceDecl { IsExport: true } iface:
                    if (_interfaces.TryGetValue(iface.Name, out var ifaceType)) namedTypes[iface.Name] = ifaceType;
                    break;

                case EnumDecl { IsExport: true } en:
                    if (_enums.TryGetValue(en.Name, out var enumType))
                    {
                        namedTypes[en.Name] = enumType;
                        values[en.Name] = enumType;
                    }

                    break;

                case TopLevelStmtDecl { IsExport: true, Statement: VarDeclStmt v }:
                    values[v.Name] = globalScope.Lookup(v.Name)?.Type ?? EraType.Any;
                    break;
            }
        }

        return new EraModuleExports(file.FilePath, values, namedTypes, classDecls, functionDecls);
    }

    private bool IsKojoHookAttribute(string name) =>
        _catalog.IsKojoHookAttribute(name);

    private bool TryGetHookDefaultContextType(IReadOnlyList<EraAttribute> attributes, out EraType contextType)
    {
        foreach (var attr in attributes)
        {
            if (_catalog.TryGetHookDefaultContextType(attr.Name, out contextType))
            {
                return true;
            }
        }

        contextType = EraType.Any;
        return false;
    }

    private static readonly HashSet<string> ForbiddenTypeOrMetaOps = new(StringComparer.Ordinal)
    {
        "setmetatable",
        "getmetatable",
        "rawget",
        "rawset",
        "rawequal",
        "rawlen",
        "typeof",
        "keyof",
    };

    private void ValidateReadabilityAndNoTypeGymnastics(EraScriptFile file)
    {
        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case FunctionDecl { TypeParameters.Count: > 0 } fn:
                    Report("ERA223", DiagnosticSeverity.Error,
                        $"EraScript 面向沉浸式游戏脚本开发，禁止自定义泛型函数 '{fn.Name}<...>' 以避免类型体操与可读性劣化；请使用具体类型、interface 或自动类型推导。",
                        fn.Span);
                    break;

                case RecordDecl { TypeParameters.Count: > 0 } rec:
                    Report("ERA223", DiagnosticSeverity.Error,
                        $"EraScript 面向沉浸式游戏脚本开发，禁止自定义泛型 record '{rec.Name}<...>'；请使用具体字段类型或直接省略类型标注。",
                        rec.Span);
                    break;

                case ClassDecl cls:
                    if (cls.TypeParameters is { Count: > 0 })
                    {
                        Report("ERA223", DiagnosticSeverity.Error,
                            $"EraScript 面向沉浸式游戏脚本开发，禁止自定义泛型 class '{cls.Name}<...>'；请使用具体类型或 interface 契约。",
                            cls.Span);
                    }

                    foreach (var m in cls.Members.OfType<ClassMethodMember>())
                    {
                        if (m.TypeParameters is { Count: > 0 })
                        {
                            Report("ERA223", DiagnosticSeverity.Error,
                                $"EraScript 面向沉浸式游戏脚本开发，禁止自定义泛型方法 '{cls.Name}.{m.Name}<...>'。",
                                m.Span);
                        }
                    }

                    break;

                case InterfaceDecl iface:
                    if (iface.TypeParameters is { Count: > 0 })
                    {
                        Report("ERA223", DiagnosticSeverity.Error,
                            $"EraScript 面向沉浸式游戏脚本开发，禁止自定义泛型 interface '{iface.Name}<...>'。",
                            iface.Span);
                    }

                    foreach (var sig in iface.Methods)
                    {
                        if (sig.TypeParameters is { Count: > 0 })
                        {
                            Report("ERA223", DiagnosticSeverity.Error,
                                $"EraScript 面向沉浸式游戏脚本开发，禁止在接口中声明泛型方法 '{iface.Name}.{sig.Name}<...>'。",
                                sig.Span);
                        }
                    }

                    break;
            }
        }
    }

    private void ValidateLegacyBracketAttributes(EraScriptFile file)
    {
        if (file.FileKind == EraFileKind.Kojo) return;
        for (int i = 0; i < file.Declarations.Count - 1; i++)
        {
            if (!LooksLikeLegacyBracketAttributeDecl(file.Declarations[i], out var arr)) continue;

            // 向后跳过连续堆叠的 [Attr1] [Attr2]，若紧跟声明节点则明确报错引导改用 @Attr
            int next = i + 1;
            while (next < file.Declarations.Count && LooksLikeLegacyBracketAttributeDecl(file.Declarations[next], out _))
            {
                next++;
            }

            if (next < file.Declarations.Count &&
                file.Declarations[next] is FunctionDecl or RecordDecl or ClassDecl or InterfaceDecl or EnumDecl)
            {
                Report(
                    "ERA100",
                    DiagnosticSeverity.Error,
                    ".ers 中特性已统一使用 '@Attr(...)' 装饰器语法，请将旧方括号写法 '[...]' 改为 '@...'。",
                    arr.Span);
            }
        }
    }

    private static bool LooksLikeLegacyBracketAttributeDecl(EraDecl decl, out ArrayLiteralExpr arr)
    {
        if (decl is TopLevelStmtDecl { Statement: ExprStmt { Expression: ArrayLiteralExpr a } } &&
            a.Elements.Count > 0 &&
            a.Elements.All(e => !e.IsSpread && e.Expression is IdentExpr or CallExpr { Callee: IdentExpr }))
        {
            arr = a;
            return true;
        }

        arr = null!;
        return false;
    }

    private void ValidateFileRoleBoundaries(EraScriptFile file)
    {
        switch (file.FileKind)
        {
            case EraFileKind.Config:
                foreach (var decl in file.Declarations)
                {
                    bool allowed = decl switch
                    {
                        ConfigDecl => true,
                        DefaultsDecl => true,
                        IncludeDecl => true,
                        ImportDecl => true,
                        EnumDecl => true,
                        TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } } => true,
                        TopLevelStmtDecl { Statement: ComptimeAssertStmt } => true,
                        _ => false,
                    };

                    if (!allowed)
                    {
                        Report(
                            "ERA217",
                            DiagnosticSeverity.Error,
                            ".erc 角色/配置文件中禁止编写顶层脚本函数、类型定义或口上运行语句（请迁移至 .erk 口上文件或 .ers 脚本文件）。",
                            decl.Span);
                    }
                }

                break;

            case EraFileKind.Kojo:
                foreach (var decl in file.Declarations)
                {
                    if (decl is ConfigDecl or DefaultsDecl or IncludeDecl)
                    {
                        Report(
                            "ERA218",
                            DiagnosticSeverity.Error,
                            ".erk 口上文件中禁止声明静态配置块、defaults 或配置 include（请迁移至 .erc 角色/配置文件）。",
                            decl.Span);
                    }
                }

                break;

            case EraFileKind.Script when _strictFileSeparation:
            {
                var locallyDeclaredCallables = new HashSet<string>(StringComparer.Ordinal);
                foreach (var d in file.Declarations)
                {
                    switch (d)
                    {
                        case FunctionDecl f:
                            locallyDeclaredCallables.Add(f.Name);
                            break;
                        case TopLevelStmtDecl { Statement: VarDeclStmt v }:
                            locallyDeclaredCallables.Add(v.Name);
                            break;
                        case ImportDecl imp:
                            foreach (string importedName in imp.Names)
                            {
                                locallyDeclaredCallables.Add(importedName);
                            }

                            break;
                    }
                }

                foreach (var decl in file.Declarations)
                {
                    if (decl is ConfigDecl or DefaultsDecl)
                    {
                        Report(
                            "ERA219",
                            DiagnosticSeverity.Error,
                            "严格分文件模式下，.ers 脚本文件禁止声明静态配置块（请迁移至 .erc 文件）。",
                            decl.Span);
                    }
                    else if (decl is TopLevelStmtDecl
                             {
                                 IsExport: false,
                                 Statement: ExprStmt { Expression: CallExpr { Callee: IdentExpr callee } }
                             } &&
                             (EraLexer.BuiltInConfigKinds.Contains(callee.Name) ||
                              _catalog.CustomConfigKinds.Contains(callee.Name) ||
                              callee.Name is "defaults" or "no_auto_defaults") &&
                             !locallyDeclaredCallables.Contains(callee.Name) &&
                             !_catalog.Globals.ContainsKey(callee.Name))
                    {
                        Report(
                            "ERA219",
                            DiagnosticSeverity.Error,
                            $"严格分文件模式下，.ers 脚本文件禁止声明 Xmake 静态配置作用域 '{callee.Name}(...)'（请迁移至 .erc 文件）。",
                            decl.Span);
                    }
                    else if (decl is FunctionDecl fn && fn.Attributes.Any(a => IsKojoHookAttribute(a.Name)))
                    {
                        Report(
                            "ERA219",
                            DiagnosticSeverity.Error,
                            $"严格分文件模式下，.ers 脚本文件禁止声明口上钩子函数 '{fn.Name}'（请迁移至 .erk 口上文件）。",
                            fn.Span);
                    }
                }

                break;
            }
        }
    }


    private EraType ResolveTypeRef(EraTypeRef? typeRef, EraType? fallback = null)
    {
        if (typeRef is null) return fallback ?? EraType.Any;
        return typeRef switch
        {
            NullableTypeRef n => ResolveTypeRef(n.Inner).MakeNullable(),
            ArrayTypeRef a => new ArrayType(ResolveTypeRef(a.Element)),
            FunctionTypeRef f => new FunctionType(
                f.ParameterTypes.Select((pt, idx) => ($"p{idx}", ResolveTypeRef(pt), false)).ToArray(),
                ResolveTypeRef(f.ReturnType)),
            GenericTypeRef g => ResolveGenericTypeRef(g),
            SimpleTypeRef s => LookupTypeParam(s.Name) is { } tp ? tp
                : _classes.TryGetValue(s.Name, out var c) ? c
                : _records.TryGetValue(s.Name, out var r) ? r
                : _interfaces.TryGetValue(s.Name, out var i) ? i
                : _enums.TryGetValue(s.Name, out var en) ? en
                : _catalog.NamedTypes.TryGetValue(s.Name, out var h) ? h
                : EraType.Any,
            _ => EraType.Any,
        };
    }

    private EraType ResolveGenericTypeRef(GenericTypeRef g)
    {
        var args = g.TypeArguments.Select(a => ResolveTypeRef(a)).ToArray();

        // 内建容器：Map<K, V> 与一等结果类型 Result<T> / Result<T, E>
        if (g.Name == "Map")
        {
            if (args.Length != 2)
            {
                Report("ERA215", DiagnosticSeverity.Error, $"内建容器 Map<K, V> 需要 2 个类型实参，实际传入 {args.Length} 个。", g.Span);
                return EraType.Any;
            }

            return new MapType(args[0], args[1]);
        }

        if (g.Name == "Result")
        {
            if (args.Length is < 1 or > 2)
            {
                Report("ERA215", DiagnosticSeverity.Error, $"内建类型 Result<T, E> 需要 1 或 2 个类型实参，实际传入 {args.Length} 个。", g.Span);
                return EraType.Any;
            }

            return new ResultType(args[0], args.Length == 2 ? args[1] : EraType.String);
        }

        Report("ERA223", DiagnosticSeverity.Error,
            $"EraScript 仅保留内建容器 'Map<K, V>'、'Result<T, E>' 与数组 'T[]'，禁止自定义泛型类型引用 '{g.Name}<...>'。",
            g.Span);
        return EraType.Any;
    }

    private void ValidateTypeParamConstraint(TypeParamType tp, EraType concrete, SourceSpan span)
    {
        if (tp.Constraint is null || concrete == EraType.Any || concrete is TypeParamType) return;
        if (!concrete.IsAssignableTo(tp.Constraint))
        {
            Report("ERA216", DiagnosticSeverity.Error,
                $"泛型实参 '{concrete}' 不满足类型参数 '{tp.Name}' 的约束 '{tp.Constraint}'。", span);
        }
    }

    private static void UnifyType(EraType pattern, EraType actual, Dictionary<string, EraType> bindings)
    {
        if (actual == EraType.Any) return;

        switch (pattern)
        {
            case TypeParamType tp:
                if (actual == EraType.Null) return;
                bindings[tp.Name] = bindings.TryGetValue(tp.Name, out var existing)
                    ? MergeTypes(existing, actual)
                    : actual;
                break;

            case NullableType np:
                UnifyType(np.Inner, actual.UnwrapNullable(), bindings);
                break;

            case ArrayType ap when actual is ArrayType aa:
                UnifyType(ap.Element, aa.Element, bindings);
                break;

            case MapType mp when actual is MapType ma:
                UnifyType(mp.KeyType, ma.KeyType, bindings);
                UnifyType(mp.ValueType, ma.ValueType, bindings);
                break;

            case RecordType rp when actual is RecordType ra && rp.Name == ra.Name:
                if (rp.TypeArguments is not null && ra.TypeArguments is not null)
                {
                    for (int i = 0; i < Math.Min(rp.TypeArguments.Count, ra.TypeArguments.Count); i++)
                    {
                        UnifyType(rp.TypeArguments[i], ra.TypeArguments[i], bindings);
                    }
                }
                else
                {
                    foreach (var (k, v) in rp.Fields)
                    {
                        if (ra.Fields.TryGetValue(k, out var av)) UnifyType(v, av, bindings);
                    }
                }

                break;

            case ClassType cp when actual is ClassType ca && cp.Name == ca.Name:
                if (cp.TypeArguments is not null && ca.TypeArguments is not null)
                {
                    for (int i = 0; i < Math.Min(cp.TypeArguments.Count, ca.TypeArguments.Count); i++)
                    {
                        UnifyType(cp.TypeArguments[i], ca.TypeArguments[i], bindings);
                    }
                }

                break;

            case FunctionType fp when actual is FunctionType fa:
                for (int i = 0; i < Math.Min(fp.Parameters.Count, fa.Parameters.Count); i++)
                {
                    UnifyType(fp.Parameters[i].Type, fa.Parameters[i].Type, bindings);
                }

                UnifyType(fp.ReturnType, fa.ReturnType, bindings);
                break;
        }
    }

    private static bool ShouldSpeculativelyInfer(FunctionDecl fn) =>
        fn.ReturnType is null;

    private EraType? TryInferUntypedCallReturn(FunctionDecl fn, IReadOnlyList<EraType> argTypes)
    {
        if (!_speculativeCallStack.Add(fn.Name)) return null;
        bool prevSuppress = _suppressDiagnostics;
        _suppressDiagnostics = true;
        var returns = new List<EraType>();
        _returnTypeCollectors.Push(returns);
        try
        {
            var simScope = new Scope(_globalScope);
            for (int i = 0; i < fn.Parameters.Count; i++)
            {
                var p = fn.Parameters[i];
                EraType pt = i < argTypes.Count && argTypes[i] != EraType.Any
                    ? argTypes[i]
                    : ResolveParamType(p, _globalScope);
                simScope.Define(p.Name, pt);
            }

            CheckBlock(fn.Body, simScope, expectedReturn: null);
            return returns.Count > 0 ? MergeReturnTypes(returns) : EraType.Void;
        }
        finally
        {
            _returnTypeCollectors.Pop();
            _suppressDiagnostics = prevSuppress;
            _speculativeCallStack.Remove(fn.Name);
        }
    }

    private EraType InferSpeculativeExpr(EraExpr expr, Scope scope)
    {
        bool prevSuppress = _suppressDiagnostics;
        _suppressDiagnostics = true;
        try
        {
            return CheckExpr(expr, scope);
        }
        finally
        {
            _suppressDiagnostics = prevSuppress;
        }
    }

    private static EraType MergeReturnTypes(IReadOnlyList<EraType> returns)
    {
        if (returns.Count == 0) return EraType.Void;
        EraType acc = returns[0];
        for (int i = 1; i < returns.Count; i++)
        {
            acc = MergeTypes(acc, returns[i]);
        }

        return acc;
    }

    private static EraType MergeTypes(EraType a, EraType b)
    {
        if (a.Equals(b)) return a;
        if (a == EraType.Null) return b.MakeNullable();
        if (b == EraType.Null) return a.MakeNullable();
        if (a.IsNumeric && b.IsNumeric) return EraType.Float;
        if (a.IsAssignableTo(b)) return b;
        if (b.IsAssignableTo(a)) return a;
        if (a is ObjectShapeType os1 && b is ObjectShapeType os2)
        {
            var common = new Dictionary<string, EraType>(StringComparer.Ordinal);
            foreach (var (k, v1) in os1.Fields)
            {
                if (os2.Fields.TryGetValue(k, out var v2)) common[k] = MergeTypes(v1, v2);
            }

            return new ObjectShapeType(common);
        }

        return EraType.Any;
    }

    private void RecordHint(string name, EraType type, TypeHintKind kind, SourceSpan span)
    {
        if (_suppressDiagnostics) return;
        _typeHints.Add(new InferredTypeHint(name, type, kind, span));
    }


    private void Report(string code, DiagnosticSeverity severity, string message, SourceSpan span)
    {
        if (_suppressDiagnostics) return;
        _diagnostics.Add(new EraDiagnostic(code, severity, message, span));
    }
}
