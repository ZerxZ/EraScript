using EraScript.Ast;
using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.Semantics;
using EraScript.Workspace;
using Lua;

namespace EraScript.Runtime.Workspace;

/// <summary>
/// Xmake 风格声明式构建脚本全局 DSL（零句柄噪音、隐式作用域栈、描述域与脚本域分离）：
/// 支持 <c>set_project</c>、<c>set_version</c>、<c>set_target_lua</c>、<c>add_rules</c>、<c>add_defines</c>、
/// <c>option</c>/<c>set_default</c>/<c>set_values</c>/<c>set_description</c>/<c>option_end</c>、
/// <c>has_config</c>/<c>get_config</c>、<c>rule</c>/<c>rule_end</c>、
/// <c>target</c>/<c>set_outdir</c>/<c>add_files</c>/<c>remove_files</c>/<c>add_i18n</c>/<c>target_end</c>、
/// <c>on_file_parsed</c>/<c>on_diagnostic</c>/<c>on_message</c>/<c>before_build</c>/<c>after_build</c>、
/// <c>add_build_string</c>、<c>includes</c> 与 <c>build_all</c>/<c>build_target</c>。
/// 通过 <c>[EraGlobal]</c> Roslyn 源生成器零反射注入 Lua 环境与编译器类型目录。
/// </summary>
[EraGlobal]
public sealed partial class EraBuildDslGlobals
{
    private enum ScopeKind { Root, Target, Option, Rule, Generator }

    private sealed class OptionDef(string name)
    {
        public string Name { get; } = name;
        public object? DefaultValue { get; set; }
        public List<object?> AllowedValues { get; } = [];
        public string Description { get; set; } = "";
    }

    private sealed class GeneratorDef(string name)
    {
        public string Name { get; } = name;
        public List<LuaFunction> Callbacks { get; } = [];
    }

    private sealed class RuleDef(string name)
    {
        public string Name { get; } = name;
        public List<string> SubRules { get; } = [];
        public List<string> Generators { get; } = [];
        public Dictionary<string, object?> Defines { get; } = new(StringComparer.Ordinal);
        public List<LuaFunction> OnMessageHooks { get; } = [];
        public List<LuaFunction> OnFileParsedHooks { get; } = [];
        public List<LuaFunction> OnDiagnosticHooks { get; } = [];
        public List<LuaFunction> BeforeBuildHooks { get; } = [];
        public List<LuaFunction> AfterBuildHooks { get; } = [];
    }

    private sealed class TargetDef(string name)
    {
        public string Name { get; } = name;
        public LuaTarget? TargetLua { get; set; }
        public string? OutputDir { get; set; }
        public bool? EmitLuaFiles { get; set; }
        public List<string> Rules { get; } = [];
        public List<string> Generators { get; } = [];
        public Dictionary<string, object?> Defines { get; } = new(StringComparer.Ordinal);
        public HashSet<LocalizationFormat> I18nFormats { get; } = [];
        public List<(bool IsRemove, string Pattern, string OriginDir)> FileOps { get; } = [];
        public List<(string VirtualPath, string Source)> InlineStrings { get; } = [];
        public List<string> LuaRcPaths { get; } = [];
        public List<string> LuaLibs { get; } = [];
        public HashSet<string> SuppressedDiagnostics { get; } = new(StringComparer.Ordinal);
        public List<LuaFunction> OnMessageHooks { get; } = [];
        public List<LuaFunction> OnFileParsedHooks { get; } = [];
        public List<LuaFunction> OnDiagnosticHooks { get; } = [];
        public List<LuaFunction> BeforeBuildHooks { get; } = [];
        public List<LuaFunction> AfterBuildHooks { get; } = [];
    }

    private readonly LuaState _state;
    private readonly string _rootBaseDir;
    private readonly Func<string, string, CancellationToken, ValueTask>? _scriptRunner;
    private readonly Stack<string> _dirStack = new();

    private string _projectName = "default";
    private string _projectVersion = "0.1.0";
    private readonly TargetDef _rootDefaults = new("__root__");
    private readonly List<TargetDef> _targets = [];
    private readonly Dictionary<string, TargetDef> _targetsByName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OptionDef> _options = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _optionOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RuleDef> _customRules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GeneratorDef> _customGenerators = new(StringComparer.Ordinal);

    private ScopeKind _scope = ScopeKind.Root;
    private TargetDef? _currentTarget;
    private OptionDef? _currentOption;
    private RuleDef? _currentRule;
    private GeneratorDef? _currentGenerator;
    private EraWorkspace? _activeBuildWorkspace;

