using EraScript.Attributes;
using EraScript.Semantics;

namespace EraScript.Kojo;

/// <summary>由 <c>EraKojoGenerator</c> 生成的口上钩子参数元数据。</summary>
public sealed record EraKojoHookParamDescriptor(
    string DirectiveKey,
    string CanonicalKey,
    EraType ValueType,
    int PositionalIndex,
    bool Optional,
    string Detail,
    string Documentation,
    string Snippet);

/// <summary>由 <c>EraKojoGenerator</c> 生成的口上钩子特性单点真源描述符。</summary>
public sealed record EraKojoHookDescriptor(
    string DirectiveName,
    string CanonicalName,
    IReadOnlyList<string> Aliases,
    bool IsBuiltIn,
    string? DefaultContextTypeName,
    bool IncludeInKojoCompletions,
    bool IncludeInScriptDecorators,
    FunctionType Signature,
    string Detail,
    string Documentation,
    string SnippetWithoutAt,
    string ScriptDecoratorSnippet,
    IReadOnlyList<EraKojoHookParamDescriptor> Parameters);

/// <summary>由 <c>EraKojoGenerator</c> 生成的口上结构/控制流指令描述符。</summary>
public sealed record EraKojoControlDirectiveDescriptor(
    string Name,
    EraKojoDirectiveKind Kind,
    IReadOnlyList<string> Aliases,
    bool IsTopLevel,
    bool HasScriptTail,
    string Detail,
    string Documentation,
    string SnippetWithoutAt);

/// <summary>由 <c>EraKojoGenerator</c> 生成的口上/舞台命令与 <c>@DIRECTIVE</c> 去糖描述符。</summary>
public sealed record EraKojoActionCommandDescriptor(
    string FunctionName,
    string? DirectiveName,
    IReadOnlyList<string> Aliases,
    bool ExposeDirective,
    bool RegisterGlobal,
    bool IsLocalized,
    EraKojoStageEffect StageEffect,
    FunctionType Signature,
    string Detail,
    string Documentation,
    string SnippetWithoutAt)
{
    public EraKojoArgumentStyle ArgumentStyle { get; init; }
    public bool AllowInline { get; init; }
    public bool SupportsInline => AllowInline && ExposeDirective && !string.IsNullOrEmpty(DirectiveName) &&
        (ArgumentStyle == EraKojoArgumentStyle.Names || (Signature.Parameters.Count == 0 && !Signature.IsVariadic));

    internal bool AcceptsCount(int count) => count >= Signature.Parameters.Count(p => !p.Optional) &&
        (Signature.IsVariadic || count <= Signature.Parameters.Count);

    internal string[] ReadLiteralArguments(string body) => ArgumentStyle switch
    {
        EraKojoArgumentStyle.Text when body.Length != 0 => [body],
        EraKojoArgumentStyle.Names => body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        _ => [],
    };
}

/// <summary>由 <c>EraKojoGenerator</c> 生成的 <c>@CHOICE</c> / <c>@CASE</c> 元数据键描述符。</summary>
public sealed record EraKojoMetaKeyDescriptor(
    string Name,
    string CanonicalKey,
    EraKojoMetaTarget Targets,
    bool ValueIsExpression,
    bool InterpolateStringValue,
    bool IncludeInChoiceCompletions,
    string Detail,
    string Documentation,
    string Snippet)
{
    public EraKojoLiteralKind DialogueValue { get; init; }
}

/// <summary>由 <c>EraKojoGenerator</c> 生成的行内演出节奏标签描述符。</summary>
public sealed record EraKojoPacingTagDescriptor(
    string Label,
    string RegexPattern,
    string InsertText,
    bool IsSnippet,
    bool IncludeInCompletions,
    string Detail,
    string Documentation)
{
    public EraKojoPacingEffect Effect { get; init; }
}

