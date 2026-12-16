using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Packaging;

namespace EraScript.Runtime;

/// <summary>管理单个运行时的模块解析与导出缓存。include 每次执行，import 只缓存成功的加载。</summary>
internal sealed class RuntimeModules<TValue>(
    RuntimeExecution<TValue> execution, EraCompiler compiler, Func<TValue> emptyExports,
    Func<IReadOnlyList<EraDiagnostic>, Exception> compileError)
{
    private readonly Dictionary<string, TValue> _exports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    internal LuaTarget Target { get; set; } = LuaTarget.Lua52;
    internal IEraFileSystem? FileSystem { get; set; }
    internal Func<string, string?>? Resolver { get; set; }

    internal void Register(string path, TValue exports)
    {
        _exports[path] = exports;
        _aliases.Remove(path);
    }

    internal bool Invalidate(string path)
    {
        if (!_exports.Remove(path)) return false;
        // 同名短路径可能已指向另一个包内模块，只撤销仍归当前文件的别名。
        foreach (var (alias, target) in _aliases)
            if (target == path) _aliases.Remove(alias);
        return true;
    }

    // 入口脚本与嵌套模块使用同一份解析上下文，避免编译和实际读取走不同的挂载边界。
    internal async ValueTask<(EraCompileResult CompileResult, TValue[] ReturnValues)> ExecuteSourceAsync(
        string source, string file, CancellationToken ct, bool throwOnCompileErrors = true,
        bool strictFileSeparation = false, bool importing = false)
    {
        var compiled = compiler.Compile(source, file,
            emitOptions: EraEmitOptions.ForTarget(Target, emitSandboxGuard: execution.Sandbox.IsEnabled),
            fragmentResolver: Resolver, strictFileSeparation: strictFileSeparation,
            fileSystem: FileSystem, enforceWorkspaceBoundary: FileSystem != null);
        if (importing && compiled.FileKind == EraFileKind.Kojo && compiled.Ast is not { IsFragmentLibrary: true })
            throw new InvalidOperationException($"只能导入独立的 @FRAGMENT 库：{file}");
        if (!compiled.Success)
        {
            if (throwOnCompileErrors) throw compileError(compiled.Diagnostics);
            return (compiled, []);
        }

        return (compiled, await execution.RunAsync(compiled.LuaCode, file, compiled.SourceMap, ct));
    }

    internal async ValueTask<TValue> ImportAsync(string specifier, CancellationToken ct)
    {
        if (execution.Sources is { CurrentBundle: { } bundle, CurrentFile: { } from })
        {
            // 优先按包内路径查找，不能让另一个目录最后加载的同名模块覆盖当前导入。
            var library = bundle.ResolveFragment(specifier, from);
            var path = library ?? bundle.ResolveScript(specifier, from);
            if (path != null)
            {
                if (_exports.TryGetValue(path, out var exports)) return exports;
                string kind = library == null ? "模块" : "片段库";
                throw new InvalidDataException($"{kind} {path} 必须在 {from} 之前加载。");
            }
        }

        var resolved = Resolve(specifier, importing: true);
        var file = _aliases.GetValueOrDefault(resolved, resolved);
        if (_exports.TryGetValue(file, out var cached)) return cached;
        var source = await ReadAsync(file, importing: true, ct);
        var values = file.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)
            ? await execution.RunAsync(source, file, null, ct)
            : (await ExecuteSourceAsync(source, file, ct, importing: true)).ReturnValues;

        var result = values.Length > 0 ? values[0] : emptyExports();
        Register(file, result);
        return result;
    }

    internal async ValueTask IncludeAsync(string specifier, CancellationToken ct)
    {
        var file = Resolve(specifier, importing: false);
        var source = await ReadAsync(file, importing: false, ct);
        await ExecuteSourceAsync(source, file, ct);
    }

    private string Resolve(string specifier, bool importing)
    {
        if (FileSystem == null) return specifier;
        var path = FileSystem.ResolveImportPath(specifier, execution.Sources.CurrentFile);
        if (path != null) return path;
        // 宿主可预注册没有对应磁盘文件的导出，但必须先经过 VFS 的路径检查。
        if (importing && (_exports.ContainsKey(specifier) || _aliases.ContainsKey(specifier))) return specifier;
        string kind = importing ? "模块" : "include 文件";
        throw new FileNotFoundException($"虚拟文件系统找不到{kind} '{specifier}'。");
    }

    private ValueTask<string> ReadAsync(string path, bool importing, CancellationToken ct)
    {
        if (FileSystem != null) return FileSystem.ReadAllTextAsync(path, ct);
        string kind = importing ? "模块" : "include";
        if (Resolver == null) throw new InvalidOperationException($"无法解析{kind} '{path}'：未配置 FileSystem 或 ModuleResolver。");
        return ValueTask.FromResult(Resolver(path) ?? throw new FileNotFoundException($"找不到 EraScript {kind} '{path}'。"));
    }

    internal async ValueTask LoadBundleAsync(EraBundle bundle, CancellationToken ct)
    {
        foreach (var entry in bundle.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var path = entry.VirtualPath;
            var values = await execution.RunAsync(entry.LuaCode, path, entry.SourceMap, ct, bundle);
            if (entry.IsFragmentLibrary && values.Length > 0) Register(path, values[0]);
            if (entry.FileKind != EraFileKind.Script || values.Length == 0 || values[0] is null) continue;

            Register(path, values[0]);
            // 保留包外脚本使用的旧别名。包内导入始终先解析完整路径。
            _aliases["./" + path] = path;
            _aliases["./" + Path.GetFileName(path)] = path;
        }
    }
}
