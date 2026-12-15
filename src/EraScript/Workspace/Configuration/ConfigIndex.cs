using EraScript.Ast;
using EraScript.Compilation;
using EraScript.Config;
using EraScript.Semantics;

namespace EraScript.Workspace.Configuration;

/// <summary>登记当前批次的实体类型，先收齐声明，再补全可能跨文件前向引用的基类字段。</summary>
internal sealed class ConfigIndex(HostTypeCatalog catalog, bool autoIncludeDefaults,
    HostTypeCatalog.ProjectSchemas? project = null)
{
    private readonly ConfigDefaults _defaults = new(autoIncludeDefaults);
    public IEnumerable<string> KnownPaths => _defaults.KnownPaths;

    public IReadOnlyDictionary<string, ResolvedConfig> Prepare(IEnumerable<ParsedSource> orderedFiles,
        BatchDiagnostics diagnostics, Action<string, string>? onInheritance = null)
    {
        var files = orderedFiles.Where(file => file.IsValid && file.Kind == EraFileKind.Config)
            .Select(file => file.Ast!).ToArray();

        if (files.Length == 0)
        {
            // 最后一份配置被删除或解析失败时，也必须撤销上次的项目声明。
            project?.Publish();
            return new Dictionary<string, ResolvedConfig>();
        }

        var inheritance = new EraConfigInheritance();
        var derived = new Dictionary<(string Kind, string Key), (ConfigDecl Declaration, List<ConfigEntry> Defaults)>();
        var inherited = new Dictionary<string, IReadOnlyList<ConfigEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var constTypes = CollectFileConstTypes(file);
            inherited[file.FilePath] = _defaults.Process(file, (entity, visibleDefaults) =>
            {
                inheritance.Add(entity);
                Register(entity, visibleDefaults, constTypes);

                if (!string.IsNullOrWhiteSpace(entity.Key) && entity.Entries.Any(entry => entry.Key == "extends"))
                    derived.TryAdd((entity.Kind.ToLowerInvariant(), entity.Key), (entity, [.. visibleDefaults]));
            });
        }

        var bases = inheritance.Resolve(diagnostics.Report, requireKnownBase: true, onInheritance);
        foreach (var (key, chain) in bases)
        {
            var (declaration, defaults) = derived[key];
            defaults.AddRange(chain);
            Register(declaration, defaults, null);
        }

        project?.Publish();
        new ConfigIntegrityValidator(catalog, diagnostics).Validate(files, inherited, bases);
        return inherited.ToDictionary(pair => pair.Key, pair => new ResolvedConfig(pair.Value, bases),
            StringComparer.OrdinalIgnoreCase);
    }

    private void Register(ConfigDecl entity, IReadOnlyList<ConfigEntry> defaults,
        IReadOnlyDictionary<string, EraType>? constants)
    {
        if (project is null) catalog.RegisterConfigSchema(entity, defaults, constants);
        else project.Register(entity, defaults, constants);
    }

    private static Dictionary<string, EraType> CollectFileConstTypes(EraScriptFile ast)
    {
        var map = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var d in ast.Declarations)
        {
            if (d is TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v })
            {
                map[v.Name] = HostTypeCatalog.InferStaticConfigExprType(v.Initializer, map);
            }
        }

        return map;
    }
}
