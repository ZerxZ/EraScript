using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Config;
using EraScript.Kojo;
using EraScript.LuaInterop;

namespace EraScript.Semantics;

/// <summary>
/// 宿主 API 与内容键白名单目录（由 C# 后端/源生成器注入，零反射）。
/// </summary>
public sealed partial class HostTypeCatalog
{
    private readonly Dictionary<string, EraType> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _namedTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _talentKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraTalentDefinition> _talentDefinitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraFlagDefinition> _flagDefinitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _defaultExpressions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _customConfigKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _customConfigKindAliases = new(StringComparer.Ordinal);
    private readonly EraConfigDesugarCatalog _configDesugarCatalog = EraBuiltInConfigs.CreateDefaultDesugarCatalog();
    private readonly EraKojoCatalog _kojoCatalog = EraBuiltInKojo.CreateDefaultCatalog();
    private readonly HashSet<string> _kojoHookAttributes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hookDefaultContextTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hookAttributeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _localizationFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _configKeysByKind = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, EraType>> _configRegistryMembers = new(StringComparer.Ordinal);
    private long _version;

    public IReadOnlyDictionary<string, EraType> Globals => _globals;
    public IReadOnlyDictionary<string, EraType> NamedTypes => _namedTypes;
    public IReadOnlySet<string> TalentKeys => _talentKeys;
    public IReadOnlyDictionary<string, EraTalentDefinition> TalentDefinitions => _talentDefinitions;
    public IReadOnlyDictionary<string, EraFlagDefinition> FlagDefinitions => _flagDefinitions;
    public IReadOnlySet<string> DefaultExpressions => _defaultExpressions;
    /// <summary>下游宿主外部注册的自定义 <c>.erc</c> 配置块关键字集合（例如 <c>card_pack</c>、<c>duel_ruleset</c>）。</summary>
    public IReadOnlySet<string> CustomConfigKinds => _customConfigKinds;
    /// <summary>下游宿主外部注册的自定义配置块中/日文别名到英文主规范键的映射（例如 <c>卡包</c> → <c>card_pack</c>）。</summary>
    public IReadOnlyDictionary<string, string> CustomConfigKindAliases => _customConfigKindAliases;
    /// <summary>由 <c>[EraConfig]</c> 源生成器与外部宿主注册驱动的 <c>.erc</c> Xmake 去糖规则与动词元数据目录。</summary>
    public EraConfigDesugarCatalog ConfigDesugarCatalog => _configDesugarCatalog;
    /// <summary>由 <c>[EraKojoHook]</c> / <c>[EraKojoLibrary]</c> 源生成器与外部宿主注册驱动的 <c>.erk</c> 口上指令与元数据目录。</summary>
    public EraKojoCatalog KojoCatalog => _kojoCatalog;
    /// <summary>被识别为口上/演出钩子的特性名集合（用于严格分层校验 <c>ERA219</c>）。</summary>
    public IReadOnlySet<string> KojoHookAttributes => _kojoHookAttributes;
    /// <summary>钩子特性名到默认上下文类型名的映射（未标注参数类型时自动推导，且 <c>.erk</c> 可省略显式 <c>(ctx)</c>）。</summary>
    public IReadOnlyDictionary<string, string> HookDefaultContextTypes => _hookDefaultContextTypes;
    /// <summary>下游宿主外部注册的自定义钩子特性别名到英文主特性名的映射（例如 <c>决斗</c> → <c>Duel</c>）。</summary>
    public IReadOnlyDictionary<string, string> HookAttributeAliases => _hookAttributeAliases;
    /// <summary>由本地化提取器自动提取首字符串实参的全局演出/文本函数名集合（默认 <c>nar</c>、<c>toast</c>）。</summary>
    public IReadOnlySet<string> LocalizationFunctions => _localizationFunctions;
    /// <summary>目录变更版本号（每次注册类型、全局符号、素質、表情或外部扩展时递增，用于编译器缓存失效）。</summary>
    public long Version => Volatile.Read(ref _version);

    public HostTypeCatalog RegisterType(string name, EraType type)
    {
        _namedTypes[name] = type;
        Interlocked.Increment(ref _version);
        return this;
    }

    public HostTypeCatalog RegisterGlobal(string name, EraType type)
    {
        _globals[name] = type;
        Interlocked.Increment(ref _version);
        return this;
    }

    public HostTypeCatalog AddTalents(params string[] talents)
    {
        foreach (string t in talents)
        {
            _talentKeys.Add(t);
            _talentDefinitions.TryAdd(t, new EraTalentDefinition(t, EraTalentKind.Bool));
        }

        if (talents.Length > 0) Interlocked.Increment(ref _version);
        return this;
    }