/// <summary>由 <c>EraKojoGenerator</c> 生成的 <c>[EraKojoLibrary]</c> 聚合描述符。</summary>
public sealed record EraKojoLibraryDescriptor(
    bool IsBuiltIn,
    IReadOnlyList<EraKojoControlDirectiveDescriptor> ControlDirectives,
    IReadOnlyList<EraKojoActionCommandDescriptor> Commands,
    IReadOnlyList<EraKojoMetaKeyDescriptor> MetaKeys,
    IReadOnlyList<EraKojoPacingTagDescriptor> PacingTags);

/// <summary>
/// <c>.erk</c> 表驱动口上解析、去糖、格式化、可视化编解码、语法高亮与 LSP 单点真源注册表。
/// </summary>
public sealed class EraKojoCatalog
{
    private readonly List<EraKojoControlDirectiveDescriptor> _controlList = [];
    private readonly Dictionary<EraKojoDirectiveKind, List<string>> _controlPrefixesByKind = [];
    private readonly Dictionary<string, EraKojoControlDirectiveDescriptor> _controlsByName = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nonHookDirectiveNames = new(StringComparer.Ordinal);

    private readonly List<EraKojoHookDescriptor> _hookList = [];
    private readonly Dictionary<string, EraKojoHookDescriptor> _hooksByDirectiveOrAlias = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraKojoHookDescriptor> _hooksByCanonical = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraKojoHookParamDescriptor> _globalHookParams = new(StringComparer.Ordinal);

    private readonly List<EraKojoActionCommandDescriptor> _commandList = [];
    private readonly Dictionary<string, EraKojoActionCommandDescriptor> _commandsByFunction = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraKojoActionCommandDescriptor> _actionsByDirectiveOrAlias = new(StringComparer.Ordinal);

    private readonly List<EraKojoMetaKeyDescriptor> _metaKeyList = [];
    private readonly Dictionary<string, EraKojoMetaKeyDescriptor> _metaKeysByName = new(StringComparer.Ordinal);

    private readonly List<EraKojoPacingTagDescriptor> _pacingTags = [];
    private readonly HashSet<string> _pacingTagLabels = new(StringComparer.Ordinal);

    public IReadOnlyList<EraKojoControlDirectiveDescriptor> ControlDirectives => _controlList;
    public IReadOnlyDictionary<string, EraKojoControlDirectiveDescriptor> ControlsByName => _controlsByName;
    public IReadOnlyList<EraKojoHookDescriptor> Hooks => _hookList;
    public IReadOnlyDictionary<string, EraKojoHookDescriptor> HooksByDirectiveOrAlias => _hooksByDirectiveOrAlias;
    public IReadOnlyDictionary<string, EraKojoHookDescriptor> HooksByCanonical => _hooksByCanonical;
    public IReadOnlyDictionary<string, EraKojoHookParamDescriptor> GlobalHookParams => _globalHookParams;
    public IReadOnlyList<EraKojoActionCommandDescriptor> Commands => _commandList;
    public IReadOnlyDictionary<string, EraKojoActionCommandDescriptor> CommandsByFunction => _commandsByFunction;
    public IReadOnlyDictionary<string, EraKojoActionCommandDescriptor> ActionsByDirectiveOrAlias => _actionsByDirectiveOrAlias;
    public IReadOnlyList<EraKojoMetaKeyDescriptor> MetaKeys => _metaKeyList;
    public IReadOnlyDictionary<string, EraKojoMetaKeyDescriptor> MetaKeysByName => _metaKeysByName;
    public IReadOnlyList<EraKojoPacingTagDescriptor> PacingTags => _pacingTags;

    public EraKojoCatalog(
        IEnumerable<EraKojoLibraryDescriptor>? initialLibraries = null,
        IEnumerable<EraKojoHookDescriptor>? initialHooks = null)
    {
        if (initialLibraries is not null)
        {
            foreach (var lib in initialLibraries)
            {
                RegisterLibrary(lib);
            }
        }

        if (initialHooks is not null)
        {
            foreach (var hook in initialHooks)
            {
                RegisterHook(hook);
            }
        }
    }

