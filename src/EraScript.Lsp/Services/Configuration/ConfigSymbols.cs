using EraScript.Config;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>在文档自己的注册目录中查询配置块、结构指令和作用域动词。</summary>
internal sealed class ConfigSymbols(HostTypeCatalog catalog, ConfigScope scope)
{
    private static readonly EraConfigVerbDescriptor[] TopLevel =
    [
        new("includes", new([("path", EraType.String, false)], EraType.Void),
            "显式引入 .erc 模板", "【.erc】引入模板。同目录和祖先目录的 `_defaults.erc` / `defaults.erc` 已自动继承。",
            "includes(\"${1:../custom_template.erc}\")"),
        new("defaults", new([("target_kind", EraType.String, true)], EraType.Void),
            "声明默认属性块", "【.erc】声明默认属性作用域，可通过 `defaults(\"chara\")` 等写法限定实体类型。",
            "defaults(\"${1:chara}\")\n    $0"),
        new("no_auto_defaults", new([], EraType.Void),
            "阻断祖先目录的默认配置", "【.erc】停止自动继承祖先目录中的默认配置。", "no_auto_defaults()"),
    ];

    private static readonly EraConfigVerbDescriptor DefaultsEnd = End("defaults");
    private static readonly EraConfigVerbDescriptor Extends = new(
        "extends", new([("base_key", EraType.String, false)], EraType.Void),
        "继承同类型实体", "【.erc】继承同类型基类实体的字段与集合。", "extends(\"${1:base_key}\")");

    private static EraConfigVerbDescriptor End(string kind) =>
        new($"{kind}_end", new([], EraType.Void), $"显式结束当前 {kind} 作用域",
            $"【.erc】显式闭合当前 `{kind}(...)` 作用域块。", $"{kind}_end()");

    private EraConfigVerbDescriptor Block(string kind)
    {
        if (catalog.ConfigDesugarCatalog.TryGetDescriptor(kind, out var block))
        {
            string tag = kind == "mod" ? "mod.erc" : ".erc";
            return new(kind, new([("key", EraType.String, block.KeyOptional)], EraType.Void),
                block.Description, $"【{tag}】{block.Description}", block.TopLevelSnippet);
        }

        return new(kind, new([("key", EraType.String, false)], EraType.Void), $"宿主扩展配置块 '{kind}'",
            $"【.erc】宿主扩展配置块 `{kind}`。", $"{kind}(\"${{1:key}}\")\n    $0");
    }

    private IEnumerable<EraConfigVerbDescriptor> Verbs()
    {
        var rules = catalog.ConfigDesugarCatalog;
        if (!scope.IsDefaults && scope.Kind != null) yield return ConfigTagVerbs.Entity;
        if (scope.Kind is null)
        {
            // 文件根的字段也是默认值。未限定类型时，同名动词按目录的注册顺序只展示一次。
            foreach (var block in rules.Descriptors.Values)
            {
                if (block.Kind == "mod") continue;
                foreach (var verb in block.Verbs)
                    if (verb.Name != block.Kind + "_end") yield return verb;
            }
        }
        else if (rules.TryGetDescriptor(scope.Kind, out var descriptor))
        {
            foreach (var verb in descriptor.Verbs)
            {
                if (scope.IsDefaults && verb.Name == scope.Kind + "_end") continue;
                yield return verb;
            }
        }
        else if (rules.IsConfigKind(scope.Kind))
        {
            yield return Extends;
            if (!scope.IsDefaults) yield return End(scope.Kind);
        }

        if (scope.IsDefaults) yield return DefaultsEnd;
    }

