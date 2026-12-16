using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Workspace.Dependencies;

internal readonly record struct SourceDependency(string Consumer, string Dependency, SourceSpan Span);

/// <summary>解析项目内的文件引用。前序批次的导出可绑定，但不参与本批次排序。</summary>
internal sealed class ModuleReferences
{
    // 正文编辑会创建新的 ImportDecl。解析目标由使用方路径和原始模块名决定。
    private readonly Dictionary<(string Consumer, string Specifier), string> _imports = [];
    private readonly List<SourceDependency> _dependencies = [];
    public IReadOnlyList<SourceDependency> Dependencies => _dependencies;

    public static ModuleReferences Resolve(IReadOnlyList<ParsedSource> files, IEnumerable<string> knownFiles,
        bool autoIncludeConfigDefaults)
    {
        var batchPaths = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(knownFiles, StringComparer.OrdinalIgnoreCase);
        known.UnionWith(batchPaths);

        var references = new ModuleReferences();
        foreach (var file in files)
        {
            if (file.Ast is not { } ast) continue;
            if (autoIncludeConfigDefaults && file.Kind == EraFileKind.Config && !SourcePaths.HasResetInheritedDefaults(ast))
            {
                var start = new SourceSpan(file.Path, 1, 1, 0);
                foreach (string defaults in SourcePaths.FindAncestorAutoDefaultPaths(file.Path, batchPaths))
                    references._dependencies.Add(new(file.Path, defaults, start));
            }

            foreach (var declaration in ast.Declarations)
            {
                string? specifier = Specifier(declaration);
                if (specifier is null) continue;
                string? resolved = SourcePaths.Resolve(file.Path, specifier, known);
                if (resolved is null) continue;

                if (declaration is ImportDecl) references._imports[(ast.FilePath, specifier)] = resolved;
                if (batchPaths.Contains(resolved))
                    references._dependencies.Add(new(file.Path, resolved, declaration.Span));
            }
        }

        return references;
    }

    internal static string? Specifier(EraDecl declaration) => declaration switch
    {
        ImportDecl import => import.ModulePath,
        IncludeDecl include => include.Path,
        _ => null,
    };

    /// <summary>导入绑定沿用建立依赖边时选中的路径。仅在工作台中允许从挂载点补充外部模块。</summary>
    public Dictionary<string, EraModuleExports> BindImports(EraScriptFile file,
        Func<string, EraModuleExports?> findExports,
        Func<string, (string Path, EraModuleExports Exports)?>? loadExternal = null)
    {
        var imports = new Dictionary<string, EraModuleExports>(StringComparer.OrdinalIgnoreCase);
        foreach (var import in file.Declarations.OfType<ImportDecl>())
        {
            if (_imports.TryGetValue((file.FilePath, import.ModulePath), out var path) && findExports(path) is { } exports)
            {
                imports[import.ModulePath] = exports;
                imports[path] = exports;
            }
            else if (loadExternal?.Invoke(import.ModulePath) is { } external)
            {
                imports[import.ModulePath] = external.Exports;
                imports[external.Path] = external.Exports;
            }
        }
        return imports;
    }
}
