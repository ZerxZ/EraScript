using EraScript.Ast;
using EraScript.FileSystem;
using EraScript.LuaInterop;
using EraScript.Semantics;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.Build;

/// <summary>本轮可见的模块导出。外部源码必须通过工作台 VFS 解析和读取。</summary>
internal sealed class WorkspaceModules(EraCompiler compiler, EraWorkspaceOptions options)
{
    private readonly Dictionary<string, EraModuleExports> _exports = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Paths => _exports.Keys;

    public void Register(string path, EraModuleExports exports) => _exports[path] = exports;

    public IReadOnlyDictionary<string, EraModuleExports> Bind(EraScriptFile file, ModuleReferences references,
        string boundaryPath, IEraFileSystem? fileSystem) =>
        references.BindImports(file, path => _exports.GetValueOrDefault(path),
            specifier => LoadExternalModule(specifier, boundaryPath, fileSystem));

    private (string Path, EraModuleExports Exports)? LoadExternalModule(
        string specifier, string boundaryPath, IEraFileSystem? fileSystem)
    {
        if (fileSystem is null) return null;
        try
        {
            var path = fileSystem.ResolveImportPath(specifier, boundaryPath);
            if (path is null) return null;
            if (_exports.TryGetValue(path, out var cached)) return (path, cached);

            EraModuleExports? module;
            if (path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                module = LuaAnnotationLoader.AnalyzeModule(fileSystem.ReadAllText(path), path, compiler.Catalog);
            else if (path.StartsWith('@') && path.EndsWith(".ers", StringComparison.OrdinalIgnoreCase))
                module = compiler.Compile(fileSystem.ReadAllText(path), path, useCache: false, fileSystem: fileSystem,
                    enforceWorkspaceBoundary: options.EnforceWorkspaceImportBoundary).TypeInfo?.Exports;
            else return null;

            if (module is null) return null;
            _exports[path] = module;
            return (path, module);
        }
        catch (EraSecurityException)
        {
            // 越界或未授权的外部模块由类型检查器在原始 import 位置报告 ERA226。
            return null;
        }
    }
}