    private EraConfigVerbDescriptor? Resolve(string name)
    {
        if (name == ConfigTagVerbs.File.Name) return ConfigTagVerbs.File;
        if (name == ConfigTagVerbs.Entity.Name) return ConfigTagVerbs.Entity;
        var structural = TopLevel.FirstOrDefault(v => v.Name == name);
        if (structural is not null) return structural;
        string kind = ConfigScope.CanonicalKind(catalog, name);
        if (catalog.ConfigDesugarCatalog.IsConfigKind(kind)) return Block(kind);
        if (name == "defaults_end") return DefaultsEnd;
        if (name.EndsWith("_end", StringComparison.Ordinal) && catalog.ConfigDesugarCatalog.IsConfigKind(name[..^4]))
            return catalog.ConfigDesugarCatalog.TryGetDescriptor(name[..^4], out var descriptor)
                ? descriptor.Verbs.FirstOrDefault(v => v.Name == name) : End(name[..^4]);

        string verb = name == "inherit" ? "extends" : name;
        return Verbs().FirstOrDefault(v => v.Name == verb);
    }

    internal CallSignature? Signature(string name) =>
        Resolve(name) is { } verb ? new(name, verb.Signature, verb.Documentation) : null;

    internal LspHover? GetHover(string name, LspRange range)
    {
        if (Resolve(name) is { } verb)
            return Hover("eraconfig", name + verb.Signature, verb.Documentation, range);

        // 宿主允许扩展字段。缺少精确类型时只解释动词语义，不借用其他配置块的签名。
        if (EraConfigVerbs.FieldOperation(name) is not { } operation) return null;
        string field = name[(operation.Length + 1)..];
        return operation switch
        {
            "set" => Hover("eraconfig", name + "(value: any) => void", $"设置当前配置块字段 `{field}`。", range),
            "add" => Hover("eraconfig", name + "(...items: any) => void", $"向集合字段 `{field}` 追加元素。", range),
            "remove" => Hover("eraconfig", name + "(...items: any) => void", $"从集合字段 `{field}` 移除元素。", range),
            _ => null,
        };
    }

    internal LspCompletionList Complete(string prefix, bool manifest)
    {
        bool indented = prefix.Length > 0 && char.IsWhiteSpace(prefix[0]);
        bool preferVerbs = indented && (scope.IsDefaults || scope.Kind is not null);
        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(EraConfigVerbDescriptor symbol, bool isVerb = false)
        {
            if (!seen.Add(symbol.Name)) return;
            int tier = isVerb == preferVerbs ? 0 : 1;
            items.Add(new(symbol.Name, isVerb ? LspCompletionItemKind.Method : LspCompletionItemKind.Keyword,
                symbol.Detail, MakeDoc(symbol.Documentation), symbol.Snippet, LspInsertTextFormat.Snippet,
                SortText: $"{tier}_{items.Count:D4}_{symbol.Name}"));
        }

        var rules = catalog.ConfigDesugarCatalog;
        if (manifest && rules.IsConfigKind("mod")) Add(Block("mod"));
        foreach (var kind in rules.Descriptors.Keys) Add(Block(kind));
        foreach (var kind in rules.ExtraKinds) Add(Block(kind));
        string typed = prefix.TrimStart();
        if (typed.Length > 0)
        {
            foreach (var (alias, kind) in catalog.CustomConfigKindAliases)
            {
                if (!alias.StartsWith(typed, StringComparison.Ordinal)) continue;
                var block = Block(kind);
                Add(block with { Name = alias, Snippet = AliasSnippet(block.Snippet, kind, alias) });
            }
        }

        foreach (var directive in TopLevel) Add(directive);
        if (scope.Kind == null && !scope.IsDefaults) Add(ConfigTagVerbs.File);
        int tier = preferVerbs ? 1 : 0;
        items.Add(new("const", LspCompletionItemKind.Keyword, "声明编译期常量",
            InsertText: "const ${1:NAME} = ${2:0}", InsertTextFormat: LspInsertTextFormat.Snippet, SortText: $"{tier}_const"));
        items.Add(new("#assert", LspCompletionItemKind.Keyword, "编译期静态断言",
            InsertText: "#assert(${1:cond}, \"${2:message}\")", InsertTextFormat: LspInsertTextFormat.Snippet, SortText: $"{tier}_assert"));
        foreach (var verb in Verbs()) Add(verb, isVerb: true);
        return new(false, items);
    }
}
