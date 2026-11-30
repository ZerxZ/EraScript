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

    public async ValueTask<LuaTable> BuildTargetAsync(string name, CancellationToken ct)
    {
        if (!_targetsByName.TryGetValue(name, out var target))
        {
            throw new KeyNotFoundException($"找不到构建目标 target(\"{name}\")。");
        }

        return await ExecuteTargetAsync(target, ct);
    }

    public async ValueTask<LuaTable> BuildAllAsync(CancellationToken ct)
    {
        var targetsToBuild = _targets.Count > 0
            ? _targets
            : [CreateImplicitDefaultTarget()];

        if (targetsToBuild.Count == 1)
        {
            var single = await ExecuteTargetAsync(targetsToBuild[0], ct);
            single["project"] = _projectName;
            single["version"] = _projectVersion;
            var targetsMap = new LuaTable { [targetsToBuild[0].Name] = single };
            single["targets"] = targetsMap;
            return single;
        }

        bool allSuccess = true;
        int totalFiles = 0, totalConfigs = 0, totalScripts = 0, totalKojos = 0;
        int totalParsed = 0, totalGenerated = 0, totalErrors = 0, totalWarnings = 0, totalParaTranz = 0;
        var mergedLua = new LuaTable();
        var mergedDiags = new LuaTable();
        var mergedGenFiles = new LuaTable();
        int diagIdx = 1, genIdx = 1;
        var targetsTable = new LuaTable();

        foreach (var target in targetsToBuild)
        {
            var rep = await ExecuteTargetAsync(target, ct);
            targetsTable[target.Name] = rep;

            if (!rep["success"].Read<bool>()) allSuccess = false;
            totalFiles += (int)rep["file_count"].Read<double>();
            totalConfigs += (int)rep["config_count"].Read<double>();
            totalScripts += (int)rep["script_count"].Read<double>();
            totalKojos += (int)rep["kojo_count"].Read<double>();
            totalParsed += (int)rep["parsed_count"].Read<double>();
            totalGenerated += (int)rep["generated_count"].Read<double>();
            totalErrors += (int)rep["error_count"].Read<double>();
            totalWarnings += (int)rep["warning_count"].Read<double>();
            totalParaTranz += (int)rep["paratranz_count"].Read<double>();

            if (rep["lua_by_file"].TryRead<LuaTable>(out var lbf))
            {
                foreach (var kv in lbf) mergedLua[kv.Key] = kv.Value;
            }

            if (rep["diagnostics"].TryRead<LuaTable>(out var dt))
            {
                for (int i = 1; i <= dt.ArrayLength; i++) mergedDiags[diagIdx++] = dt[i];
            }

            if (rep["generated_files"].TryRead<LuaTable>(out var gf))
            {
                for (int i = 1; i <= gf.ArrayLength; i++) mergedGenFiles[genIdx++] = gf[i];
            }
        }

        return new LuaTable
        {
            ["workspace"] = _projectName,
            ["project"] = _projectName,
            ["version"] = _projectVersion,
            ["success"] = allSuccess,
            ["file_count"] = totalFiles,
            ["config_count"] = totalConfigs,
            ["script_count"] = totalScripts,
            ["kojo_count"] = totalKojos,
            ["parsed_count"] = totalParsed,
            ["generated_count"] = totalGenerated,
            ["generated_files"] = mergedGenFiles,
            ["error_count"] = totalErrors,
            ["warning_count"] = totalWarnings,
            ["diagnostics"] = mergedDiags,
            ["paratranz_count"] = totalParaTranz,
            ["lua_by_file"] = mergedLua,
            ["targets"] = targetsTable,
        };
    }

    private TargetDef CreateImplicitDefaultTarget() => new(_projectName);

    private async ValueTask<LuaTable> ExecuteTargetAsync(TargetDef target, CancellationToken ct)
    {
        var opts = new EraWorkspaceOptions
        {
            BaseDirectory = _rootBaseDir,
            TargetLua = target.TargetLua ?? _rootDefaults.TargetLua ?? LuaTarget.Lua52,
            OutputDirectory = target.OutputDir ?? _rootDefaults.OutputDir,
            EmitLuaFiles = target.EmitLuaFiles ?? _rootDefaults.EmitLuaFiles ?? false,
        };

        // 如果设置了 OutputDirectory 但未显式指定 EmitLuaFiles，默认落盘
        if (opts.OutputDirectory is not null && target.EmitLuaFiles is null && _rootDefaults.EmitLuaFiles is null)
        {
            opts.EmitLuaFiles = true;
        }

        // 收集所有规则（Root -> Target，支持自定义 rule 递归展开）
        var resolvedRules = new List<string>();
        var visitedRules = new HashSet<string>(StringComparer.Ordinal);
        void CollectRules(IEnumerable<string> names)
        {
            foreach (string r in names)
            {
                if (!visitedRules.Add(r)) continue;
                resolvedRules.Add(r);
                if (_customRules.TryGetValue(r, out var custom))
                {
                    CollectRules(custom.SubRules);
                }
            }
        }

        CollectRules(_rootDefaults.Rules);
        CollectRules(target.Rules);

        var onMessageHooks = new List<LuaFunction>();
        var onFileParsedHooks = new List<LuaFunction>();
        var onDiagnosticHooks = new List<LuaFunction>();
        var beforeBuildHooks = new List<LuaFunction>();
        var afterBuildHooks = new List<LuaFunction>();
        var resolvedGenerators = new List<string>();
        var seenGenerators = new HashSet<string>(StringComparer.Ordinal);
        void AddGenUnique(IEnumerable<string> names)
        {
            foreach (string g in names)
            {
                if (seenGenerators.Add(g)) resolvedGenerators.Add(g);
            }
        }

        // 先应用规则（内置 + 自定义规则）
        foreach (string ruleName in resolvedRules)
        {
            ApplyBuiltInRule(ruleName, opts);
            if (_customRules.TryGetValue(ruleName, out var custom))
            {
                foreach (var (dk, dv) in custom.Defines) opts.ComptimeDefines[dk] = dv;
                AddGenUnique(custom.Generators);
                onMessageHooks.AddRange(custom.OnMessageHooks);
                onFileParsedHooks.AddRange(custom.OnFileParsedHooks);
                onDiagnosticHooks.AddRange(custom.OnDiagnosticHooks);
                beforeBuildHooks.AddRange(custom.BeforeBuildHooks);
                afterBuildHooks.AddRange(custom.AfterBuildHooks);
            }
        }

        AddGenUnique(_rootDefaults.Generators);
        AddGenUnique(target.Generators);

        // 应用 defines（Root -> Target）
        foreach (var (k, v) in _rootDefaults.Defines) opts.ComptimeDefines[k] = v;
        foreach (var (k, v) in target.Defines) opts.ComptimeDefines[k] = v;

        // 应用 i18n（Root + Target）
        foreach (var fmt in _rootDefaults.I18nFormats) opts.ExportLocalizationFormats.Add(fmt);
        foreach (var fmt in target.I18nFormats) opts.ExportLocalizationFormats.Add(fmt);

        // 应用诊断抑制（Root + Target）
        foreach (string c in _rootDefaults.SuppressedDiagnostics) opts.Diagnostics.SuppressedCodes.Add(c);
        foreach (string c in target.SuppressedDiagnostics) opts.Diagnostics.SuppressedCodes.Add(c);

        // 汇总钩子（Rule -> Root -> Target）
        onMessageHooks.AddRange(_rootDefaults.OnMessageHooks);
        onMessageHooks.AddRange(target.OnMessageHooks);
        onFileParsedHooks.AddRange(_rootDefaults.OnFileParsedHooks);
        onFileParsedHooks.AddRange(target.OnFileParsedHooks);
        onDiagnosticHooks.AddRange(_rootDefaults.OnDiagnosticHooks);
        onDiagnosticHooks.AddRange(target.OnDiagnosticHooks);
        beforeBuildHooks.AddRange(_rootDefaults.BeforeBuildHooks);
        beforeBuildHooks.AddRange(target.BeforeBuildHooks);
        afterBuildHooks.AddRange(_rootDefaults.AfterBuildHooks);
        afterBuildHooks.AddRange(target.AfterBuildHooks);

        var ws = EraWorkspace.Create(target.Name, opts);

        // 注册源代码生成器（自定义 build.ers generator(...) 与内置 era.* 生成器）
        foreach (string genName in resolvedGenerators)
        {
            if (_customGenerators.TryGetValue(genName, out var customGen))
            {
                var captured = customGen;
                ws.AddAsyncGenerator(captured.Name, async (genCtx, token) =>
                {
                    var luaCtx = BuildGeneratorContextTable(genCtx);
                    foreach (var cb in captured.Callbacks)
                    {
                        await _state.CallAsync(cb, [luaCtx], token);
                    }
                });
            }
            else if (EraBuiltInGenerators.TryCreate(genName, out var builtIn) && builtIn is not null)
            {
                ws.AddGenerator(builtIn);
            }
            else
            {
                throw new ArgumentException($"找不到源代码生成器 '{genName}'（请先通过 generator(\"{genName}\") 定义或使用内置 era.auto_summary / era.erc_catalog）。");
            }
        }

        // 加载 .luarc.json 与外部 Lua 库
        foreach (string rc in _rootDefaults.LuaRcPaths.Concat(target.LuaRcPaths))
        {
            ws.UseLuaRc(rc);
        }

        foreach (string lib in _rootDefaults.LuaLibs.Concat(target.LuaLibs))
        {
            ws.AddLuaLibrary(lib);
        }

        // 解析文件通配符（Root 操作 -> Target 操作，按声明顺序求值 add_files / remove_files）
        var combinedOps = _rootDefaults.FileOps.Concat(target.FileOps);
        foreach (var (fullPath, virtualPath) in EraGlobMatcher.ResolveFiles(_rootBaseDir, combinedOps))
        {
            ws.AddBuildFile(fullPath, virtualPath);
        }

        foreach (var (vpath, src) in _rootDefaults.InlineStrings.Concat(target.InlineStrings))
        {
            ws.AddBuildString(vpath, src);
        }

        // 绑定编译消息拦截器
        if (onMessageHooks.Count > 0 || onFileParsedHooks.Count > 0 || onDiagnosticHooks.Count > 0)
        {
            ws.OnMessageAsync(async (msg, token) =>
            {
                LuaTable? tbl = null;
                LuaTable GetTbl() => tbl ??= EraWorkspaceModule.ToMessageTable(msg);

                foreach (var fn in onMessageHooks)
                {
                    await _state.CallAsync(fn, [GetTbl()], token);
                }

                if (msg.Kind == EraWorkspaceMessageKind.FileParsed && onFileParsedHooks.Count > 0)
                {
                    foreach (var fn in onFileParsedHooks)
                    {
                        await _state.CallAsync(fn, [GetTbl()], token);
                    }
                }

                if (msg.Kind == EraWorkspaceMessageKind.Diagnostic && onDiagnosticHooks.Count > 0)
                {
                    foreach (var fn in onDiagnosticHooks)
                    {
                        await _state.CallAsync(fn, [GetTbl()], token);
                    }
                }
            });
        }

        var prevActive = _activeBuildWorkspace;
        _activeBuildWorkspace = ws;
        try
        {
            if (beforeBuildHooks.Count > 0)
            {
                var ctxTbl = new LuaTable
                {
                    ["target"] = target.Name,
                    ["project"] = _projectName,
                    ["version"] = _projectVersion,
                };
                foreach (var fn in beforeBuildHooks)
                {
                    await _state.CallAsync(fn, [ctxTbl], ct);
                }
            }

            var result = await ws.BuildAsync(ct);
            var report = EraWorkspaceModule.ToReportTable(result);

            if (afterBuildHooks.Count > 0)
            {
                foreach (var fn in afterBuildHooks)
                {
                    await _state.CallAsync(fn, [report], ct);
                }
            }

            return report;
        }
        finally
        {
            _activeBuildWorkspace = prevActive;
        }
    }

    private LuaTable BuildGeneratorContextTable(EraGeneratorContext genCtx)
    {
        var tbl = new LuaTable
        {
            ["workspace"] = genCtx.WorkspaceName,
            ["project"] = _projectName,
            ["version"] = _projectVersion,
        };

        tbl["add_source"] = new LuaFunction((ctx, _) =>
        {
            string hint = ctx.GetArgument<string>(0);
            string src = ctx.GetArgument<string>(1);
            genCtx.AddSource(hint, src);
            return new(ctx.Return());
        });

        tbl["report_error"] = new LuaFunction((ctx, _) =>
        {
            string code = ctx.GetArgument<string>(0);
            string msg = ctx.GetArgument<string>(1);
            genCtx.ReportDiagnostic(code, DiagnosticSeverity.Error, msg);
            return new(ctx.Return());
        });

        tbl["report_warning"] = new LuaFunction((ctx, _) =>
        {
            string code = ctx.GetArgument<string>(0);
            string msg = ctx.GetArgument<string>(1);
            genCtx.ReportDiagnostic(code, DiagnosticSeverity.Warning, msg);
            return new(ctx.Return());
        });

        tbl["configs"] = new LuaFunction((ctx, _) =>
        {
            string? kind = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var k) ? k : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, cfg) in genCtx.GetConfigs(kind))
            {
                var fieldsTbl = new LuaTable();
                foreach (var entry in cfg.Entries)
                {
                    fieldsTbl[entry.Key] = AstExprToLuaValue(entry.Value);
                }

                arr[idx++] = new LuaTable
                {
                    ["kind"] = cfg.Kind,
                    ["key"] = cfg.Key ?? "",
                    ["file"] = file,
                    ["fields"] = fieldsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["classes"] = new LuaFunction((ctx, _) =>
        {
            string? attr = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var a) ? a : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, cls) in genCtx.GetClasses(attr))
            {
                var attrsTbl = new LuaTable();
                for (int i = 0; i < cls.Attributes.Count; i++) attrsTbl[i + 1] = cls.Attributes[i].Name;

                var fieldsTbl = new LuaTable();
                int fIdx = 1;
                foreach (var cp in cls.PrimaryCtorParams)
                {
                    if (cp.AccessModifier is not null) fieldsTbl[fIdx++] = cp.Name;
                }

                var methodsTbl = new LuaTable();
                int mIdx = 1;
                foreach (var m in cls.Members)
                {
                    switch (m)
                    {
                        case ClassFieldMember f: fieldsTbl[fIdx++] = f.Name; break;
                        case ClassPropertyMember p: fieldsTbl[fIdx++] = p.Name; break;
                        case ClassMethodMember mm: methodsTbl[mIdx++] = mm.Name; break;
                    }
                }

                arr[idx++] = new LuaTable
                {
                    ["name"] = cls.Name,
                    ["is_partial"] = cls.IsPartial,
                    ["is_export"] = cls.IsExport,
                    ["file"] = file,
                    ["attributes"] = attrsTbl,
                    ["fields"] = fieldsTbl,
                    ["methods"] = methodsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["enums"] = new LuaFunction((ctx, _) =>
        {
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, en) in genCtx.GetEnums())
            {
                var membersTbl = new LuaTable();
                for (int i = 0; i < en.Members.Count; i++) membersTbl[i + 1] = en.Members[i].Name;
                arr[idx++] = new LuaTable
                {
                    ["name"] = en.Name,
                    ["is_partial"] = en.IsPartial,
                    ["is_export"] = en.IsExport,
                    ["file"] = file,
                    ["members"] = membersTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["functions"] = new LuaFunction((ctx, _) =>
        {
            string? attr = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var a) ? a : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, fn) in genCtx.GetFunctions(attr))
            {
                var attrsTbl = new LuaTable();
                for (int i = 0; i < fn.Attributes.Count; i++) attrsTbl[i + 1] = fn.Attributes[i].Name;
                arr[idx++] = new LuaTable
                {
                    ["name"] = fn.Name,
                    ["is_export"] = fn.IsExport,
                    ["file"] = file,
                    ["attributes"] = attrsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        return tbl;
    }

    private static LuaValue AstExprToLuaValue(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => s.Value,
        IntLiteralExpr i => (double)i.Value,
        FloatLiteralExpr f => f.Value,
        BoolLiteralExpr b => b.Value,
        UnaryExpr { Operator: "-", Operand: IntLiteralExpr i } => -(double)i.Value,
        UnaryExpr { Operator: "-", Operand: FloatLiteralExpr f } => -f.Value,
        ArrayLiteralExpr arr => BuildArrayTable(arr),
        ObjectLiteralExpr obj => BuildObjectTable(obj),
        _ => LuaValue.Nil,
    };

    private static LuaTable BuildArrayTable(ArrayLiteralExpr arr)
    {
        var t = new LuaTable();
        int idx = 1;
        foreach (var el in arr.Elements)
        {
            if (!el.IsSpread) t[idx++] = AstExprToLuaValue(el.Expression);
        }

        return t;
    }

    private static LuaTable BuildObjectTable(ObjectLiteralExpr obj)
    {
        var t = new LuaTable();
        foreach (var e in obj.Entries)
        {
            if (!e.IsSpread && e.Key is not null) t[e.Key] = AstExprToLuaValue(e.Value);
        }

        return t;
    }

    private static void ApplyBuiltInRule(string ruleName, EraWorkspaceOptions opts)
    {
        switch (ruleName.Trim().ToLowerInvariant())
        {
            case "era.strict_roles":
                opts.StrictFileSeparation = true;
                break;
            case "era.strict_warnings":
                opts.TreatWarningsAsErrors = true;
                break;
            case "era.emit_annotations":
                opts.EmitLuaAnnotations = true;
                break;
            case "era.emit_meta":
                opts.EmitMetaLuaFile = true;
                opts.EmitLuaRcJson = true;
                break;
            case "era.emit_lua":
                opts.EmitLuaFiles = true;
                break;
            case "era.no_emit_lua":
                opts.EmitLuaFiles = false;
                break;
            case "era.no_emit_generated":
                opts.EmitGeneratedSources = false;
                break;
            case "era.no_hints":
                opts.Diagnostics.EnableInfoHints = false;
                opts.Diagnostics.EnableLuaCompatHints = false;
                opts.Diagnostics.EnableUnknownFieldWarnings = false;
                opts.Diagnostics.EnableLocalizationWarnings = false;
                break;
            case "mode.debug":
                opts.ComptimeDefines["DEBUG"] = true;
                opts.ComptimeDefines["RELEASE"] = false;
                break;
            case "mode.release":
                opts.ComptimeDefines["DEBUG"] = false;
                opts.ComptimeDefines["RELEASE"] = true;
                opts.Diagnostics.EnableInfoHints = false;
                break;
        }
    }

    private object? ResolveConfigValue(string name)
    {
        if (_optionOverrides.TryGetValue(name, out var overridden))
        {
            return overridden;
        }

        if (_options.TryGetValue(name, out var opt))
        {
            return opt.DefaultValue;
        }

        return null;
    }

    /// <summary>
    /// <c>build.ers</c> 强类型构建常量枚举单点真源表（零手写字符串、编译期拼写检查 + IDE 自动补全）：
    /// <c>LuaTarget.*</c>、<c>EraRule.*</c>、<c>I18n.*</c>、<c>EraGenerator.*</c>、<c>ConfigKind.*</c>。
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuiltInConstantGroups { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["LuaTarget"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Lua51"] = "lua51",
                ["LuaJIT"] = "luajit",
                ["Lua52"] = "lua52",
                ["Lua53"] = "lua53",
                ["Lua54"] = "lua54",
                ["Luau"] = "luau",
            },
            ["EraRule"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["StrictRoles"] = "era.strict_roles",
                ["StrictWarnings"] = "era.strict_warnings",
                ["EmitAnnotations"] = "era.emit_annotations",
                ["EmitMeta"] = "era.emit_meta",
                ["EmitLua"] = "era.emit_lua",
                ["NoEmitLua"] = "era.no_emit_lua",
                ["NoEmitGenerated"] = "era.no_emit_generated",
                ["NoHints"] = "era.no_hints",
                ["Debug"] = "mode.debug",
                ["Release"] = "mode.release",
            },
            ["I18n"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Json"] = "json",
                ["Po"] = "po",
                ["GodotCsv"] = "godot_csv",
                ["Csv"] = "csv",
                ["Tsv"] = "tsv",
            },
            ["EraGenerator"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AutoSummary"] = "era.auto_summary",
                ["ErcCatalog"] = "era.erc_catalog",
            },
            ["ConfigKind"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Game"] = "game",
                ["Chara"] = "chara",
                ["Talent"] = "talent",
                ["Flag"] = "flag",
                ["Item"] = "item",
                ["Location"] = "location",
            },
        };

    /// <summary>向 Lua 沙箱注入强类型构建常量表（<c>LuaTarget</c>/<c>EraRule</c>/<c>I18n</c>/<c>EraGenerator</c>/<c>ConfigKind</c>）。</summary>
    public static void InstallConstantsToLua(LuaState state)
    {
        foreach (var (groupName, members) in BuiltInConstantGroups)
        {
            var tbl = new LuaTable();
            foreach (var (k, v) in members)
            {
                tbl[k] = v;
            }

            state.Environment[groupName] = tbl;
        }
    }

    /// <summary>向编译器 <see cref="HostTypeCatalog"/> 注册强类型构建常量表（成员类型均为 <c>string</c>，错写成员直接触发 <c>ERA206</c>）。</summary>
    public static void RegisterConstantsToCatalog(HostTypeCatalog catalog)
    {
        foreach (var (groupName, members) in BuiltInConstantGroups)
        {
            var memberTypes = members.ToDictionary(kv => kv.Key, _ => EraType.String, StringComparer.Ordinal);
            var hostObj = new HostObjectType(groupName, memberTypes);
            catalog.RegisterType(groupName, hostObj);
            catalog.RegisterGlobal(groupName, hostObj);
        }
    }
}