    public EraBuildDslGlobals(
        LuaState state,
        string? baseDirectory = null,
        IReadOnlyDictionary<string, object?>? optionOverrides = null,
        Func<string, string, CancellationToken, ValueTask>? scriptRunner = null)
    {
        _state = state;
        _rootBaseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(baseDirectory);
        _scriptRunner = scriptRunner;
        _dirStack.Push(_rootBaseDir);

        if (optionOverrides is not null)
        {
            foreach (var (k, v) in optionOverrides)
            {
                _optionOverrides[k] = v;
            }
        }
    }

    private string CurrentDir => _dirStack.Peek();
    private TargetDef ActiveTargetOrRoot => _scope == ScopeKind.Target && _currentTarget is not null ? _currentTarget : _rootDefaults;

    // ------------------------------------------------------------------
    // 项目与作用域声明
    // ------------------------------------------------------------------

    public void SetProject(string name)
    {
        _projectName = name;
        _scope = ScopeKind.Root;
        _currentTarget = null;
        _currentOption = null;
        _currentRule = null;
    }

    public void SetVersion(string version)
    {
        _projectVersion = version;
    }

    public void SetTargetLua(string luaTarget)
    {
        if (!LuaTargetExtensions.TryParse(luaTarget, out var parsed))
        {
            throw new ArgumentException($"不支持的 Lua 标准目标 '{luaTarget}'（支持 lua51 / luajit / lua52 / lua53 / lua54 / luau）。", nameof(luaTarget));
        }

        ActiveTargetOrRoot.TargetLua = parsed;
    }

    public void SetOutdir(string outputDir, bool emitLua = true)
    {
        string resolved = Path.IsPathRooted(outputDir)
            ? outputDir
            : Path.GetFullPath(Path.Combine(CurrentDir, outputDir));
        var dst = ActiveTargetOrRoot;
        dst.OutputDir = resolved;
        dst.EmitLuaFiles = emitLua;
    }

    public void Target(string name)
    {
        if (!_targetsByName.TryGetValue(name, out var t))
        {
            t = new TargetDef(name);
            _targets.Add(t);
            _targetsByName[name] = t;
        }

        _scope = ScopeKind.Target;
        _currentTarget = t;
        _currentOption = null;
        _currentRule = null;
    }

    public void TargetEnd()
    {
        if (_scope == ScopeKind.Target)
        {
            _scope = ScopeKind.Root;
            _currentTarget = null;
        }
    }

    public void Option(string name)
    {
        if (!_options.TryGetValue(name, out var opt))
        {
            opt = new OptionDef(name);
            _options[name] = opt;
        }

        _scope = ScopeKind.Option;
        _currentOption = opt;
        _currentTarget = null;
        _currentRule = null;
    }

    public void OptionEnd()
    {
        if (_scope == ScopeKind.Option)
        {
            _scope = ScopeKind.Root;
            _currentOption = null;
        }
    }

    public void Rule(string name)
    {
        if (!_customRules.TryGetValue(name, out var rule))
        {
            rule = new RuleDef(name);
            _customRules[name] = rule;
        }

        _scope = ScopeKind.Rule;
        _currentRule = rule;
        _currentTarget = null;
        _currentOption = null;
    }

    public void RuleEnd()
    {
        if (_scope == ScopeKind.Rule)
        {
            _scope = ScopeKind.Root;
            _currentRule = null;
        }
    }

    public void Generator(string name)
    {
        if (!_customGenerators.TryGetValue(name, out var gen))
        {
            gen = new GeneratorDef(name);
            _customGenerators[name] = gen;
        }

        _scope = ScopeKind.Generator;
        _currentGenerator = gen;
        _currentTarget = null;
        _currentOption = null;
        _currentRule = null;
    }

    public void GeneratorEnd()
    {
        if (_scope == ScopeKind.Generator)
        {
            _scope = ScopeKind.Root;
            _currentGenerator = null;
        }
    }

    public void OnGenerate(LuaFunction callback)
    {
        if (_scope != ScopeKind.Generator || _currentGenerator is null)
        {
            throw new InvalidOperationException("on_generate() 必须在 generator(\"...\") 作用域内调用。");
        }

        _currentGenerator.Callbacks.Add(callback);
    }

