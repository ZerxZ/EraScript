using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;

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
public sealed class EraTypeChecker
{
    private sealed record SymbolInfo(string Name, EraType Type, bool IsConst);

    private sealed class Scope(Scope? parent)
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

        public SymbolInfo? Lookup(string name) =>
            _symbols.TryGetValue(name, out var s) ? s : Parent?.Lookup(name);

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
        _globalScope = new Scope(null);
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

        // 第 2 遍：按源码顺序检查声明体与顶层语句（保留闭包捕获顶层变量的准确类型，并支持顶层早返回空安全窄化）
        foreach (var decl in file.Declarations)
        {
            CheckDecl(decl, _globalScope);
            if (decl is TopLevelStmtDecl { Statement: IfStmt ifNull } && AlwaysExits(ifNull.ThenBranch))
            {
                ApplyEarlyReturnNullNarrowing(ifNull.Condition, _globalScope);
            }
        }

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
            exports);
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

    private void PredeclareTypesAndSymbols(EraScriptFile file, Scope globalScope)
    {
        // 0. 预载目录中的内置类类型（如 StringBuilder），使 new StringBuilder() 与类型标注开箱即用
        foreach (var (typeName, namedType) in _catalog.NamedTypes)
        {
            if (namedType is ClassType builtinCls)
            {
                _classes[typeName] = builtinCls;
            }
        }

        _currentFilePath = _virtualFilePathOverride ?? file.FilePath;

        // 1.0 优先链接跨文件 import 导出符号（确保本文件的类、泛型约束、接口实现与函数签名均可引用导入类型），并校验 include 路径安全
        foreach (var decl in file.Declarations)
        {
            if (decl is ImportDecl imp)
            {
                BindImportDecl(imp, globalScope);
            }
            else if (decl is IncludeDecl inc)
            {
                ValidateImportOrIncludePath(inc.Path, inc.Span);
            }
        }

        // 1a. 先占位所有命名类型（支持泛型约束互相引用与递归类型引用）
        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case EnumDecl en:
                {
                    var members = new Dictionary<string, object>(StringComparer.Ordinal);
                    long nextVal = 0;
                    foreach (var m in en.Members)
                    {
                        if (m.ExplicitValue is IntLiteralExpr iv)
                        {
                            nextVal = iv.Value;
                            members[m.Name] = nextVal++;
                        }
                        else if (m.ExplicitValue is StringLiteralExpr sv)
                        {
                            members[m.Name] = sv.Value;
                        }
                        else
                        {
                            members[m.Name] = nextVal++;
                        }
                    }

                    var enumType = new EnumType(en.Name, members);
                    _enums[en.Name] = enumType;
                    globalScope.Define(en.Name, enumType, isConst: true);
                    break;
                }
                case InterfaceDecl iface:
                    _interfaces[iface.Name] = new InterfaceType(
                        iface.Name,
                        new Dictionary<string, FunctionType>(StringComparer.Ordinal),
                        iface.TypeParameters?.Select(tp => new TypeParamType(tp.Name)).ToArray());
                    break;
                case RecordDecl rec:
                    _records[rec.Name] = new RecordType(
                        rec.Name,
                        new Dictionary<string, EraType>(StringComparer.Ordinal),
                        rec.TypeParameters?.Select(tp => new TypeParamType(tp.Name)).ToArray());
                    break;
                case ClassDecl cls:
                    _classDecls[cls.Name] = cls;
                    _classes[cls.Name] = new ClassType(
                        cls.Name,
                        cls.ImplementedInterfaces,
                        new Dictionary<string, ClassMemberInfo>(StringComparer.Ordinal),
                        cls.TypeParameters?.Select(tp => new TypeParamType(tp.Name)).ToArray());
                    break;
            }
        }

        // 1b. 完整解析接口、记录、类、函数与配置角色签名
        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case InterfaceDecl iface:
                {
                    var tps = PushTypeParams(iface.TypeParameters);
                    try
                    {
                        var methods = new Dictionary<string, FunctionType>(StringComparer.Ordinal);
                        foreach (var m in iface.Methods)
                        {
                            var mtps = PushTypeParams(m.TypeParameters);
                            try
                            {
                                var ps = m.Parameters.Select(p => (p.Name, ResolveParamType(p, globalScope), p.DefaultValue is not null || p.IsParams)).ToArray();
                                var varElem = ExtractVariadicElementType(m.Parameters, ps, validatePosition: true);
                                methods[m.Name] = new FunctionType(ps, ResolveTypeRef(m.ReturnType, EraType.Void), mtps, VariadicElementType: varElem);
                            }
                            finally
                            {
                                PopTypeParams(mtps);
                            }
                        }

                        _interfaces[iface.Name] = new InterfaceType(iface.Name, methods, tps);
                    }
                    finally
                    {
                        PopTypeParams(tps);
                    }

                    break;
                }
                case RecordDecl rec:
                {
                    var tps = PushTypeParams(rec.TypeParameters);
                    try
                    {
                        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
                        var ctorParams = new List<(string, EraType, bool)>();
                        foreach (var f in rec.Fields)
                        {
                            var ft = ResolveParamType(f, globalScope);
                            fields[f.Name] = ft;
                            ctorParams.Add((f.Name, ft, f.DefaultValue is not null));
                            if (f.Type is null && ft != EraType.Any)
                            {
                                RecordHint($"{rec.Name}.{f.Name}", ft, TypeHintKind.Field, f.Span);
                            }
                        }

                        var recType = new RecordType(rec.Name, fields, tps);
                        _records[rec.Name] = recType;
                        globalScope.Define(rec.Name, new FunctionType(ctorParams, recType, tps), isConst: true);
                    }
                    finally
                    {
                        PopTypeParams(tps);
                    }

                    break;
                }
                case ClassDecl cls:
                {
                    var tps = PushTypeParams(cls.TypeParameters);
                    try
                    {
                        var members = new Dictionary<string, ClassMemberInfo>(StringComparer.Ordinal);
                        foreach (var p in cls.PrimaryCtorParams)
                        {
                            var pt = ResolveParamType(p, globalScope);
                            members[p.Name] = new ClassMemberInfo(p.Name, pt, false, false, p.IsReadOnly, p.AccessModifier == "private", false);
                            if (p.Type is null && pt != EraType.Any)
                            {
                                RecordHint($"{cls.Name}.{p.Name}", pt, TypeHintKind.Field, p.Span);
                            }
                        }

                        foreach (var m in cls.Members)
                        {
                            switch (m)
                            {
                                case ClassFieldMember f:
                                {
                                    var ft = f.Type is not null
                                        ? ResolveTypeRef(f.Type)
                                        : (f.Initializer is not null ? InferSpeculativeExpr(f.Initializer, globalScope) : EraType.Any);
                                    members[f.Name] = new ClassMemberInfo(
                                        f.Name,
                                        ft,
                                        false,
                                        false,
                                        f.IsReadOnly,
                                        f.Access == "private",
                                        f.IsStatic);
                                    break;
                                }
                                case ClassPropertyMember prop:
                                    members[prop.Name] = new ClassMemberInfo(
                                        prop.Name,
                                        ResolveTypeRef(prop.Type),
                                        false,
                                        true,
                                        true,
                                        prop.Access == "private",
                                        prop.IsStatic);
                                    break;
                                case ClassMethodMember method:
                                {
                                    var mtps = PushTypeParams(method.TypeParameters);
                                    try
                                    {
                                        var ps = method.Parameters.Select(p => (p.Name, ResolveParamType(p, globalScope), p.DefaultValue is not null || p.IsParams)).ToArray();
                                        var varElem = ExtractVariadicElementType(method.Parameters, ps, validatePosition: false);
                                        var ret = method.ReturnType is not null ? ResolveTypeRef(method.ReturnType) : EraType.Any;
                                        var fnType = new FunctionType(ps, ret, mtps, VariadicElementType: varElem);
                                        members[method.Name] = new ClassMemberInfo(
                                            method.Name,
                                            fnType,
                                            true,
                                            false,
                                            true,
                                            method.Access == "private",
                                            method.IsStatic);
                                    }
                                    finally
                                    {
                                        PopTypeParams(mtps);
                                    }

                                    break;
                                }
                            }
                        }

                        var clsType = new ClassType(cls.Name, cls.ImplementedInterfaces, members, tps);
                        _classes[cls.Name] = clsType;
                        globalScope.Define(cls.Name, clsType, isConst: true);
                    }
                    finally
                    {
                        PopTypeParams(tps);
                    }

                    break;
                }
                case FunctionDecl fn:
                {
                    var tps = PushTypeParams(fn.TypeParameters);
                    try
                    {
                        bool hasHookCtx = TryGetHookDefaultContextType(fn.Attributes, out var hookCtxType);
                        var ps = fn.Parameters.Select(p =>
                        {
                            EraType pt = ResolveParamType(p, globalScope);
                            if (p.Type is null && p.DefaultValue is null && hasHookCtx)
                            {
                                pt = hookCtxType;
                            }

                            return (p.Name, pt, p.DefaultValue is not null || p.IsParams);
                        }).ToArray();

                        var varElem = ExtractVariadicElementType(fn.Parameters, ps, validatePosition: false);
                        var fnType = new FunctionType(ps, ResolveTypeRef(fn.ReturnType, EraType.Any), tps, VariadicElementType: varElem);
                        _functions[fn.Name] = fnType;
                        _functionDecls[fn.Name] = fn;
                        globalScope.Define(fn.Name, fnType, isConst: true);
                        _comptime.RegisterFunction(fn);
                    }
                    finally
                    {
                        PopTypeParams(tps);
                    }

                    break;
                }
                case ConfigDecl cfg when cfg.Kind == "talent" && cfg.Key is not null:
                {
                    _localTalents[cfg.Key] = HostTypeCatalog.ParseTalentDefinitionFromConfig(cfg);
                    break;
                }
                case ConfigDecl cfg when cfg.Kind == "chara" && cfg.Key is not null:
                {
                    if (_catalog.NamedTypes.TryGetValue("Chara", out var charaType))
                    {
                        globalScope.Define(cfg.Key, charaType, isConst: true);
                    }

                    break;
                }
                case ImportDecl:
                    // 已在 PredeclareTypesAndSymbols 阶段 1.0 完成链接
                    break;
            }
        }
    }

    private bool ValidateImportOrIncludePath(string rawPath, SourceSpan span)
    {
        try
        {
            if (_fileSystem is not null)
            {
                _fileSystem.NormalizePath(rawPath, _currentFilePath);
                return true;
            }

            if (EraVirtualPath.TryParseExternalModulePath(rawPath, out string alias, out _))
            {
                if (_enforceWorkspaceBoundary && (_importedModules is null || !_importedModules.ContainsKey(rawPath)))
                {
                    Report(
                        "ERA226",
                        DiagnosticSeverity.Error,
                        $"安全拦截：未授权的外部模块命名空间 '@{alias}'（'{rawPath}'）；如需导入外部模块，请在宿主或工作区配置中显式挂载。",
                        span);
                    return false;
                }

                return true;
            }

            if (_enforceWorkspaceBoundary)
            {
                EraVirtualPath.NormalizeWithinRoot(rawPath, _currentFilePath);
                return true;
            }

            // 即使在独立单文件模式下，也始终拒绝绝对 OS 路径、UNC 网络路径、控制字符与盘符冒号
            if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || rawPath.Contains(':') || rawPath.Contains('\0'))
            {
                EraVirtualPath.NormalizeWithinRoot(rawPath, _currentFilePath);
            }

            return true;
        }
        catch (EraSecurityException ex)
        {
            Report(ex.Code, DiagnosticSeverity.Error, ex.Message, span);
            return false;
        }
    }

    private void BindImportDecl(ImportDecl imp, Scope globalScope)
    {
        if (!ValidateImportOrIncludePath(imp.ModulePath, imp.Span))
        {
            foreach (var name in imp.Names)
            {
                globalScope.Define(name, EraType.Any, isConst: true);
            }

            return;
        }

        if (TryResolveImportedModule(imp.ModulePath, out var mod))
        {
            foreach (var name in imp.Names)
            {
                bool found = false;

                if (mod.NamedTypes.TryGetValue(name, out var namedType))
                {
                    found = true;
                    switch (namedType)
                    {
                        case RecordType rt: _records[name] = rt; break;
                        case ClassType ct: _classes[name] = ct; break;
                        case InterfaceType it: _interfaces[name] = it; break;
                        case EnumType et: _enums[name] = et; break;
                    }
                }

                if (mod.ClassDecls.TryGetValue(name, out var clsDecl))
                {
                    _classDecls[name] = clsDecl;
                }

                if (mod.FunctionDecls.TryGetValue(name, out var fnDecl))
                {
                    _functionDecls[name] = fnDecl;
                    _comptime.RegisterFunction(fnDecl);
                }

                if (mod.Values.TryGetValue(name, out var valType))
                {
                    found = true;
                    if (valType is FunctionType ft) _functions[name] = ft;
                    globalScope.Define(name, valType, isConst: true);
                }

                if (!found)
                {
                    Report(
                        "ERA221",
                        DiagnosticSeverity.Error,
                        $"模块 '{imp.ModulePath}' 未导出符号 '{name}'。",
                        imp.Span);
                    globalScope.Define(name, EraType.Any, isConst: true);
                }
            }

            return;
        }

        if (_strictRelativeImports &&
            (imp.ModulePath.StartsWith("./", StringComparison.Ordinal) || imp.ModulePath.StartsWith("../", StringComparison.Ordinal)))
        {
            Report(
                "ERA221",
                DiagnosticSeverity.Error,
                $"找不到导入模块 '{imp.ModulePath}'。",
                imp.Span);
        }

        foreach (var name in imp.Names)
        {
            globalScope.Define(name, EraType.Any, isConst: true);
        }
    }

    private bool TryResolveImportedModule(string modulePath, out EraModuleExports exports)
    {
        if (_importedModules is not null)
        {
            if (_importedModules.TryGetValue(modulePath, out exports!)) return true;

            string normalized = modulePath.Replace('\\', '/');
            if (_importedModules.TryGetValue(normalized, out exports!)) return true;

            foreach (string ext in new[] { ".ers", ".erc", ".erk" })
            {
                if (_importedModules.TryGetValue(normalized + ext, out exports!)) return true;
            }
        }

        // 支持在 .ers 中直接 import { ... } from "../lua/foo.lua"，自动对接 HostTypeCatalog 中已加载的 Lua 模块签名！
        if (modulePath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(modulePath);
            if (!string.IsNullOrWhiteSpace(stem) &&
                _catalog.Globals.TryGetValue(stem, out var globalType) &&
                globalType is HostObjectType luaMod)
            {
                exports = new EraModuleExports(
                    modulePath,
                    luaMod.Members,
                    new Dictionary<string, EraType>(StringComparer.Ordinal));
                return true;
            }
        }

        exports = null!;
        return false;
    }

    private EraType ResolveParamType(EraParam p, Scope scope)
    {
        if (p.IsParams)
        {
            if (p.Type is not null)
            {
                var t = ResolveTypeRef(p.Type);
                return t is ArrayType ? t : new ArrayType(t);
            }

            return new ArrayType(EraType.Any);
        }

        if (p.Type is not null) return ResolveTypeRef(p.Type);
        if (p.DefaultValue is not null) return InferSpeculativeExpr(p.DefaultValue, scope);
        return EraType.Any;
    }

    private EraType? ExtractVariadicElementType(
        IReadOnlyList<EraParam> parameters,
        IReadOnlyList<(string Name, EraType Type, bool Optional)> resolved,
        bool validatePosition)
    {
        EraType? elem = null;
        for (int i = 0; i < parameters.Count; i++)
        {
            if (!parameters[i].IsParams) continue;
            if (validatePosition && i != parameters.Count - 1)
            {
                Report("ERA227", DiagnosticSeverity.Error,
                    $"可变参数 '...{parameters[i].Name}' 必须位于参数列表末尾。", parameters[i].Span);
            }

            if (validatePosition && parameters[i].DefaultValue is not null)
            {
                Report("ERA227", DiagnosticSeverity.Error,
                    $"可变参数 '...{parameters[i].Name}' 不能声明默认值。", parameters[i].Span);
            }

            elem = i < resolved.Count && resolved[i].Type is ArrayType arr ? arr.Element : EraType.Any;
        }

        return elem;
    }

    private IReadOnlyList<TypeParamType>? PushTypeParams(IReadOnlyList<EraTypeParam>? tps)
    {
        if (tps is not { Count: > 0 }) return null;

        var scopeDict = new Dictionary<string, TypeParamType>(StringComparer.Ordinal);
        _typeParamScopes.Push(scopeDict);

        // 先登记名字，再解析约束（支持自约束或同列表交叉引用）
        foreach (var tp in tps)
        {
            scopeDict[tp.Name] = new TypeParamType(tp.Name);
        }

        var result = new List<TypeParamType>(tps.Count);
        foreach (var tp in tps)
        {
            EraType? constraint = tp.Constraint is not null ? ResolveTypeRef(tp.Constraint) : null;
            var full = new TypeParamType(tp.Name, constraint);
            scopeDict[tp.Name] = full;
            result.Add(full);
        }

        return result;
    }

    private void PopTypeParams(IReadOnlyList<TypeParamType>? tps)
    {
        if (tps is { Count: > 0 } && _typeParamScopes.Count > 0)
        {
            _typeParamScopes.Pop();
        }
    }

    private TypeParamType? LookupTypeParam(string name)
    {
        foreach (var dict in _typeParamScopes)
        {
            if (dict.TryGetValue(name, out var tp)) return tp;
        }

        return null;
    }

    private void CheckDecl(EraDecl decl, Scope scope)
    {
        switch (decl)
        {
            case FunctionDecl fn:
                CheckFunction(fn, scope);
                break;
            case ClassDecl cls:
                CheckClass(cls, scope);
                break;
            case ConfigDecl cfg:
                foreach (var entry in cfg.Entries) CheckExpr(entry.Value, scope);
                if (cfg.Kind == "talent") ValidateTalentConfigDecl(cfg);
                else if (cfg.Kind == "chara") ValidateTalentAssignmentEntries(cfg.Entries);
                foreach (var m in cfg.Methods) CheckFunction(m, scope);
                break;
            case DefaultsDecl def:
                foreach (var entry in def.Entries) CheckExpr(entry.Value, scope);
                ValidateTalentAssignmentEntries(def.Entries);
                break;
            case TopLevelStmtDecl top:
                CheckStmt(top.Statement, scope, expectedReturn: null);
                break;
        }
    }

    private void CheckFunction(FunctionDecl fn, Scope parentScope)
    {
        var tps = PushTypeParams(fn.TypeParameters);
        try
        {
            var fnScope = new Scope(parentScope);
            bool hasHookCtx = TryGetHookDefaultContextType(fn.Attributes, out var hookCtxType);
            var resolvedParams = new List<(string Name, EraType Type, bool Optional)>(fn.Parameters.Count);

            foreach (var p in fn.Parameters)
            {
                EraType pt = p.Type is not null
                    ? ResolveTypeRef(p.Type)
                    : (hasHookCtx ? hookCtxType : EraType.Any);

                if (p.DefaultValue is not null)
                {
                    var defType = CheckExpr(p.DefaultValue, parentScope);
                    if (p.Type is null)
                    {
                        pt = defType;
                        RecordHint(p.Name, pt, TypeHintKind.Parameter, p.Span);
                    }
                    else if (!defType.IsAssignableTo(pt))
                    {
                        Report("ERA204", DiagnosticSeverity.Error, $"默认参数类型 '{defType}' 与声明类型 '{pt}' 不匹配。", p.Span);
                    }
                }
                else if (p.Type is null && pt != EraType.Any)
                {
                    RecordHint(p.Name, pt, TypeHintKind.Parameter, p.Span);
                }

                fnScope.Define(p.Name, pt, isConst: false);
                resolvedParams.Add((p.Name, pt, p.DefaultValue is not null || p.IsParams));
            }

            var fnVarElem = ExtractVariadicElementType(fn.Parameters, resolvedParams, validatePosition: true);

            foreach (var attr in fn.Attributes)
            {
                foreach (var arg in attr.Arguments)
                {
                    CheckExpr(arg.Value, parentScope);
                }
            }

            var expectedReturn = fn.ReturnType is not null ? ResolveTypeRef(fn.ReturnType) : null;
            var collectedReturns = new List<EraType>();
            _returnTypeCollectors.Push(collectedReturns);
            try
            {
                CheckBlock(fn.Body, fnScope, expectedReturn);
            }
            finally
            {
                _returnTypeCollectors.Pop();
            }

            // 未显式写返回类型时，根据函数体内全部 return 自动推导返回类型并回填符号表！
            EraType finalReturn = expectedReturn ?? MergeReturnTypes(collectedReturns);
            if (fn.ReturnType is null)
            {
                RecordHint(fn.Name, finalReturn, TypeHintKind.FunctionReturn, fn.Span);
            }

            var updatedFnType = new FunctionType(resolvedParams, finalReturn, tps, VariadicElementType: fnVarElem);
            _functions[fn.Name] = updatedFnType;
            parentScope.Define(fn.Name, updatedFnType, isConst: true);
        }
        finally
        {
            PopTypeParams(tps);
        }
    }

    private void CheckClass(ClassDecl cls, Scope parentScope)
    {
        var tps = PushTypeParams(cls.TypeParameters);
        try
        {
            var clsType = _classes[cls.Name];
            var mutableMembers = new Dictionary<string, ClassMemberInfo>(clsType.Members, StringComparer.Ordinal);

            // 校验接口实现完整性（支持普通接口与泛型接口如 IRepository<DuelCard>）
            IReadOnlyList<EraTypeRef> ifaceRefs = cls.ImplementedInterfaceRefs is { Count: > 0 }
                ? cls.ImplementedInterfaceRefs
                : cls.ImplementedInterfaces.Select(n => (EraTypeRef)new SimpleTypeRef(n, cls.Span)).ToArray();

            foreach (var ifaceRef in ifaceRefs)
            {
                string ifaceName = ifaceRef switch
                {
                    SimpleTypeRef s => s.Name,
                    GenericTypeRef g => g.Name,
                    _ => ifaceRef.ToString(),
                };

                if (!_interfaces.TryGetValue(ifaceName, out var rawIface))
                {
                    Report("ERA205", DiagnosticSeverity.Error, $"未找到接口 '{ifaceName}'。", ifaceRef.Span);
                    continue;
                }

                var resolvedIface = ResolveTypeRef(ifaceRef) as InterfaceType ?? rawIface;
                foreach (var (mName, _) in resolvedIface.Methods)
                {
                    if (!mutableMembers.TryGetValue(mName, out var mem) || !mem.IsMethod || mem.IsPrivate)
                    {
                        Report("ERA205", DiagnosticSeverity.Error, $"类 '{cls.Name}' 未实现接口 '{resolvedIface}' 的公开方法 '{mName}'。", cls.Span);
                    }
                }
            }

            var prevClass = _currentClass;
            _currentClass = clsType;
            try
            {
                var classScope = new Scope(parentScope);
                classScope.Define("this", clsType, isConst: true);
                foreach (var p in cls.PrimaryCtorParams)
                {
                    if (p.DefaultValue is not null)
                    {
                        CheckExpr(p.DefaultValue, parentScope);
                    }

                    if (mutableMembers.TryGetValue(p.Name, out var pm))
                    {
                        classScope.Define(p.Name, pm.Type, isConst: pm.IsReadOnly);
                    }
                }

                // 第 1 步：检查字段与 getter 并自动推导未标注类型
                foreach (var m in cls.Members)
                {
                    switch (m)
                    {
                        case ClassFieldMember f when f.Initializer is not null:
                        {
                            var initType = CheckExpr(f.Initializer, classScope);
                            if (f.Type is null)
                            {
                                mutableMembers[f.Name] = mutableMembers[f.Name] with { Type = initType };
                                RecordHint($"{cls.Name}.{f.Name}", initType, TypeHintKind.Field, f.Span);
                            }
                            else
                            {
                                var declared = ResolveTypeRef(f.Type);
                                if (!initType.IsAssignableTo(declared))
                                {
                                    Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{initType}' 赋值给字段 '{cls.Name}.{f.Name}'（期望 '{declared}'）。", f.Span);
                                }
                            }

                            break;
                        }
                        case ClassPropertyMember prop:
                        {
                            EraType? inferredProp = null;
                            if (prop.GetterExpr is not null)
                            {
                                inferredProp = CheckExpr(prop.GetterExpr, classScope);
                            }
                            else if (prop.GetterBlock is not null)
                            {
                                var propReturns = new List<EraType>();
                                _returnTypeCollectors.Push(propReturns);
                                try
                                {
                                    var expected = prop.Type is not null ? ResolveTypeRef(prop.Type) : null;
                                    CheckBlock(prop.GetterBlock, new Scope(classScope), expected);
                                }
                                finally
                                {
                                    _returnTypeCollectors.Pop();
                                }

                                inferredProp = MergeReturnTypes(propReturns);
                            }

                            if (prop.Type is null && inferredProp is not null)
                            {
                                mutableMembers[prop.Name] = mutableMembers[prop.Name] with { Type = inferredProp };
                                RecordHint($"{cls.Name}.{prop.Name}", inferredProp, TypeHintKind.Property, prop.Span);
                            }

                            break;
                        }
                    }
                }

                // 刷新当前类类型（使方法体立刻看到刚推导出的字段/属性类型！）
                clsType = new ClassType(cls.Name, cls.ImplementedInterfaces, mutableMembers, tps);
                _classes[cls.Name] = clsType;
                _currentClass = clsType;
                classScope.Define("this", clsType, isConst: true);

                // 第 2 步：检查方法并自动推导未标注的返回值类型
                foreach (var method in cls.Members.OfType<ClassMethodMember>())
                {
                    var mtps = PushTypeParams(method.TypeParameters);
                    try
                    {
                        var mScope = new Scope(classScope);
                        var mParams = new List<(string Name, EraType Type, bool Optional)>(method.Parameters.Count);
                        foreach (var p in method.Parameters)
                        {
                            var pt = ResolveParamType(p, classScope);
                            if (p.DefaultValue is not null)
                            {
                                var defType = CheckExpr(p.DefaultValue, classScope);
                                if (p.Type is null) pt = defType;
                            }

                            mScope.Define(p.Name, pt);
                            mParams.Add((p.Name, pt, p.DefaultValue is not null || p.IsParams));
                        }

                        var mVarElem = ExtractVariadicElementType(method.Parameters, mParams, validatePosition: true);

                        var expectedRet = method.ReturnType is not null ? ResolveTypeRef(method.ReturnType) : null;
                        var mReturns = new List<EraType>();
                        _returnTypeCollectors.Push(mReturns);
                        try
                        {
                            CheckBlock(method.Body, mScope, expectedRet);
                        }
                        finally
                        {
                            _returnTypeCollectors.Pop();
                        }

                        var finalRet = expectedRet ?? MergeReturnTypes(mReturns);
                        if (method.ReturnType is null && method.Name != "constructor")
                        {
                            RecordHint($"{cls.Name}.{method.Name}", finalRet, TypeHintKind.MethodReturn, method.Span);
                        }

                        mutableMembers[method.Name] = mutableMembers[method.Name] with
                        {
                            Type = new FunctionType(mParams, finalRet, mtps, VariadicElementType: mVarElem),
                        };
                    }
                    finally
                    {
                        PopTypeParams(mtps);
                    }
                }

                clsType = new ClassType(cls.Name, cls.ImplementedInterfaces, mutableMembers, tps);
                _classes[cls.Name] = clsType;
                parentScope.Define(cls.Name, clsType, isConst: true);
            }
            finally
            {
                _currentClass = prevClass;
            }
        }
        finally
        {
            PopTypeParams(tps);
        }
    }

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

    private EraType CheckExpr(EraExpr expr, Scope scope)
    {
        EraType result = expr switch
        {
            IntLiteralExpr => EraType.Int,
            FloatLiteralExpr => EraType.Float,
            BoolLiteralExpr => EraType.Bool,
            StringLiteralExpr => EraType.String,
            NullLiteralExpr => EraType.Null,
            ThisExpr => _currentClass ?? EraType.Any,
            TemplateStringExpr tpl => CheckTemplateString(tpl, scope),
            IdentExpr id => ResolveIdent(id, scope),
            ComptimeRunExpr run => CheckComptimeRun(run, scope),
            ArrayLiteralExpr arr => CheckArrayLiteral(arr, scope),
            ObjectLiteralExpr obj => CheckObjectLiteral(obj, scope),
            ListCompExpr comp => CheckListComp(comp, scope),
            UnaryExpr u => CheckUnary(u, scope),
            BinaryExpr b => CheckBinary(b, scope),
            ChainedComparisonExpr cc => CheckChainedComparison(cc, scope),
            InExpr inExpr => CheckInExpr(inExpr, scope),
            IsNullExpr isNull => CheckIsNull(isNull, scope),
            PipeExpr pipe => CheckPipe(pipe, scope),
            AssignExpr assign => CheckAssign(assign, scope),
            ConditionalExpr cond => CheckConditional(cond, scope),
            IfExpr ifExpr => CheckIfExpr(ifExpr, scope),
            SwitchExpr sw => CheckSwitch(sw, scope),
            WithCopyExpr withCopy => CheckWithCopy(withCopy, scope),
            MemberExpr mem => CheckMember(mem, scope),
            IndexExpr idx => CheckIndex(idx, scope),
            SliceExpr slice => CheckSlice(slice, scope),
            CallExpr call => CheckCall(call, scope),
            NewExpr n => CheckNew(n, scope),
            ArrowFnExpr arrow => CheckArrow(arrow, scope),
            _ => EraType.Any,
        };

        if (!_suppressDiagnostics)
        {
            _exprTypes[expr] = result;
        }

        return result;
    }

    private EraType ResolveIdent(IdentExpr id, Scope scope)
    {
        if (scope.Lookup(id.Name) is { } sym)
        {
            return sym.Type;
        }

        // Jai 风格 using：在当前作用域引入的 using 目标中静态解析成员（若多目标重名报 ERA209 歧义错误）
        var matches = new List<(UsingStmt Stmt, EraType MemberType, bool IsCharaExpr)>();
        foreach (var (uStmt, targetType) in scope.EnumerateUsings())
        {
            if (TryResolveUsingMember(targetType, id.Name, out var memberType, out bool isCharaExpr))
            {
                matches.Add((uStmt, memberType, isCharaExpr));
            }
        }

        if (matches.Count == 1)
        {
            var m = matches[0];
            if (!_suppressDiagnostics)
            {
                _usingBindings[id] = new UsingBindingInfo(m.Stmt, m.IsCharaExpr);
            }

            return m.MemberType;
        }

        if (matches.Count > 1)
        {
            Report("ERA209", DiagnosticSeverity.Error, $"using 成员 '{id.Name}' 在多个作用域目标间存在歧义，请显式限定接收者。", id.Span);
            return matches[0].MemberType;
        }

        return EraType.Any;
    }

    private static bool TryResolveUsingMember(EraType targetType, string memberName, out EraType memberType, out bool isCharaExpr)
    {
        isCharaExpr = false;
        memberType = EraType.Any;

        switch (targetType)
        {
            case HostObjectType host:
                if (host.Members.TryGetValue(memberName, out var hm))
                {
                    memberType = hm;
                    return true;
                }

                if (host.IsCharacter && host.AllowedExpressions is not null && host.AllowedExpressions.Contains(memberName))
                {
                    memberType = new FunctionType([("text", EraType.String, false), ("args", EraType.Any, true)], EraType.Void);
                    isCharaExpr = true;
                    return true;
                }

                return false;

            case ClassType cls:
                if (cls.Members.TryGetValue(memberName, out var cm) && !cm.IsPrivate)
                {
                    memberType = cm.Type;
                    return true;
                }

                return false;

            case RecordType rec:
                if (rec.Fields.TryGetValue(memberName, out var rf))
                {
                    memberType = rf;
                    return true;
                }

                return false;

            case ObjectShapeType shape:
                if (shape.Fields.TryGetValue(memberName, out var sf))
                {
                    memberType = sf;
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    private EraType CheckComptimeRun(ComptimeRunExpr run, Scope scope)
    {
        var inferred = CheckExpr(run.Expression, scope);
        if (!_suppressDiagnostics)
        {
            if (!_comptime.TryEvaluate(run.Expression, out var val))
            {
                Report("ERA211", DiagnosticSeverity.Error, "#run 表达式无法在编译期求值。", run.Span);
                return inferred;
            }

            _comptimeValues[run] = val;
            return val switch
            {
                long => EraType.Int,
                double => EraType.Float,
                bool => EraType.Bool,
                string => EraType.String,
                null => EraType.Null,
                IReadOnlyList<object?> => new ArrayType(EraType.Any),
                _ => inferred,
            };
        }

        return inferred;
    }

    private EraType CheckTemplateString(TemplateStringExpr tpl, Scope scope)
    {
        foreach (var p in tpl.Parts)
        {
            if (p.IsExpression && p.Expression is not null) CheckExpr(p.Expression, scope);
        }

        return EraType.String;
    }

    private EraType CheckArrayLiteral(ArrayLiteralExpr arr, Scope scope)
    {
        EraType? elem = null;
        foreach (var item in arr.Elements)
        {
            var t = CheckExpr(item.Expression, scope);
            if (item.IsSpread && t is ArrayType at) t = at.Element;
            elem = elem is null ? t : MergeTypes(elem, t);
        }

        return new ArrayType(elem ?? EraType.Any);
    }

    private EraType CheckObjectLiteral(ObjectLiteralExpr obj, Scope scope)
    {
        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var e in obj.Entries)
        {
            var valType = CheckExpr(e.Value, scope);
            if (e.IsSpread)
            {
                if (valType is ObjectShapeType spreadShape)
                {
                    foreach (var (k, v) in spreadShape.Fields) fields[k] = v;
                }
                else if (valType is RecordType spreadRec)
                {
                    foreach (var (k, v) in spreadRec.Fields) fields[k] = v;
                }
            }
            else if (e.Key is not null)
            {
                fields[e.Key] = valType;
            }
        }

        return new ObjectShapeType(fields);
    }

    private EraType CheckListComp(ListCompExpr comp, Scope scope)
    {
        var iterType = CheckExpr(comp.Iterable, scope);
        var elemType = iterType is ArrayType at ? at.Element : EraType.Any;
        var compScope = new Scope(scope);
        compScope.Define(comp.VarName, elemType);
        if (comp.Condition is not null) CheckExpr(comp.Condition, compScope);
        var projType = CheckExpr(comp.Projection, compScope);
        return new ArrayType(projType);
    }

    private EraType CheckUnary(UnaryExpr u, Scope scope)
    {
        var t = CheckExpr(u.Operand, scope);
        if (u.Operator == "#")
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 长度运算符 '#'（合法但不推荐）；在 EraScript 中推荐使用 '.length'。", u.Span);
        }

        return u.Operator switch
        {
            "!" => EraType.Bool,
            "#" => EraType.Int,
            _ => t,
        };
    }

    private EraType CheckBinary(BinaryExpr b, Scope scope)
    {
        var l = CheckExpr(b.Left, scope);
        var r = CheckExpr(b.Right, scope);
        if (b.Operator == "..")
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 字符串拼接运算符 '..'（合法但不推荐）；在 EraScript 中推荐使用模板字符串或 '+'。", b.Span);
        }

        return b.Operator switch
        {
            "==" or "!=" or "<" or "<=" or ">" or ">=" or "&&" or "||" => EraType.Bool,
            "??" => MergeTypes(l.UnwrapNullable(), r),
            ".." => EraType.String,
            "+" when l == EraType.String || r == EraType.String => EraType.String,
            "+" when l == EraType.Any && r == EraType.Any => EraType.Any,
            "+" or "-" or "*" or "/" or "%" => (l == EraType.Float || r == EraType.Float) ? EraType.Float : EraType.Int,
            _ => EraType.Any,
        };
    }

    private EraType CheckChainedComparison(ChainedComparisonExpr cc, Scope scope)
    {
        foreach (var op in cc.Operands) CheckExpr(op, scope);
        return EraType.Bool;
    }

    private EraType CheckInExpr(InExpr inExpr, Scope scope)
    {
        CheckExpr(inExpr.Item, scope);
        CheckExpr(inExpr.Collection, scope);
        return EraType.Bool;
    }

    private EraType CheckIsNull(IsNullExpr isNull, Scope scope)
    {
        CheckExpr(isNull.Target, scope);
        return EraType.Bool;
    }

    private EraType CheckPipe(PipeExpr pipe, Scope scope)
    {
        var inputType = CheckExpr(pipe.Input, scope);
        if (pipe.Target is CallExpr call)
        {
            if (call.Callee is IdentExpr { Name: "filter" or "sort_by" or "take" or "map" or "find" or "some" or "every" } helper)
            {
                EraType? elemType = inputType is ArrayType at ? at.Element : null;
                EraType? mapRet = null;
                foreach (var arg in call.Arguments)
                {
                    if (elemType is not null && arg.Value is ArrowFnExpr arrow)
                    {
                        mapRet = CheckContextualArrow(arrow, [elemType], scope);
                    }
                    else
                    {
                        CheckExpr(arg.Value, scope);
                    }
                }

                return helper.Name switch
                {
                    "filter" or "sort_by" or "take" => inputType,
                    "map" => new ArrayType(mapRet ?? EraType.Any),
                    "find" => (elemType ?? EraType.Any).MakeNullable(),
                    "some" or "every" => EraType.Bool,
                    _ => EraType.Any,
                };
            }

            var calleeType = CheckExpr(call.Callee, scope);
            var argTypes = new List<EraType> { inputType };
            foreach (var arg in call.Arguments) argTypes.Add(CheckExpr(arg.Value, scope));

            if (calleeType is FunctionType ft)
            {
                if (ft.TypeParameters is { Count: > 0 })
                {
                    var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                    for (int i = 0; i < Math.Min(ft.Parameters.Count, argTypes.Count); i++)
                    {
                        UnifyType(ft.Parameters[i].Type, argTypes[i], bindings);
                    }

                    var resolvedArgs = ft.TypeParameters.Select(tp => bindings.GetValueOrDefault(tp.Name, EraType.Any)).ToArray();
                    return ft.Instantiate(resolvedArgs).ReturnType;
                }

                if (call.Callee is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                    ShouldSpeculativelyInfer(fnDecl))
                {
                    return TryInferUntypedCallReturn(fnDecl, argTypes) ?? ft.ReturnType;
                }

                return ft.ReturnType;
            }

            return EraType.Any;
        }

        if (pipe.Target is ArrowFnExpr pipeArrow)
        {
            return CheckContextualArrow(pipeArrow, [inputType], scope);
        }

        var targetType = CheckExpr(pipe.Target, scope);
        if (targetType is FunctionType directFn)
        {
            if (directFn.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (directFn.Parameters.Count > 0) UnifyType(directFn.Parameters[0].Type, inputType, bindings);
                var resolvedArgs = directFn.TypeParameters.Select(tp => bindings.GetValueOrDefault(tp.Name, EraType.Any)).ToArray();
                return directFn.Instantiate(resolvedArgs).ReturnType;
            }

            if (pipe.Target is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                ShouldSpeculativelyInfer(fnDecl))
            {
                return TryInferUntypedCallReturn(fnDecl, [inputType]) ?? directFn.ReturnType;
            }

            return directFn.ReturnType;
        }

        return EraType.Any;
    }

    private EraType CheckAssign(AssignExpr assign, Scope scope)
    {
        if (assign.Target is IdentExpr id)
        {
            var sym = scope.Lookup(id.Name);
            if (sym is { IsConst: true })
            {
                Report("ERA201", DiagnosticSeverity.Error, $"不能对常量 '{id.Name}' 重新赋值。", assign.Span);
            }
        }
        else if (assign.Target is MemberExpr mem)
        {
            var targetType = CheckExpr(mem.Target, scope);
            if (targetType is ClassType cls && cls.Members.TryGetValue(mem.MemberName, out var info) && info.IsReadOnly)
            {
                Report("ERA202", DiagnosticSeverity.Error, $"不能修改只读成员 '{cls.Name}.{mem.MemberName}'。", assign.Span);
            }

            // 动态语言优势 + 静态提示：给对象字面量动态添加新属性时，自动扩展该变量的 ObjectShapeType！
            if (targetType is ObjectShapeType shape && assign.Operator == "=" && !shape.Fields.ContainsKey(mem.MemberName))
            {
                var rhsNew = CheckExpr(assign.Value, scope);
                if (mem.Target is IdentExpr objId)
                {
                    scope.UpdateExisting(objId.Name, shape.WithField(mem.MemberName, rhsNew));
                }

                if (!_suppressDiagnostics)
                {
                    _exprTypes[mem] = rhsNew;
                }

                return rhsNew;
            }
        }

        var lhs = CheckExpr(assign.Target, scope);
        var rhs = CheckExpr(assign.Value, scope);
        if (assign.Operator == "=" && lhs != EraType.Any && !rhs.IsAssignableTo(lhs))
        {
            Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{rhs}' 赋值给 '{lhs}'。", assign.Span);
        }

        return lhs;
    }

    private EraType CheckConditional(ConditionalExpr cond, Scope scope)
    {
        CheckExpr(cond.Condition, scope);
        var t = CheckExpr(cond.WhenTrue, scope);
        var f = CheckExpr(cond.WhenFalse, scope);
        return MergeTypes(t, f);
    }

    private EraType CheckIfExpr(IfExpr ifExpr, Scope scope)
    {
        CheckExpr(ifExpr.Condition, scope);
        var t = CheckBlockAsExpr(ifExpr.ThenBranch, new Scope(scope));
        var f = CheckBlockAsExpr(ifExpr.ElseBranch, new Scope(scope));
        return MergeTypes(t, f);
    }

    private EraType CheckBlockAsExpr(BlockStmt block, Scope scope)
    {
        var returns = new List<EraType>();
        _returnTypeCollectors.Push(returns);
        EraType last = EraType.Void;
        try
        {
            for (int i = 0; i < block.Statements.Count; i++)
            {
                var s = block.Statements[i];
                if (i == block.Statements.Count - 1 && s is ExprStmt es)
                {
                    last = CheckExpr(es.Expression, scope);
                }
                else
                {
                    CheckStmt(s, scope, null);
                }
            }
        }
        finally
        {
            _returnTypeCollectors.Pop();
        }

        if (returns.Count > 0)
        {
            return MergeReturnTypes(returns);
        }

        return last;
    }

    private EraType CheckSwitch(SwitchExpr sw, Scope scope)
    {
        var subjectType = CheckExpr(sw.Subject, scope);
        EraType? result = null;

        foreach (var arm in sw.Arms)
        {
            CheckPattern(arm.Pattern, scope);
            if (arm.Guard is not null) CheckExpr(arm.Guard, scope);
            var armType = CheckExpr(arm.Result, scope);
            result = result is null ? armType : MergeTypes(result, armType);
        }

        CheckSwitchExhaustiveness(
            subjectType,
            sw.IsComplete,
            sw.Arms.Select(a => (a.Pattern, a.Guard)),
            warnMissingWildcard: true,
            sw.Span);

        return result ?? EraType.Any;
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

    private EraType CheckWithCopy(WithCopyExpr withCopy, Scope scope)
    {
        var srcType = CheckExpr(withCopy.Source, scope);
        if (srcType is ObjectShapeType shape)
        {
            var updated = new Dictionary<string, EraType>(shape.Fields, StringComparer.Ordinal);
            foreach (var o in withCopy.Overrides)
            {
                var vt = CheckExpr(o.Value, scope);
                if (o.IsSpread)
                {
                    if (vt is ObjectShapeType spreadShape)
                    {
                        foreach (var (k, v) in spreadShape.Fields) updated[k] = v;
                    }
                    else if (vt is RecordType spreadRec)
                    {
                        foreach (var (k, v) in spreadRec.Fields) updated[k] = v;
                    }
                }
                else if (o.Key is not null)
                {
                    updated[o.Key] = vt;
                }
            }

            return new ObjectShapeType(updated);
        }

        if (srcType is RecordType rec)
        {
            foreach (var o in withCopy.Overrides)
            {
                var vt = CheckExpr(o.Value, scope);
                if (o.IsSpread)
                {
                    IReadOnlyDictionary<string, EraType>? spreadFields = vt switch
                    {
                        ObjectShapeType spreadShape => spreadShape.Fields,
                        RecordType spreadRec => spreadRec.Fields,
                        _ => null,
                    };
                    if (spreadFields is not null)
                    {
                        foreach (var (k, v) in spreadFields)
                        {
                            if (!rec.Fields.TryGetValue(k, out var expectedFieldType))
                            {
                                Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{k}'。", o.Span);
                            }
                            else if (!v.IsAssignableTo(expectedFieldType))
                            {
                                Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{v}' 赋值给字段 '{rec}.{k}'（期望 '{expectedFieldType}'）。", o.Span);
                            }
                        }
                    }
                }
                else if (o.Key is not null)
                {
                    if (!rec.Fields.TryGetValue(o.Key, out var expectedFieldType))
                    {
                        Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{o.Key}'。", o.Span);
                    }
                    else if (!vt.IsAssignableTo(expectedFieldType))
                    {
                        Report("ERA204", DiagnosticSeverity.Error, $"无法将类型 '{vt}' 赋值给字段 '{rec}.{o.Key}'（期望 '{expectedFieldType}'）。", o.Span);
                    }
                }
            }

            return rec;
        }

        foreach (var o in withCopy.Overrides) CheckExpr(o.Value, scope);
        return srcType;
    }

    private EraType CheckMember(MemberExpr mem, Scope scope)
    {
        var targetType = CheckExpr(mem.Target, scope);
        if (targetType is NullableType nt)
        {
            if (!mem.IsOptional)
            {
                Report("ERA203", DiagnosticSeverity.Error, $"不能直接访问可空类型 '{targetType}' 的成员 '{mem.MemberName}'，请使用 '?.' 或先判空。", mem.Span);
            }

            return ResolveMemberType(nt.Inner, mem.MemberName, true, mem.Span, emitErrors: true).MakeNullable();
        }

        var resolved = ResolveMemberType(targetType, mem.MemberName, mem.IsOptional, mem.Span, emitErrors: true);
        return mem.IsOptional ? resolved.MakeNullable() : resolved;
    }

    private EraType ResolveMemberType(EraType targetType, string memberName, bool isOptional, SourceSpan span, bool emitErrors)
    {
        if (targetType == EraType.Any) return EraType.Any;

        // 泛型参数若带有接口/类约束，直接透传约束成员的静态类型！
        if (targetType is TypeParamType tp)
        {
            return tp.Constraint is not null
                ? ResolveMemberType(tp.Constraint, memberName, isOptional, span, emitErrors)
                : EraType.Any;
        }

        if (targetType is ArrayType arr)
        {
            return memberName switch
            {
                "length" => EraType.Int,
                "push" => new FunctionType([("item", arr.Element, false)], EraType.Void),
                "filter" or "sort_by" => new FunctionType([("fn", EraType.Any, false)], arr),
                "map" => new FunctionType([("fn", EraType.Any, false)], new ArrayType(EraType.Any)),
                "find" => new FunctionType([("fn", EraType.Any, false)], arr.Element.MakeNullable()),
                "some" or "every" => new FunctionType([("fn", EraType.Any, false)], EraType.Bool),
                "count" => new FunctionType([("fn", EraType.Any, true)], EraType.Int),
                _ => EraType.Any,
            };
        }

        if (targetType is MapType)
        {
            return memberName == "length" ? EraType.Int : EraType.Any;
        }

        if (targetType is ResultType resType)
        {
            return memberName switch
            {
                "is_ok" or "is_err" => EraType.Bool,
                "value" => resType.OkType.MakeNullable(),
                "error" => resType.ErrType.MakeNullable(),
                "unwrap" => new FunctionType([], resType.OkType),
                "unwrap_or" => new FunctionType([("fallback", resType.OkType, false)], resType.OkType),
                "map" => new FunctionType([("fn", EraType.Any, false)], new ResultType(EraType.Any, resType.ErrType)),
                "map_err" => new FunctionType([("fn", EraType.Any, false)], new ResultType(resType.OkType, EraType.Any)),
                "and_then" => new FunctionType([("fn", EraType.Any, false)], new ResultType(EraType.Any, resType.ErrType)),
                _ => HandleUnknownResultMember(resType, memberName, span, emitErrors),
            };
        }

        if (targetType == EraType.String && memberName == "length") return EraType.Int;

        if (targetType is ObjectShapeType shape)
        {
            if (shape.Fields.TryGetValue(memberName, out var sf)) return sf;
            if (emitErrors && shape.Fields.Count > 0)
            {
                string known = string.Join(", ", shape.Fields.Keys);
                Report("ERA214", DiagnosticSeverity.Warning, $"对象未声明属性 '{memberName}'（已知属性: {known}）。", span);
            }

            return EraType.Any;
        }

        if (targetType is InterfaceType iface)
        {
            if (iface.Methods.TryGetValue(memberName, out var im)) return im;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"接口 '{iface}' 不存在方法 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is EnumType en)
        {
            if (en.Members.ContainsKey(memberName)) return en;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"枚举 '{en.Name}' 不存在成员 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is RecordType rec)
        {
            if (rec.Fields.TryGetValue(memberName, out var ft)) return ft;
            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"记录类型 '{rec}' 不存在字段 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is ClassType cls)
        {
            if (cls.Members.TryGetValue(memberName, out var info))
            {
                if (info.IsPrivate && _currentClass?.Name != cls.Name)
                {
                    if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"成员 '{cls}.{memberName}' 为 private，禁止外部访问。", span);
                }

                return info.Type;
            }

            if (emitErrors) Report("ERA206", DiagnosticSeverity.Error, $"类 '{cls}' 不存在成员 '{memberName}'。", span);
            return EraType.Any;
        }

        if (targetType is HostObjectType host)
        {
            if (host.Members.TryGetValue(memberName, out var mt)) return mt;

            if (host.Name == "TalentBag" && (_catalog.TalentKeys.Count > 0 || _localTalents.Count > 0))
            {
                if (!TryResolveTalent(memberName, out var talentDef))
                {
                    if (emitErrors)
                    {
                        Report("ERA207", DiagnosticSeverity.Error, $"未知素質 '{memberName}'（未在 TalentKey 白名单中注册）。", span);
                    }

                    return EraType.Bool;
                }

                return talentDef.ValueType;
            }

            if (host.IsCharacter && host.AllowedExpressions is not null)
            {
                if (host.AllowedExpressions.Contains(memberName))
                {
                    return new FunctionType([("text", EraType.String, false), ("args", EraType.Any, true)], EraType.Void);
                }

                if (emitErrors)
                {
                    Report("ERA206", DiagnosticSeverity.Error, $"角色 '{host.Name}' 不存在属性或表情 '{memberName}'。", span);
                }

                return EraType.Any;
            }

            if (host.AllowDynamicMembers) return EraType.Any;

            if (emitErrors)
            {
                Report("ERA206", DiagnosticSeverity.Error, $"宿主类型 '{host.Name}' 不存在成员 '{memberName}'。", span);
            }
        }

        return EraType.Any;
    }

    private EraType CheckIndex(IndexExpr idx, Scope scope)
    {
        var t = CheckExpr(idx.Target, scope).UnwrapNullable();
        var k = CheckExpr(idx.Index, scope);
        if (t is ArrayType arr) return arr.Element;
        if (t is MapType map)
        {
            if (map.KeyType != EraType.Any && k != EraType.Any && !k.IsAssignableTo(map.KeyType))
            {
                Report("ERA204", DiagnosticSeverity.Error, $"Map 索引键类型 '{k}' 与声明键类型 '{map.KeyType}' 不匹配。", idx.Index.Span);
            }

            return map.ValueType;
        }

        if (t is ObjectShapeType shape && idx.Index is StringLiteralExpr keyLit &&
            shape.Fields.TryGetValue(keyLit.Value, out var ft))
        {
            return ft;
        }

        return EraType.Any;
    }

    private EraType CheckSlice(SliceExpr slice, Scope scope)
    {
        var t = CheckExpr(slice.Target, scope);
        if (slice.Start is not null) CheckExpr(slice.Start, scope);
        if (slice.End is not null) CheckExpr(slice.End, scope);
        return t;
    }

    private EraType HandleUnknownResultMember(ResultType resType, string memberName, SourceSpan span, bool emitErrors)
    {
        if (emitErrors)
        {
            Report("ERA207", DiagnosticSeverity.Error, $"结果类型 '{resType}' 上不存在成员 '{memberName}'。", span);
        }

        return EraType.Any;
    }

    private EraType CheckCall(CallExpr call, Scope scope)
    {
        if (call.TypeArguments is { Count: > 0 })
        {
            Report("ERA223", DiagnosticSeverity.Error,
                "EraScript 禁止调用点显式泛型实参 '<...>' 等类型操作语法，请直接传参并依赖自动类型推导。",
                call.Span);
        }

        if (call.Callee is IdentExpr forbiddenCallee && ForbiddenTypeOrMetaOps.Contains(forbiddenCallee.Name))
        {
            Report("ERA223", DiagnosticSeverity.Error,
                $"EraScript 禁止底层元表或类型反射操作 '{forbiddenCallee.Name}(...)'，以保障游戏脚本的可读性与安全边界。",
                call.Span);
        }

        // 0. 一等 Result<T, E> 构造器 Ok(v) / Err(e) 精准泛型推导
        if (call.Callee is IdentExpr { Name: "Ok" or "Err" } resCtor && call.Arguments.Count == 1)
        {
            _ = CheckExpr(call.Callee, scope);
            var argType = CheckExpr(call.Arguments[0].Value, scope);
            return resCtor.Name == "Ok"
                ? new ResultType(argType, EraType.Any)
                : new ResultType(EraType.Any, argType);
        }

        // 0.5. Result<T, E> 链式高阶方法上下文推导（map / map_err / and_then）
        if (call.Callee is MemberExpr { MemberName: "map" or "map_err" or "and_then" } resMem)
        {
            var recvType = CheckExpr(resMem.Target, scope).UnwrapNullable();
            if (recvType is ResultType res)
            {
                _ = CheckExpr(call.Callee, scope);
                EraType? callbackRet = null;
                EraType paramInput = resMem.MemberName == "map_err" ? res.ErrType : res.OkType;
                foreach (var arg in call.Arguments)
                {
                    if (arg.Value is ArrowFnExpr arrow)
                    {
                        callbackRet = CheckContextualArrow(arrow, [paramInput], scope);
                    }
                    else
                    {
                        var argT = CheckExpr(arg.Value, scope);
                        if (argT is FunctionType argFn) callbackRet = argFn.ReturnType;
                    }
                }

                EraType resultOut = resMem.MemberName switch
                {
                    "map" => new ResultType(callbackRet ?? EraType.Any, res.ErrType),
                    "map_err" => new ResultType(res.OkType, callbackRet ?? EraType.Any),
                    "and_then" => callbackRet is ResultType chained
                        ? new ResultType(chained.OkType, chained.ErrType == EraType.Any ? res.ErrType : chained.ErrType)
                        : new ResultType(EraType.Any, res.ErrType),
                    _ => res,
                };
                return call.IsOptional ? resultOut.MakeNullable() : resultOut;
            }
        }

        // 1. 数组内建高阶方法（上下文推导回调参数类型）
        EraType? contextualArrayElem = null;
        if (call.Callee is MemberExpr { MemberName: "filter" or "map" or "find" or "some" or "every" or "sort_by" or "count" } mCall)
        {
            var recvType = CheckExpr(mCall.Target, scope).UnwrapNullable();
            if (recvType is ArrayType arr) contextualArrayElem = arr.Element;
        }

        var calleeType = CheckExpr(call.Callee, scope);

        if (call.IsColonCall)
        {
            Report("ERA401", DiagnosticSeverity.Info,
                "检测到原生 Lua 冒号方法调用 'obj:method()'（合法但不推荐）；在 EraScript 中推荐使用点号调用 'obj.method()'。", call.Span);
        }

        // 本地化守卫：台词演出调用内不建议使用反引号模板字符串
        if (IsDialogueCall(call.Callee) && call.Arguments.Count > 0 && call.Arguments[0].Value is TemplateStringExpr tpl)
        {
            Report("ERA301", DiagnosticSeverity.Warning, "台词演出建议使用双引号 + '{placeholder}' 命名占位符以支持 ParaTranz 提取，不建议使用反引号模板字符串。", tpl.Span);
        }

        var unwrapped = calleeType.UnwrapNullable();

        // 2. 数组链式高阶方法特化路径
        if (contextualArrayElem is not null && call.Callee is MemberExpr arrMem)
        {
            EraType? mapReturnElem = null;
            foreach (var arg in call.Arguments)
            {
                if (arg.Value is ArrowFnExpr arrow)
                {
                    mapReturnElem = CheckContextualArrow(arrow, [contextualArrayElem], scope);
                }
                else
                {
                    CheckExpr(arg.Value, scope);
                }
            }

            if (arrMem.MemberName == "map" && mapReturnElem is not null)
            {
                var mapped = new ArrayType(mapReturnElem);
                return call.IsOptional ? mapped.MakeNullable() : mapped;
            }

            var arrRet = unwrapped is FunctionType aft ? aft.ReturnType : EraType.Any;
            return call.IsOptional ? arrRet.MakeNullable() : arrRet;
        }

        // 3. 泛型函数 / 泛型记录构造器 / 普通函数调用（支持显式 <T> 与全自动实参类型推导 + 回调上下文推导）
        if (unwrapped is FunctionType ft)
        {
            // 若是 Lua 冒号调用 obj:method(args) 且函数签名首参为 self，则跳过隐式 self 形参
            if (call.IsColonCall && ft.Parameters.Count > 0 && ft.Parameters[0].Name == "self")
            {
                ft = new FunctionType(ft.Parameters.Skip(1).ToArray(), ft.ReturnType, ft.TypeParameters);
            }

            FunctionType effectiveFn = ft;
            var argTypes = new EraType[call.Arguments.Count];
            var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
            bool hasTypeParams = ft.TypeParameters is { Count: > 0 };

            if (call.TypeArguments is { Count: > 0 })
            {
                if (!hasTypeParams)
                {
                    Report("ERA215", DiagnosticSeverity.Error, $"目标函数不是泛型，不能传入 {call.TypeArguments.Count} 个类型实参。", call.Span);
                }
                else if (call.TypeArguments.Count != ft.TypeParameters!.Count)
                {
                    Report("ERA215", DiagnosticSeverity.Error,
                        $"泛型类型实参数量不匹配：期望 {ft.TypeParameters.Count} 个，实际传入 {call.TypeArguments.Count} 个。", call.Span);
                }
                else
                {
                    for (int i = 0; i < ft.TypeParameters.Count; i++)
                    {
                        var concrete = ResolveTypeRef(call.TypeArguments[i]);
                        bindings[ft.TypeParameters[i].Name] = concrete;
                    }
                }
            }

            // 第一遍：先推导非箭头参数，并做泛型类型参数合一（Unification）
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (call.Arguments[i].Value is ArrowFnExpr) continue;
                var at = CheckExpr(call.Arguments[i].Value, scope);
                argTypes[i] = at;

                if (hasTypeParams && call.TypeArguments is null)
                {
                    var paramType = GetTargetParamType(ft, call.Arguments[i], i);
                    if (paramType is not null)
                    {
                        UnifyType(paramType, at, bindings);
                    }
                }
            }

            // 第二遍：结合已推导出的泛型绑定，为箭头函数参数提供上下文类型推导，再反向合一返回类型（例如 R）！
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (call.Arguments[i].Value is not ArrowFnExpr arrow) continue;

                var paramType = GetTargetParamType(ft, call.Arguments[i], i);
                var substitutedParam = paramType?.Substitute(bindings);
                if (substitutedParam is FunctionType expectedArrow)
                {
                    var expectedParamTypes = expectedArrow.Parameters.Select(p => p.Type).ToArray();
                    var actualArrowRet = CheckContextualArrow(arrow, expectedParamTypes, scope);
                    var actualArrowFn = new FunctionType(
                        arrow.Parameters.Select((p, idx) => (p.Name, idx < expectedParamTypes.Length ? expectedParamTypes[idx] : EraType.Any, p.DefaultValue is not null)).ToArray(),
                        actualArrowRet);
                    argTypes[i] = actualArrowFn;

                    if (hasTypeParams && call.TypeArguments is null && paramType is FunctionType rawArrowParam)
                    {
                        UnifyType(rawArrowParam.ReturnType, actualArrowRet, bindings);
                    }
                }
                else
                {
                    argTypes[i] = CheckExpr(arrow, scope);
                }
            }

            // 校验泛型约束并实例化
            if (hasTypeParams)
            {
                var resolvedTypeArgs = new EraType[ft.TypeParameters!.Count];
                for (int i = 0; i < ft.TypeParameters.Count; i++)
                {
                    var tp = ft.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedTypeArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, call.Span);
                }

                effectiveFn = ft.Instantiate(resolvedTypeArgs);
                string callName = call.Callee switch
                {
                    IdentExpr cid => cid.Name,
                    MemberExpr cm => cm.MemberName,
                    _ => "<call>",
                };
                RecordHint(callName, effectiveFn, TypeHintKind.GenericCall, call.Span);
            }

            // 校验实参类型与形参类型匹配（跳过打包为单个 opts 表的全命名参数调用）
            bool isNamedOptionsBagCall = call.Arguments.Count > 0 &&
                call.Arguments.All(a => a.Name is not null) &&
                effectiveFn.Parameters.Count == 1 &&
                effectiveFn.Parameters[0].Type == EraType.Any;

            if (!isNamedOptionsBagCall)
            {
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    var targetParamType = GetTargetParamType(effectiveFn, call.Arguments[i], i);
                    if (targetParamType is not null && targetParamType != EraType.Any && argTypes[i] != EraType.Any &&
                        !argTypes[i].IsAssignableTo(targetParamType))
                    {
                        Report("ERA204", DiagnosticSeverity.Error,
                            $"参数类型不匹配：无法将 '{argTypes[i]}' 传入期望 '{targetParamType}' 的参数。",
                            call.Arguments[i].Span);
                    }
                }
            }

            // 动态语言级调用点特化推导：对无类型标注的普通函数（如 function wrap(x) { return { v: x } }），按实参类型推导精准返回类型！
            EraType ret = effectiveFn.ReturnType;
            if (!hasTypeParams && call.Callee is IdentExpr fnId && _functionDecls.TryGetValue(fnId.Name, out var fnDecl) &&
                ShouldSpeculativelyInfer(fnDecl))
            {
                var specialized = TryInferUntypedCallReturn(fnDecl, argTypes);
                if (specialized is not null && specialized != EraType.Any)
                {
                    ret = specialized;
                }
            }

            return call.IsOptional ? ret.MakeNullable() : ret;
        }

        // 非函数已知类型（如 dynamic/any）：照常检查全部实参
        foreach (var arg in call.Arguments) CheckExpr(arg.Value, scope);
        return EraType.Any;
    }

    private static EraType? GetTargetParamType(FunctionType ft, EraCallArg arg, int index)
    {
        if (arg.Name is not null)
        {
            foreach (var p in ft.Parameters)
            {
                if (p.Name == arg.Name) return p.Type;
            }

            return null;
        }

        if (ft.VariadicElementType is not null && ft.Parameters.Count > 0 && index >= ft.Parameters.Count - 1)
        {
            return ft.VariadicElementType;
        }

        return index < ft.Parameters.Count ? ft.Parameters[index].Type : null;
    }

    private EraType CheckContextualArrow(ArrowFnExpr arrow, IReadOnlyList<EraType> expectedParamTypes, Scope scope)
    {
        var arrowScope = new Scope(scope);
        var ps = new List<(string, EraType, bool)>(arrow.Parameters.Count);
        for (int i = 0; i < arrow.Parameters.Count; i++)
        {
            var p = arrow.Parameters[i];
            EraType pt = p.Type is not null
                ? ResolveTypeRef(p.Type)
                : (i < expectedParamTypes.Count ? expectedParamTypes[i] : EraType.Any);
            arrowScope.Define(p.Name, pt);
            ps.Add((p.Name, pt, p.DefaultValue is not null));
            if (p.Type is null && pt != EraType.Any)
            {
                RecordHint(p.Name, pt, TypeHintKind.Parameter, p.Span);
            }
        }

        EraType bodyType = arrow.ExpressionBody is not null
            ? CheckExpr(arrow.ExpressionBody, arrowScope)
            : CheckBlockAsExpr(arrow.BlockBody!, arrowScope);

        if (!_suppressDiagnostics)
        {
            _exprTypes[arrow] = new FunctionType(ps, bodyType);
        }

        return bodyType;
    }

    private bool IsDialogueCall(EraExpr callee) => callee switch
    {
        IdentExpr { Name: var name } when name is "nar" or "say" || _catalog.LocalizationFunctions.Contains(name) => true,
        IdentExpr id when _usingBindings.TryGetValue(id, out var ub) && ub.IsCharacterExpression => true,
        MemberExpr mem when _exprTypes.TryGetValue(mem.Target, out var t) && t is HostObjectType { IsCharacter: true } => true,
        _ => false,
    };

    private EraType CheckNew(NewExpr n, Scope scope)
    {
        if (n.TypeArguments is { Count: > 0 })
        {
            Report("ERA223", DiagnosticSeverity.Error,
                $"EraScript 禁止泛型构造语法 'new {n.TypeName}<...>(...)'，请使用具体类型 'new {n.TypeName}(...)'。",
                n.Span);
        }

        var argTypes = new EraType[n.Arguments.Count];
        for (int i = 0; i < n.Arguments.Count; i++)
        {
            argTypes[i] = CheckExpr(n.Arguments[i].Value, scope);
        }

        if (_classes.TryGetValue(n.TypeName, out var cls))
        {
            if (cls.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (n.TypeArguments is { Count: > 0 })
                {
                    if (n.TypeArguments.Count != cls.TypeParameters.Count)
                    {
                        Report("ERA215", DiagnosticSeverity.Error,
                            $"泛型类 '{cls.Name}' 期望 {cls.TypeParameters.Count} 个类型实参，实际传入 {n.TypeArguments.Count} 个。", n.Span);
                    }
                    else
                    {
                        for (int i = 0; i < cls.TypeParameters.Count; i++)
                        {
                            bindings[cls.TypeParameters[i].Name] = ResolveTypeRef(n.TypeArguments[i]);
                        }
                    }
                }
                else if (_classDecls.TryGetValue(cls.Name, out var clsDecl))
                {
                    // 省略 <T> 时，自动从主构造函数实参推导泛型实参（如 new Box(42) -> Box<int>）！
                    for (int i = 0; i < Math.Min(clsDecl.PrimaryCtorParams.Count, argTypes.Length); i++)
                    {
                        var p = clsDecl.PrimaryCtorParams[i];
                        if (cls.Members.TryGetValue(p.Name, out var mem))
                        {
                            UnifyType(mem.Type, argTypes[i], bindings);
                        }
                    }
                }

                var resolvedArgs = new EraType[cls.TypeParameters.Count];
                for (int i = 0; i < cls.TypeParameters.Count; i++)
                {
                    var tp = cls.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, n.Span);
                }

                var instantiated = cls.Instantiate(resolvedArgs);
                RecordHint($"new {cls.Name}", instantiated, TypeHintKind.GenericCall, n.Span);
                return instantiated;
            }

            if (n.TypeArguments is { Count: > 0 })
            {
                Report("ERA215", DiagnosticSeverity.Error, $"类 '{cls.Name}' 不是泛型类，不能传入类型实参。", n.Span);
            }

            return cls;
        }

        if (_records.TryGetValue(n.TypeName, out var rec))
        {
            if (rec.TypeParameters is { Count: > 0 })
            {
                var bindings = new Dictionary<string, EraType>(StringComparer.Ordinal);
                if (n.TypeArguments is { Count: > 0 })
                {
                    if (n.TypeArguments.Count != rec.TypeParameters.Count)
                    {
                        Report("ERA215", DiagnosticSeverity.Error,
                            $"泛型记录 '{rec.Name}' 期望 {rec.TypeParameters.Count} 个类型实参，实际传入 {n.TypeArguments.Count} 个。", n.Span);
                    }
                    else
                    {
                        for (int i = 0; i < rec.TypeParameters.Count; i++)
                        {
                            bindings[rec.TypeParameters[i].Name] = ResolveTypeRef(n.TypeArguments[i]);
                        }
                    }
                }
                else
                {
                    int i = 0;
                    foreach (var ft in rec.Fields.Values)
                    {
                        if (i < argTypes.Length) UnifyType(ft, argTypes[i], bindings);
                        i++;
                    }
                }

                var resolvedArgs = new EraType[rec.TypeParameters.Count];
                for (int i = 0; i < rec.TypeParameters.Count; i++)
                {
                    var tp = rec.TypeParameters[i];
                    var concrete = bindings.GetValueOrDefault(tp.Name, EraType.Any);
                    resolvedArgs[i] = concrete;
                    ValidateTypeParamConstraint(tp, concrete, n.Span);
                }

                return rec.Instantiate(resolvedArgs);
            }

            return rec;
        }

        Report("ERA206", DiagnosticSeverity.Error, $"未找到类型 '{n.TypeName}'。", n.Span);
        return EraType.Any;
    }

    private EraType CheckArrow(ArrowFnExpr arrow, Scope scope)
    {
        var arrowScope = new Scope(scope);
        var ps = new List<(string, EraType, bool)>();
        foreach (var p in arrow.Parameters)
        {
            var pt = ResolveParamType(p, scope);
            arrowScope.Define(p.Name, pt);
            ps.Add((p.Name, pt, p.DefaultValue is not null || p.IsParams));
        }

        var arrowVarElem = ExtractVariadicElementType(arrow.Parameters, ps, validatePosition: true);
        EraType ret = arrow.ExpressionBody is not null
            ? CheckExpr(arrow.ExpressionBody, arrowScope)
            : CheckBlockAsExpr(arrow.BlockBody!, arrowScope);
        return new FunctionType(ps, ret, VariadicElementType: arrowVarElem);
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

    private bool TryResolveTalent(string key, out EraTalentDefinition def)
    {
        if (_localTalents.TryGetValue(key, out def!)) return true;
        if (_catalog.TryGetTalentDefinition(key, out def!)) return true;
        if (_catalog.TalentKeys.Contains(key))
        {
            def = new EraTalentDefinition(key, EraTalentKind.Bool);
            return true;
        }

        def = null!;
        return false;
    }

    private void ValidateTalentConfigDecl(ConfigDecl cfg)
    {
        int? min = null;
        int? max = null;
        string? explicitKind = null;
        bool hasValues = false;
        SourceSpan? valuesSpan = null;

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "kind" when e.Value is StringLiteralExpr ks:
                    explicitKind = ks.Value.ToLowerInvariant();
                    if (explicitKind is not ("bool" or "graded" or "int" or "enum"))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"素質 '{cfg.Key}' 的 kind '{ks.Value}' 非法（仅支持 \"bool\" / \"graded\" / \"enum\"）。",
                            e.Span);
                    }

                    break;
                case "min" when HostTypeCatalog.TryReadConstInt(e.Value, out int mv):
                    min = mv;
                    break;
                case "max" when HostTypeCatalog.TryReadConstInt(e.Value, out int xv):
                    max = xv;
                    break;
                case "values":
                    hasValues = e.Value is ArrayLiteralExpr { Elements.Count: > 0 };
                    valuesSpan = e.Span;
                    break;
            }
        }

        if (min.HasValue && max.HasValue && min.Value > max.Value)
        {
            Report("ERA222", DiagnosticSeverity.Error,
                $"素質 '{cfg.Key}' 的范围非法：min ({min.Value}) 不能大于 max ({max.Value})。",
                cfg.Span);
        }

        if (explicitKind == "enum" && !hasValues)
        {
            Report("ERA222", DiagnosticSeverity.Error,
                $"枚举型素質 '{cfg.Key}'（kind: \"enum\"）必须提供非空的 values 字符串数组。",
                valuesSpan ?? cfg.Span);
        }
    }

    private void ValidateTalentAssignmentEntries(IReadOnlyList<ConfigEntry> entries)
    {
        bool enforceWhitelist = _catalog.TalentKeys.Count > 0 || _localTalents.Count > 0;
        if (!enforceWhitelist) return;

        foreach (var entry in entries)
        {
            if (entry.Key is not ("talents" or "add_talents" or "remove_talents")) continue;

            if (entry.Value is ArrayLiteralExpr arr)
            {
                foreach (var el in arr.Elements)
                {
                    if (el.IsSpread || el.Expression is not StringLiteralExpr sv) continue;
                    if (!TryResolveTalent(sv.Value, out var def))
                    {
                        Report("ERA207", DiagnosticSeverity.Error,
                            $"未知素質 '{sv.Value}'（未在 TalentKey 白名单中注册）。",
                            sv.Span);
                        continue;
                    }

                    if (entry.Key != "remove_talents" && def.Kind != EraTalentKind.Bool)
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"素質 '{sv.Value}' 为 {def.Kind} 型，不能以无值布尔数组形式赋值；请改用对象写法，如 talents: {{ {sv.Value}: {(def.Kind == EraTalentKind.Graded ? (def.Min ?? 1).ToString() : $"\"{def.AllowedValues?.FirstOrDefault() ?? "value"}\"")} }}。",
                            sv.Span);
                    }
                }
            }
            else if (entry.Value is ObjectLiteralExpr obj && entry.Key != "remove_talents")
            {
                foreach (var item in obj.Entries)
                {
                    if (item.IsSpread || string.IsNullOrWhiteSpace(item.Key)) continue;
                    if (!TryResolveTalent(item.Key, out var def))
                    {
                        Report("ERA207", DiagnosticSeverity.Error,
                            $"未知素質 '{item.Key}'（未在 TalentKey 白名单中注册）。",
                            item.Span);
                        continue;
                    }

                    ValidateSingleTalentValue(def, item.Value, item.Span);
                }
            }
        }
    }

    private void ValidateSingleTalentValue(EraTalentDefinition def, EraExpr valueExpr, SourceSpan span)
    {
        switch (def.Kind)
        {
            case EraTalentKind.Bool:
            {
                if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.Bool && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"布尔素質 '{def.Key}' 期望 bool 值，实际为 '{t}'。",
                        span);
                }

                break;
            }
            case EraTalentKind.Graded:
            {
                if (HostTypeCatalog.TryReadConstInt(valueExpr, out int iv))
                {
                    if ((def.Min.HasValue && iv < def.Min.Value) || (def.Max.HasValue && iv > def.Max.Value))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"分级素質 '{def.Key}' 的值 {iv} 超出允许范围 [{def.Min?.ToString() ?? "-∞"}..{def.Max?.ToString() ?? "+∞"}]。",
                            span);
                    }
                }
                else if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.Int && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"分级素質 '{def.Key}' 期望 int 值，实际为 '{t}'。",
                        span);
                }

                break;
            }
            case EraTalentKind.Enum:
            {
                if (valueExpr is StringLiteralExpr sv)
                {
                    if (def.AllowedValues is { Count: > 0 } && !def.AllowedValues.Contains(sv.Value, StringComparer.Ordinal))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"枚举素質 '{def.Key}' 的值 \"{sv.Value}\" 不在允许列表 [{string.Join(", ", def.AllowedValues)}] 中。",
                            span);
                    }
                }
                else if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.String && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"枚举素質 '{def.Key}' 期望 string 枚举值，实际为 '{t}'。",
                        span);
                }

                break;
            }
        }
    }

    private void Report(string code, DiagnosticSeverity severity, string message, SourceSpan span)
    {
        if (_suppressDiagnostics) return;
        _diagnostics.Add(new EraDiagnostic(code, severity, message, span));
    }
}
