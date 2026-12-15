using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Compilation;
using EraScript.Diagnostics;
using EraScript.LuaInterop;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Modules;

/// <summary>沿导入链检查脚本。每个模块只解析一次，只有编辑器请求的文档需要发射 Lua。</summary>
internal sealed class LspModuleAnalyzer(
    LspProjectFiles files,
    LspDocumentCache cache,
    Func<string, string, (HostTypeCatalog Catalog, bool IsBuildScript)> createCatalog,
    EraDiagnosticOptions options)
{
    private readonly HashSet<string> _visiting = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CheckedModule(
        HostTypeCatalog Catalog,
        bool IsBuildScript,
        FileAnalysis? Analysis,
        IReadOnlyList<EraDiagnostic> ParseDiagnostics,
        Dictionary<string, string> Paths,
        Dictionary<string, EraModuleExports> Imports);

    public AnalyzedDocument AnalyzeDocument(string uri, string text)
    {
        string path = files.Entry.Physical;
        var module = Check(files.Entry, text);
        var result = module.Analysis?.Emit(EraEmitOptions.Default)
            ?? new EraCompileResult(false, null, "", new EraSourceMap(path), options.Filter(module.ParseDiagnostics), []);

        return new(uri, path, text, EraLspWorkspace.SplitLines(text), result.FileKind, module.IsBuildScript,
            result, module.Catalog, module.Paths, module.Imports);
    }

    public EraModuleExports? LoadExports(ModulePath path)
    {
        if (_visiting.Contains(path.Physical)) return null;
        if (cache.FindExports(files.Root, path) is { } cached) return cached;
        if (files.Read(path) is not { } text) return null;

        if (path.Physical.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
        {
            var exports = LuaAnnotationLoader.AnalyzeModule(text, path.Physical);
            cache.StoreExports(files.Root, path, exports);
            return exports;
        }

        Check(path, text);
        return cache.FindExports(files.Root, path);
    }

    private CheckedModule Check(ModulePath path, string text)
    {
        var (catalog, isBuildScript) = createCatalog(path.Physical, text);
        var (ast, diagnostics) = EraParser.Parse(text, path.Physical, catalog);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var imports = new Dictionary<string, EraModuleExports>(StringComparer.Ordinal);
        if (ast is null) return new(catalog, isBuildScript, null, diagnostics, paths, imports);

        _visiting.Add(path.Physical);
        try
        {
            foreach (var declaration in ast.Declarations)
            {
                if (declaration is ImportDecl import)
                {
                    if (Resolve(import.ModulePath) is not { } target) continue;
                    paths[import.ModulePath] = target.Physical;
                    if (LoadExports(target) is { } exports) imports[import.ModulePath] = exports;
                }
                else if (declaration is IncludeDecl include)
                {
                    Resolve(include.Path);
                }
            }
        }
        finally
        {
            _visiting.Remove(path.Physical);
        }

        var analyzer = new FileAnalyzer(catalog, options)
        {
            Imports = imports,
            FileSystem = files.FileSystem,
            VirtualFilePath = path.Virtual,
            EnforceWorkspaceBoundary = true,
        };
        var analysis = analyzer.AnalyzeSingle(ast, diagnostics);
        cache.SyntaxTrees[path.Physical] = analysis.File;
        cache.StoreExports(files.Root, path, PartialExports.Augment(analysis.File, analysis.Types.Exports));
        return new(catalog, isBuildScript, analysis, diagnostics, paths, imports);

        ModulePath? Resolve(string specifier) =>
            files.Resolve(path, specifier, candidate => cache.Observe(candidate, path.Physical));
    }
}
