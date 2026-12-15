using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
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

        // 0.5 .erk 口上文件按目录 kojo/<chara_key>/*.erk 自动将 self 绑定到该角色的强类型对象（含专属表情白名单）
        if (file.FileKind == EraFileKind.Kojo &&
            EraFileKindExtensions.InferKojoCharacterKey(_currentFilePath) is { } boundCharaKey)
        {
            if (_catalog.Globals.TryGetValue(boundCharaKey, out var boundCharaType))
            {
                globalScope.Define("self", boundCharaType, isConst: false);
            }
            else if (_catalog.NamedTypes.TryGetValue("Chara", out var fallbackChara))
            {
                globalScope.Define("self", fallbackChara, isConst: false);
            }
        }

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

        var mod = TryResolveImportedModule(imp.ModulePath, out var known) ? known : LoadFragmentLibrary(imp);
        if (mod is not null)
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
                    if (fnDecl.IsFragment)
                    {
                        if (!imp.IsFragmentImport)
                            Report("ERA221", DiagnosticSeverity.Error, "导入片段库时请写出 .erk 后缀。", imp.Span);
                        _importedFragments[name] = fnDecl.Parameters;
                    }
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

        if (!imp.IsFragmentImport && _strictRelativeImports &&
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
            foreach (string candidate in ImportCandidates.WithExtensions(normalized))
            {
                if (_importedModules.TryGetValue(candidate, out exports!)) return true;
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
                CheckConfigEntries(cfg.Kind, cfg.Entries, scope);
                if (cfg.Kind == "talent") ValidateTalentConfigDecl(cfg);
                else if (cfg.Kind == "chara") ValidateCharaConfigDecl(cfg);
                else if (cfg.Kind == "flag") ValidateFlagConfigDecl(cfg);
                foreach (var m in cfg.Methods) CheckFunction(m, scope);
                break;
            case DefaultsDecl def:
                CheckConfigEntries(def.TargetKind, def.Entries, scope);
                ValidateTalentAssignmentEntries(def.Entries);
                break;
            case KojoStateDecl state:
                scope.Define(state.Name, CheckExpr(state.Initializer, scope), isConst: false);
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

}