    public IReadOnlySet<string> GetConfigKeys(string kind) =>
        _configKeysByKind.TryGetValue(kind, out var set) ? set : new HashSet<string>(StringComparer.Ordinal);

    public HostTypeCatalog AddDefaultExpressions(params string[] expressions)
    {
        foreach (string e in expressions) _defaultExpressions.Add(e);
        if (expressions.Length > 0) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册由 <c>[EraConfig]</c> 源生成器生成的配置块描述符（单点真源：同时注入去糖规则表、多语种别名与 LSP 动词元数据）。
    /// </summary>
    public HostTypeCatalog RegisterConfigDescriptor(EraConfigKindDescriptor descriptor)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Kind)) return this;
        _configDesugarCatalog.RegisterDescriptor(descriptor);
        if (!descriptor.IsBuiltIn)
        {
            _customConfigKinds.Add(descriptor.Kind);
        }

        foreach (string alias in descriptor.Aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _customConfigKindAliases[alias] = descriptor.Kind;
            }
        }

        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 向词法/语法分析器注册下游宿主特有的 <c>.erc</c> 配置块关键字（如 <c>card_pack</c>、<c>duel_ruleset</c>）。
    /// 注册后仅在配置块声明位生效，在 <c>.ers</c> 中仍可作为普通变量/参数标识符使用，并在 <c>.erk</c> 中自动触发 <c>ERA218</c>。
    /// </summary>
    public HostTypeCatalog RegisterConfigKind(params string[] kinds)
    {
        bool changed = false;
        foreach (string kind in kinds)
        {
            if (!string.IsNullOrWhiteSpace(kind))
            {
                _configDesugarCatalog.RegisterBareKind(kind);
                if (_customConfigKinds.Add(kind))
                {
                    changed = true;
                }
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 向词法/语法分析器注册下游宿主特有的 <c>.erc</c> 配置块关键字及其可选中/日文别名（编译后统一归一化为英文主规范键 <paramref name="canonicalKind"/>）。
    /// </summary>
    public HostTypeCatalog RegisterConfigKindAliases(string canonicalKind, params string[] aliases)
    {
        if (string.IsNullOrWhiteSpace(canonicalKind)) return this;
        _configDesugarCatalog.RegisterBareKind(canonicalKind);
        bool changed = _customConfigKinds.Add(canonicalKind);
        foreach (string alias in aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _customConfigKindAliases[alias] = canonicalKind;
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册下游宿主自定义的演出/口上钩子特性名，可选绑定默认上下文参数类型名（需在 <see cref="NamedTypes"/> 中注册）
    /// 与中/日文特性别名（在 <c>.erk</c> 中自动归一化为英文主特性名）。
    /// </summary>
    public HostTypeCatalog RegisterHookAttribute(
        string attributeName,
        string? defaultContextTypeName = null,
        bool isKojoHook = true,
        IReadOnlyList<string>? aliases = null)
    {
        if (string.IsNullOrWhiteSpace(attributeName)) return this;
        if (isKojoHook)
        {
            _kojoHookAttributes.Add(attributeName);
        }

        if (!string.IsNullOrWhiteSpace(defaultContextTypeName))
        {
            _hookDefaultContextTypes[attributeName] = defaultContextTypeName;
        }

        if (aliases is not null)
        {
            foreach (string alias in aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    _hookAttributeAliases[alias] = attributeName;
                }
            }
        }

        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册由 <c>[EraKojoHook]</c> 源生成器生成的口上钩子描述符（单点真源：同时注入 <see cref="KojoCatalog"/>、规范钩子特性、默认上下文类型与别名）。
    /// </summary>
    public HostTypeCatalog RegisterKojoHook(EraKojoHookDescriptor descriptor)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.CanonicalName)) return this;
        _kojoCatalog.RegisterHook(descriptor);
        return RegisterHookAttribute(
            descriptor.CanonicalName,
            descriptor.DefaultContextTypeName,
            isKojoHook: true,
            descriptor.Aliases);
    }

    /// <summary>
    /// 注册由 <c>[EraKojoLibrary]</c> 源生成器生成的口上指令与演出命令库（单点真源：同时注入 <c>.erk</c> <c>@DIRECTIVE</c> 去糖规则、全局函数签名、本地化提取函数与 LSP 元数据）。
    /// </summary>
    public HostTypeCatalog RegisterKojoLibrary(EraKojoLibraryDescriptor descriptor, bool overwriteExistingGlobals = true)
    {
        if (descriptor is null) return this;
        _kojoCatalog.RegisterLibrary(descriptor);

        foreach (var cmd in descriptor.Commands)
        {
            if (cmd.RegisterGlobal && (overwriteExistingGlobals || !_globals.ContainsKey(cmd.FunctionName)))
            {
                _globals[cmd.FunctionName] = cmd.Signature;
            }

            if (cmd.IsLocalized)
            {
                _localizationFunctions.Add(cmd.FunctionName);
            }
        }

        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// 注册下游宿主自定义的可本地化全局演出/文本函数名（例如 <c>cutin</c>、<c>banner</c>），
    /// 编译器将对其字符串参数执行 <c>{placeholder}</c> 校验并自动提取至本地化词条。
    /// </summary>
    public HostTypeCatalog RegisterLocalizationFunction(params string[] functionNames)
    {
        bool changed = false;
        foreach (string name in functionNames)
        {
            if (!string.IsNullOrWhiteSpace(name) && _localizationFunctions.Add(name))
            {
                changed = true;
            }
        }

        if (changed) Interlocked.Increment(ref _version);
        return this;
    }

    public bool IsKojoHookAttribute(string attributeName) => _kojoHookAttributes.Contains(attributeName);

    public bool TryGetHookDefaultContextType(string attributeName, out EraType contextType)
    {
        if (_hookDefaultContextTypes.TryGetValue(attributeName, out var typeName) &&
            _namedTypes.TryGetValue(typeName, out var resolved))
        {
            contextType = resolved;
            return true;
        }

        contextType = EraType.Any;
        return false;
    }

    /// <summary>加载 Lua 内置标准库（string/table/math/utf8/coroutine/basic 等）静态类型签名。</summary>
    public HostTypeCatalog UseLuaStdLib(
        LuaTarget target = LuaTarget.Lua54,
        IReadOnlyDictionary<string, string>? builtinOverrides = null)
    {
        LuaStdLibCatalog.Install(this, target, builtinOverrides);
        return this;
    }

    /// <summary>直接从 Lua 源码自动推导类型（支持 EmmyLua / LuaLS 注解与纯无注解 Lua 模块）。</summary>
    public HostTypeCatalog LoadLuaSource(string luaSource, string filePath = "<memory>.lua")
    {
        LuaAnnotationLoader.LoadFromSource(this, luaSource, filePath);
        return this;
    }

    /// <summary>直接从磁盘 <c>.lua</c> 文件自动推导类型并注入目录。</summary>
    public HostTypeCatalog LoadLuaFile(string filePath)
    {
        LuaAnnotationLoader.LoadFromFile(this, filePath);
        return this;
    }

    /// <summary>扫描目录下全部 <c>.lua</c> 文件（含 <c>---@meta</c> 声明库与普通模块）并自动推导类型。</summary>
    public HostTypeCatalog LoadLuaDirectory(string directoryPath, bool recursive = true)
    {
        LuaAnnotationLoader.LoadFromDirectory(this, directoryPath, recursive: recursive);
        return this;
    }

    /// <summary>读取 <c>.luarc.json</c>，自动加载 <c>runtime.builtin</c>、<c>workspace.library</c> 与 <c>diagnostics.globals</c>。</summary>
    public HostTypeCatalog LoadFromLuaRc(string luaRcPath, bool loadStdLib = true)
    {
        LuaRcConfig.LoadFromFile(luaRcPath).ApplyTo(this, loadStdLib);
        return this;
    }

    /// <summary>将当前宿主类型目录导出为 EmmyLua &amp; LuaLS 兼容的 <c>---@meta</c> Lua 声明文件内容。</summary>
    public string ExportMetaLua(string? metaName = null) =>
        LuaAnnotationEmitter.EmitMetaLua(this, metaName);

    private static ClassType CreateStringBuilderType()
    {
        var members = new Dictionary<string, ClassMemberInfo>(StringComparer.Ordinal);
        var sbType = new ClassType("StringBuilder", [], members);

        static ClassMemberInfo Field(string name, EraType type) =>
            new(name, type, IsPrivate: false, IsReadOnly: true, IsMethod: false, IsPropertyGetter: false, IsStatic: false);
        static ClassMemberInfo Method(string name, FunctionType fn) =>
            new(name, fn, IsPrivate: false, IsReadOnly: true, IsMethod: true, IsPropertyGetter: false, IsStatic: false);

        members["length"] = Field("length", EraType.Int);
        members["is_empty"] = Field("is_empty", EraType.Bool);
        members["indent_level"] = Field("indent_level", EraType.Int);

        members["append"] = Method("append", new FunctionType([("value", EraType.Any, false)], sbType));
        members["append_line"] = Method("append_line", new FunctionType([("value", EraType.Any, true)], sbType));
        members["append_join"] = Method("append_join", new FunctionType([("sep", EraType.String, false), ("items", EraType.Any, false)], sbType));
        members["append_lines"] = Method("append_lines", new FunctionType([("items", EraType.Any, false)], sbType));
        members["append_indent"] = Method("append_indent", new FunctionType([("value", EraType.Any, true)], sbType));
        members["append_indent_line"] = Method("append_indent_line", new FunctionType([("value", EraType.Any, true)], sbType));
        members["indent"] = Method("indent", new FunctionType([("delta", EraType.Int, true)], sbType));
        members["dedent"] = Method("dedent", new FunctionType([("delta", EraType.Int, true)], sbType));
        members["clear"] = Method("clear", new FunctionType([], sbType));
        members["to_string"] = Method("to_string", new FunctionType([], EraType.String));

        return sbType;
    }

    private static HostTypeCatalog RegisterBuiltInRuntimeTypes(HostTypeCatalog catalog)
    {
        var sbType = CreateStringBuilderType();
        var okFn = new FunctionType([("value", EraType.Any, false)], new ResultType(EraType.Any, EraType.Any));
        var errFn = new FunctionType([("error", EraType.Any, false)], new ResultType(EraType.Any, EraType.Any));
        return catalog
            .RegisterType("int", EraType.Int)
            .RegisterType("float", EraType.Float)
            .RegisterType("bool", EraType.Bool)
            .RegisterType("string", EraType.String)
            .RegisterGlobal("Ok", okFn)
            .RegisterGlobal("Err", errFn)
            .RegisterType("void", EraType.Void)
            .RegisterType("any", EraType.Any)
            .RegisterType("StringBuilder", sbType);
    }

    /// <summary>
    /// 创建纯独立脚本模式的类型目录（仅包含基础标量类型 <c>int/float/bool/string/void/any</c> 与内置 <c>StringBuilder</c>，
    /// 不注入任何 Era/VN 领域类型与全局函数），适用于将 <c>.ers</c> 作为独立带类型 Lua 超集（类 TypeScript）使用。
    /// </summary>
    public static HostTypeCatalog CreateStandalone()
    {
        return RegisterBuiltInRuntimeTypes(new HostTypeCatalog());
    }

    /// <summary>
    /// 创建包含 EraScript 基础角色/对话/世界类型的默认目录（零特定游戏业务耦合；
    /// 特定业务配置块、类型与钩子可通过 <see cref="RegisterConfigKind"/>、<see cref="RegisterHookAttribute"/>、
    /// <see cref="RegisterLocalizationFunction"/> 与 <see cref="RegisterType"/> 由外部宿主按需注册）。
    /// </summary>
    public static HostTypeCatalog CreateDefault()
    {
        var catalog = new HostTypeCatalog()
            .AddDefaultExpressions("normal", "smile", "surprised", "blush", "shocked", "excited", "smirk", "shy", "happy", "angry", "confident", "flustered")
            .AddTalents("female", "male", "lover", "affection", "cheerful", "curious", "spellcaster", "maid", "energetic", "gentle", "polite", "cooking_lover", "monster_spirit");

        var talentsBag = new HostObjectType("TalentBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var flagsBag = new HostObjectType("FlagBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var ablBag = new HostObjectType("AblBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);
        var relationsBag = new HostObjectType("RelationBag", new Dictionary<string, EraType>(), AllowDynamicMembers: true);

        var charaType = new HostObjectType(
            "Chara",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["key"] = EraType.String,
                ["name"] = EraType.String,
                ["call_name"] = EraType.String,
                ["favor"] = EraType.Int,
                ["stamina"] = EraType.Int,
                ["energy"] = EraType.Int,
                ["talents"] = talentsBag,
                ["flags"] = flagsBag,
                ["abl"] = ablBag,
                ["relations"] = relationsBag,
            },
            IsCharacter: true,
            AllowedExpressions: catalog.DefaultExpressions);

        var worldType = new HostObjectType(
            "World",
            new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["day"] = EraType.Int,
                ["dp"] = EraType.Int,
                ["slot"] = EraType.String,
                ["location"] = EraType.String,
                ["flags"] = flagsBag,
            });

        // Math / Str / Rng 由 Roslyn 源生成器（EraScript.Generators）按需 Opt-In 注册，
        // 避免在编译器与运行时两边重复维护签名（单点真源）。
        RegisterBuiltInRuntimeTypes(catalog)
            .RegisterType("Chara", charaType)
            .RegisterType("World", worldType)
            .RegisterGlobal("world", worldType)
            .RegisterGlobal("player", charaType)
            .RegisterGlobal("target", charaType)
            .RegisterGlobal("self", charaType);

        EraBuiltInKojo.RegisterDefaultsToCatalog(catalog);
        return catalog;
    }
}