    public void AddGenerators(params string[] names)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null)
        {
            foreach (string n in names)
            {
                if (!string.IsNullOrWhiteSpace(n)) _currentRule.Generators.Add(n.Trim());
            }

            return;
        }

        var dst = ActiveTargetOrRoot;
        foreach (string n in names)
        {
            if (!string.IsNullOrWhiteSpace(n)) dst.Generators.Add(n.Trim());
        }
    }

    // ------------------------------------------------------------------
    // Option 定义与查询
    // ------------------------------------------------------------------

    public void SetDefault(LuaValue value)
    {
        if (_scope != ScopeKind.Option || _currentOption is null)
        {
            throw new InvalidOperationException("set_default() 必须在 option(\"...\") 作用域内调用。");
        }

        _currentOption.DefaultValue = EraWorkspaceModule.ConvertLuaValue(value);
    }

    public void SetValues(params LuaValue[] values)
    {
        if (_scope != ScopeKind.Option || _currentOption is null)
        {
            throw new InvalidOperationException("set_values() 必须在 option(\"...\") 作用域内调用。");
        }

        _currentOption.AllowedValues.Clear();
        foreach (var v in values)
        {
            _currentOption.AllowedValues.Add(EraWorkspaceModule.ConvertLuaValue(v));
        }
    }

    public void SetDescription(string description)
    {
        if (_scope != ScopeKind.Option || _currentOption is null)
        {
            throw new InvalidOperationException("set_description() 必须在 option(\"...\") 作用域内调用。");
        }

        _currentOption.Description = description;
    }

    public void SetConfig(string name, LuaValue value)
    {
        _optionOverrides[name] = EraWorkspaceModule.ConvertLuaValue(value);
    }

    public bool HasConfig(string name)
    {
        object? val = ResolveConfigValue(name);
        return val switch
        {
            null => false,
            bool b => b,
            string s => !string.IsNullOrEmpty(s),
            long l => l != 0,
            double d => d != 0.0,
            _ => true,
        };
    }

    public LuaValue GetConfig(string name)
    {
        object? val = ResolveConfigValue(name);
        return val switch
        {
            null => LuaValue.Nil,
            bool b => b,
            string s => s,
            long l => (double)l,
            int i => (double)i,
            double d => d,
            float f => (double)f,
            _ => val.ToString() ?? string.Empty,
        };
    }

    // ------------------------------------------------------------------
    // 声明式规则 / 宏定义 / 文件集合 / 本地化 / Lua 互操作
    // ------------------------------------------------------------------

    public void AddRules(params string[] rules)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null)
        {
            foreach (string r in rules)
            {
                if (!string.IsNullOrWhiteSpace(r)) _currentRule.SubRules.Add(r.Trim());
            }

            return;
        }

        var dst = ActiveTargetOrRoot;
        foreach (string r in rules)
        {
            if (!string.IsNullOrWhiteSpace(r)) dst.Rules.Add(r.Trim());
        }
    }

    public void AddDefines(LuaValue keyOrTable, LuaValue? value = null)
    {
        var dst = _scope == ScopeKind.Rule && _currentRule is not null
            ? _currentRule.Defines
            : ActiveTargetOrRoot.Defines;

        if (keyOrTable.TryRead<LuaTable>(out var tbl))
        {
            foreach (var kv in tbl)
            {
                if (kv.Key.TryRead<string>(out var k))
                {
                    dst[k] = EraWorkspaceModule.ConvertLuaValue(kv.Value);
                }
            }

            return;
        }

        if (keyOrTable.TryRead<string>(out var key))
        {
            dst[key] = value is { } v && v.Type != LuaValueType.Nil
                ? EraWorkspaceModule.ConvertLuaValue(v)
                : true;
            return;
        }

        throw new ArgumentException("add_defines() 需要传入对象表 { KEY: val } 或 (\"KEY\", val)。", nameof(keyOrTable));
    }

    public void AddFiles(params string[] patterns)
    {
        var dst = ActiveTargetOrRoot;
        string origin = CurrentDir;
        foreach (string p in patterns)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                dst.FileOps.Add((false, p, origin));
            }
        }
    }

    public void RemoveFiles(params string[] patterns)
    {
        var dst = ActiveTargetOrRoot;
        string origin = CurrentDir;
        foreach (string p in patterns)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                dst.FileOps.Add((true, p, origin));
            }
        }
    }

    public void AddI18n(params string[] formats)
    {
        var dst = ActiveTargetOrRoot;
        foreach (string f in formats)
        {
            if (!LocalizationCodec.TryParseFormat(f, out var parsed))
            {
                throw new ArgumentException($"不支持的本地化格式 '{f}'（支持 json / po / csv / tsv / godot_csv）。", nameof(formats));
            }

            dst.I18nFormats.Add(parsed);
        }
    }

    public void AddBuildString(string virtualPath, string source)
    {
        if (_activeBuildWorkspace is not null)
        {
            _activeBuildWorkspace.AddBuildString(virtualPath, source);
            return;
        }

        ActiveTargetOrRoot.InlineStrings.Add((virtualPath, source));
    }

    public void UseLuarc(string luaRcPath = ".luarc.json")
    {
        string resolved = Path.IsPathRooted(luaRcPath)
            ? luaRcPath
            : Path.GetFullPath(Path.Combine(CurrentDir, luaRcPath));
        ActiveTargetOrRoot.LuaRcPaths.Add(resolved);
    }

    public void AddLuaLib(string pathOrDir)
    {
        var jail = new EraPhysicalFileSystem(_rootBaseDir, readOnly: true);
        string resolved = Path.IsPathRooted(pathOrDir)
            ? Path.GetFullPath(pathOrDir)
            : Path.GetFullPath(Path.Combine(CurrentDir, pathOrDir));
        if (!jail.IsPhysicalPathWithinRoot(resolved))
        {
            throw new EraSecurityException(pathOrDir, $"add_lua_lib('{pathOrDir}') 超出工作区根目录边界，已被虚拟文件系统沙箱拦截。");
        }

        ActiveTargetOrRoot.LuaLibs.Add(resolved);
    }

    public void SuppressDiagnostic(params string[] codes)
    {
        var dst = ActiveTargetOrRoot;
        foreach (string c in codes)
        {
            if (!string.IsNullOrWhiteSpace(c)) dst.SuppressedDiagnostics.Add(c.Trim());
        }
    }

    public async ValueTask IncludesAsync(CancellationToken ct, params string[] paths)
    {
        if (_scriptRunner is null)
        {
            throw new InvalidOperationException("includes() 需要通过 EraRuntime.UseWorkspace() 启用脚本执行回调。");
        }

        var jail = new EraPhysicalFileSystem(_rootBaseDir, readOnly: true);

        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string candidate = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(CurrentDir, raw));

            if (!jail.IsPhysicalPathWithinRoot(candidate))
            {
                throw new EraSecurityException(
                    raw,
                    $"includes('{raw}') 试图访问工作区根目录之外的脚本，已被虚拟文件系统沙箱拦截。");
            }

            if (Directory.Exists(candidate))
            {
                candidate = Path.Combine(candidate, "build.ers");
            }

            if (!File.Exists(candidate))
            {
                throw new FileNotFoundException($"includes() 找不到构建脚本: {candidate}");
            }

            string relVirtual = Path.GetRelativePath(_rootBaseDir, candidate).Replace('\\', '/');
            string subDir = Path.GetDirectoryName(candidate) ?? CurrentDir;
            string src = await jail.ReadAllTextAsync(relVirtual, ct);

            // 保存并在子脚本返回后恢复作用域与目录栈
            var prevScope = _scope;
            var prevTarget = _currentTarget;
            var prevOption = _currentOption;
            var prevRule = _currentRule;
            _scope = ScopeKind.Root;
            _currentTarget = null;
            _currentOption = null;
            _currentRule = null;
            _dirStack.Push(subDir);
            try
            {
                await _scriptRunner(src, candidate, ct);
            }
            finally
            {
                _dirStack.Pop();
                _scope = prevScope;
                _currentTarget = prevTarget;
                _currentOption = prevOption;
                _currentRule = prevRule;
            }
        }
    }

    // ------------------------------------------------------------------
    // 脚本域生命周期钩子
    // ------------------------------------------------------------------

    public void OnMessage(LuaFunction callback)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null) _currentRule.OnMessageHooks.Add(callback);
        else ActiveTargetOrRoot.OnMessageHooks.Add(callback);
    }

    public void OnFileParsed(LuaFunction callback)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null) _currentRule.OnFileParsedHooks.Add(callback);
        else ActiveTargetOrRoot.OnFileParsedHooks.Add(callback);
    }

    public void OnDiagnostic(LuaFunction callback)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null) _currentRule.OnDiagnosticHooks.Add(callback);
        else ActiveTargetOrRoot.OnDiagnosticHooks.Add(callback);
    }

    public void BeforeBuild(LuaFunction callback)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null) _currentRule.BeforeBuildHooks.Add(callback);
        else ActiveTargetOrRoot.BeforeBuildHooks.Add(callback);
    }

    public void AfterBuild(LuaFunction callback)
    {
        if (_scope == ScopeKind.Rule && _currentRule is not null) _currentRule.AfterBuildHooks.Add(callback);
        else ActiveTargetOrRoot.AfterBuildHooks.Add(callback);
    }

    // ------------------------------------------------------------------
    // 构建执行入口
    // ------------------------------------------------------------------

}