    public void RegisterLibrary(EraKojoLibraryDescriptor library)
    {
        foreach (var ctrl in library.ControlDirectives)
        {
            RegisterControlDirective(ctrl);
        }

        foreach (var cmd in library.Commands)
        {
            RegisterCommand(cmd);
        }

        foreach (var meta in library.MetaKeys)
        {
            RegisterMetaKey(meta);
        }

        foreach (var tag in library.PacingTags)
        {
            if (_pacingTagLabels.Add(tag.Label))
            {
                _pacingTags.Add(tag);
            }
        }
    }

    public void RegisterControlDirective(EraKojoControlDirectiveDescriptor descriptor)
    {
        if (_controlsByName.TryAdd(descriptor.Name, descriptor))
        {
            _controlList.Add(descriptor);
        }
        else
        {
            _controlsByName[descriptor.Name] = descriptor;
        }

        if (!_controlPrefixesByKind.TryGetValue(descriptor.Kind, out var prefixes))
        {
            prefixes = [];
            _controlPrefixesByKind[descriptor.Kind] = prefixes;
        }

        AddPrefix(prefixes, "@" + descriptor.Name);
        if (descriptor.Kind != EraKojoDirectiveKind.SectionHeader)
        {
            _nonHookDirectiveNames.Add(descriptor.Name);
        }

        foreach (string alias in descriptor.Aliases)
        {
            if (string.IsNullOrWhiteSpace(alias)) continue;
            AddPrefix(prefixes, "@" + alias);
            _controlsByName[alias] = descriptor;
            if (!alias.Contains(' ') && descriptor.Kind != EraKojoDirectiveKind.SectionHeader)
            {
                _nonHookDirectiveNames.Add(alias);
            }
        }
    }

    public void RegisterHook(EraKojoHookDescriptor descriptor)
    {
        int existingIdx = _hookList.FindIndex(h => h.DirectiveName == descriptor.DirectiveName);
        if (existingIdx >= 0)
        {
            _hookList[existingIdx] = descriptor;
        }
        else
        {
            _hookList.Add(descriptor);
        }

        _hooksByDirectiveOrAlias[descriptor.DirectiveName] = descriptor;
        _hooksByCanonical[descriptor.CanonicalName] = descriptor;
        foreach (string alias in descriptor.Aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
            {
                _hooksByDirectiveOrAlias[alias] = descriptor;
            }
        }

        foreach (var p in descriptor.Parameters)
        {
            if (!string.IsNullOrWhiteSpace(p.DirectiveKey))
            {
                _globalHookParams.TryAdd(p.DirectiveKey, p);
            }
        }
    }

