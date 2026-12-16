using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Config;
using EraScript.LuaInterop;
using EraScript.Semantics;

namespace EraScript.CodeGen;

public sealed partial class LuaEmitter
{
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
                    if (imp.IsFragmentImport)
                        EmitLocalBinding(name, $"{modVar}[{Quote(name)}]", false, imp.Span);
                    else
                        WriteLine($"local {name} = {modVar}.{name}", imp.Span);
                }

                break;
            }

            case IncludeDecl inc:
                WriteLine($"__era_include({Quote(inc.Path)})", inc.Span);
                break;

            case DefaultsDecl def:
                EraConfigValues.AppendDefaults(_fileDefaults, def);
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

            case KojoStateDecl state:
                EmitStoryState(state);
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
        if (cfg.EventTags.Count > 0)
        {
            WriteLine($"if {EmitEventTagCheck(cfg.EventTags)} then", cfg.Span);
            _indent++;
        }
        var merged = EraConfigValues.Merge(cfg, _fileDefaults, _baseConfigEntries);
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
        if (cfg.EventTags.Count > 0)
        {
            _indent--;
            WriteLine("end");
        }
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

        bool predeclared = _fileKind == EraFileKind.Kojo;
        string safeFnName = predeclared ? ResolveIdent(fn.Name) : SafeLuaIdent(fn.Name);
        string ps = EmitParamList(fn.Parameters);
        WriteLine(predeclared ? $"{safeFnName} = function({ps})" : $"local function {safeFnName}({ps})", fn.Span);
        _indent++;
        if (fn.EventTags.Count > 0)
            WriteLine($"if not {EmitEventTagCheck(fn.EventTags)} then return false end", fn.Span);

        // .erk 口上文件按 kojo/<chara_key>/*.erk 自动兜底绑定 self（若宿主已设置全局 self 则优先使用宿主 self）
        if (_fileKind == EraFileKind.Kojo &&
            !fn.Parameters.Any(p => p.Name == "self") &&
            EraFileKindExtensions.InferKojoCharacterKey(_sourceMap.FilePath) is { } boundChara)
        {
            string safeBound = SafeLuaIdent(boundChara);
            WriteLine($"local self = self or {safeBound}", fn.Span);
        }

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

}