    public void RegisterCommand(EraKojoActionCommandDescriptor descriptor)
    {
        int existingIdx = _commandList.FindIndex(c => c.FunctionName == descriptor.FunctionName);
        if (existingIdx >= 0)
        {
            _commandList[existingIdx] = descriptor;
        }
        else
        {
            _commandList.Add(descriptor);
        }

        _commandsByFunction[descriptor.FunctionName] = descriptor;

        if (descriptor.ExposeDirective && !string.IsNullOrWhiteSpace(descriptor.DirectiveName))
        {
            _actionsByDirectiveOrAlias[descriptor.DirectiveName] = descriptor;
            _nonHookDirectiveNames.Add(descriptor.DirectiveName);
            foreach (string alias in descriptor.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    _actionsByDirectiveOrAlias[alias] = descriptor;
                    _nonHookDirectiveNames.Add(alias);
                }
            }
        }
    }

    public void RegisterMetaKey(EraKojoMetaKeyDescriptor descriptor)
    {
        int existingIdx = _metaKeyList.FindIndex(m => m.Name == descriptor.Name);
        if (existingIdx >= 0)
        {
            _metaKeyList[existingIdx] = descriptor;
        }
        else
        {
            _metaKeyList.Add(descriptor);
        }

        _metaKeysByName[descriptor.Name] = descriptor;
    }

    public bool IsNonHookDirectiveName(string rawNameWithoutAt) =>
        _nonHookDirectiveNames.Contains(rawNameWithoutAt);

    public IReadOnlyList<string> GetPrefixes(EraKojoDirectiveKind kind) =>
        _controlPrefixesByKind.TryGetValue(kind, out var list) ? list : [];

    public bool TryStripDirective(
        string trimmed,
        EraKojoDirectiveKind kind,
        out string rest,
        bool allowEmptyTail = false,
        char extraDelimiter = '\0')
    {
        if (!_controlPrefixesByKind.TryGetValue(kind, out var prefixes))
        {
            rest = "";
            return false;
        }

        for (int i = 0; i < prefixes.Count; i++)
        {
            string kw = prefixes[i];
            if (allowEmptyTail && (trimmed == kw || (extraDelimiter == ':' && trimmed == kw + ":")))
            {
                rest = "";
                return true;
            }

            if (trimmed.StartsWith(kw, StringComparison.Ordinal) &&
                trimmed.Length > kw.Length &&
                (char.IsWhiteSpace(trimmed[kw.Length]) ||
                 (extraDelimiter != '\0' && trimmed[kw.Length] == extraDelimiter)))
            {
                rest = trimmed[kw.Length..].Trim();
                return true;
            }
        }

        rest = "";
        return false;
    }

    public bool IsBareDirective(string trimmed, EraKojoDirectiveKind kind, bool allowTrailingColon = false)
    {
        if (!_controlPrefixesByKind.TryGetValue(kind, out var prefixes)) return false;
        string clean = allowTrailingColon ? trimmed.TrimEnd(':').Trim() : trimmed;
        for (int i = 0; i < prefixes.Count; i++)
        {
            if (clean == prefixes[i]) return true;
        }

        return false;
    }

    /// <summary>
    /// 尝试匹配 <c>@BGM "night"</c>、<c>@BGM("night")</c> 或宿主自定义 <c>@CUTIN "ace", "dmg"</c> 动作指令行。
    /// </summary>
    public bool TryMatchActionDirective(
        string trimmed,
        out EraKojoActionCommandDescriptor command,
        out string argsRest,
        out bool parenthesized)
    {
        command = null!;
        argsRest = "";
        parenthesized = false;

        if (trimmed.Length < 2 || trimmed[0] != '@') return false;
        int pos = 1;
        while (pos < trimmed.Length && (trimmed[pos] == '_' || char.IsLetterOrDigit(trimmed[pos])))
        {
            pos++;
        }

        if (pos <= 1) return false;
        string head = trimmed[1..pos];
        if (!_actionsByDirectiveOrAlias.TryGetValue(head, out var found))
        {
            return false;
        }

        if (pos == trimmed.Length)
        {
            command = found;
            return true;
        }

        char next = trimmed[pos];
        if (next == '(')
        {
            command = found;
            argsRest = trimmed[pos..].Trim();
            parenthesized = true;
            return true;
        }

        if (char.IsWhiteSpace(next))
        {
            string after = trimmed[pos..].Trim();
            command = found;
            argsRest = after;
            parenthesized = found.ArgumentStyle == EraKojoArgumentStyle.Script && after.StartsWith('(') && after.EndsWith(')');
            return true;
        }

        return false;
    }

    public bool IsTopLevelDirectiveOrHookLine(
        string trimmed,
        IReadOnlySet<string>? extraRegisteredHooks = null,
        IReadOnlyDictionary<string, string>? extraHookAliases = null)
    {
        if (trimmed.Length < 2 || trimmed[0] != '@') return false;
        int pos = 1;
        while (pos < trimmed.Length && (trimmed[pos] == '_' || char.IsLetterOrDigit(trimmed[pos]))) pos++;
        if (pos <= 1) return false;

        string head = trimmed[1..pos];
        if (_controlsByName.TryGetValue(head, out var ctrl) && ctrl.IsTopLevel)
        {
            return true;
        }

        if (_nonHookDirectiveNames.Contains(head))
        {
            return false;
        }

        if (_hooksByDirectiveOrAlias.ContainsKey(head) || _hooksByCanonical.ContainsKey(head))
        {
            return true;
        }

        if (extraHookAliases is not null && extraHookAliases.ContainsKey(head))
        {
            return true;
        }

        if (extraRegisteredHooks is not null)
        {
            foreach (string h in extraRegisteredHooks)
            {
                if (h.Equals(head, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }

        return char.IsAsciiLetterUpper(head[0]);
    }

    public string NormalizeHookName(
        string rawAttrName,
        IReadOnlySet<string>? extraRegisteredHooks = null,
        IReadOnlyDictionary<string, string>? extraHookAliases = null)
    {
        if (_hooksByDirectiveOrAlias.TryGetValue(rawAttrName, out var byDir))
        {
            return byDir.CanonicalName;
        }

        if (_hooksByCanonical.TryGetValue(rawAttrName, out var byCan))
        {
            return byCan.CanonicalName;
        }

        if (extraHookAliases is not null && extraHookAliases.TryGetValue(rawAttrName, out var mapped))
        {
            return mapped;
        }

        if (extraRegisteredHooks is not null)
        {
            foreach (string registeredHook in extraRegisteredHooks)
            {
                if (registeredHook.Equals(rawAttrName, StringComparison.OrdinalIgnoreCase))
                {
                    return registeredHook;
                }
            }
        }

        return rawAttrName;
    }

    public string NormalizeHookArgumentName(string canonicalHookName, string rawArgName)
    {
        if (_hooksByCanonical.TryGetValue(canonicalHookName, out var hook))
        {
            for (int i = 0; i < hook.Parameters.Count; i++)
            {
                if (hook.Parameters[i].DirectiveKey == rawArgName)
                {
                    return hook.Parameters[i].CanonicalKey;
                }
            }
        }

        if (_globalHookParams.TryGetValue(rawArgName, out var globalParam))
        {
            return globalParam.CanonicalKey;
        }

        return rawArgName;
    }

    public bool LooksLikeChoiceMetaBlock(string inside)
    {
        int colon = inside.IndexOf(':');
        if (colon <= 0) return false;
        string firstKey = inside[..colon].Trim();
        return _metaKeysByName.TryGetValue(firstKey, out var meta) &&
               (meta.Targets & EraKojoMetaTarget.Choice) != 0;
    }

    public bool TryGetMetaKey(string key, EraKojoMetaTarget target, out EraKojoMetaKeyDescriptor descriptor)
    {
        if (_metaKeysByName.TryGetValue(key, out var found) && (found.Targets & target) != 0)
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }

    public bool TryStripScriptTailPrefix(string trimmedPrefix, out string scriptPrefix)
    {
        if (!trimmedPrefix.StartsWith('@'))
        {
            scriptPrefix = "";
            return false;
        }

        foreach (var ctrl in _controlList)
        {
            if (!ctrl.HasScriptTail) continue;
            string p1 = "@" + ctrl.Name + " ";
            if (trimmedPrefix.StartsWith(p1, StringComparison.Ordinal))
            {
                scriptPrefix = trimmedPrefix[p1.Length..];
                return true;
            }

            foreach (string alias in ctrl.Aliases)
            {
                string pa = "@" + alias + " ";
                if (trimmedPrefix.StartsWith(pa, StringComparison.Ordinal))
                {
                    scriptPrefix = trimmedPrefix[pa.Length..];
                    return true;
                }
            }
        }

        if (TryMatchActionDirective(trimmedPrefix, out var action, out string actionRest, out bool parenthesized) &&
            (parenthesized || action.ArgumentStyle == EraKojoArgumentStyle.Script) &&
            trimmedPrefix.Length > 2 &&
            (trimmedPrefix.Contains(' ') || trimmedPrefix.Contains('(')))
        {
            scriptPrefix = actionRest.TrimStart('(');
            return true;
        }

        scriptPrefix = "";
        return false;
    }

    private static void AddPrefix(List<string> list, string prefix)
    {
        if (!list.Contains(prefix))
        {
            list.Add(prefix);
        }
    }
}
