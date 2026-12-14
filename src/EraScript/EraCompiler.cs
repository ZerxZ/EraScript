using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript;

public sealed record EraCompileResult(
    bool Success,
    EraScriptFile? Ast,
    string LuaCode,
    EraSourceMap SourceMap,
    IReadOnlyList<EraDiagnostic> Diagnostics,
    IReadOnlyList<ParaTranzEntry> ParaTranzEntries,
    TypeCheckResult? TypeInfo = null)
{
    public EraFileKind FileKind => Ast?.FileKind ?? EraFileKindExtensions.FromFilePath(SourceMap.FilePath);
}

/// <summary>
/// EraScript 编译器总入口：串联 Lexer → Pidgin Parser → TypeChecker → Lua Emitter / ParaTranzExtractor，
/// 内置基于 SHA-256 的线程安全编译缓存。
/// </summary>
public sealed class EraCompiler
{
    private readonly HostTypeCatalog _catalog;
    private readonly ConcurrentDictionary<string, EraCompileResult> _cache = new(StringComparer.Ordinal);

    public EraCompiler(HostTypeCatalog? catalog = null)
    {
        _catalog = catalog ?? HostTypeCatalog.CreateDefault();
    }

    public HostTypeCatalog Catalog => _catalog;

    /// <summary>
    /// 编译器默认的提示/告警过滤配置（开发者可按需关闭 <c>ERA401</c> / <c>ERA214</c> / <c>ERA301</c> 等非阻塞提示）。
    /// </summary>
    public EraDiagnosticOptions DiagnosticOptions { get; set; } = new();

    public EraCompileResult Compile(
        string source,
        string filePath = "<memory>.ers",
        bool useCache = true,
        IReadOnlyDictionary<string, object?>? comptimeDefines = null,
        EraEmitOptions? emitOptions = null,
        bool strictFileSeparation = false,
        IReadOnlyDictionary<string, EraModuleExports>? importedModules = null,
        EraDiagnosticOptions? diagnosticOptions = null,
        IEraFileSystem? fileSystem = null,
        bool enforceWorkspaceBoundary = false,
        string? virtualFilePath = null)
    {
        var opts = emitOptions ?? EraEmitOptions.Default;
        var diagOpts = diagnosticOptions ?? DiagnosticOptions;
        bool canCache = useCache &&
                        fileSystem is null &&
                        !enforceWorkspaceBoundary &&
                        (comptimeDefines is null || comptimeDefines.Count == 0) &&
                        (importedModules is null || importedModules.Count == 0);
        string cacheKey = canCache ? ComputeCacheKey(filePath, source, opts, strictFileSeparation, diagOpts) : "";
        if (canCache && _cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var (ast, parseDiags) = EraParser.Parse(source, filePath, _catalog);
        bool hasParseErrors = parseDiags.Any(d => d.Severity == DiagnosticSeverity.Error);
        if (ast is null)
        {
            var failed = new EraCompileResult(false, null, "", new EraSourceMap(filePath), diagOpts.Filter(parseDiags), []);
            return failed;
        }

        var (mergedAst, partialDiags) = EraPartialMerger.MergeSingleFile(ast);
        ast = mergedAst;

        var checker = new EraTypeChecker(
            _catalog,
            comptimeDefines,
            strictFileSeparation,
            importedModules,
            strictRelativeImports: false,
            fileSystem: fileSystem,
            enforceWorkspaceBoundary: enforceWorkspaceBoundary,
            virtualFilePath: virtualFilePath);
        var typeResult = checker.Check(ast);

        if (hasParseErrors)
        {
            var combined = new List<EraDiagnostic>(parseDiags.Count + partialDiags.Count + typeResult.Diagnostics.Count);
            combined.AddRange(parseDiags);
            combined.AddRange(partialDiags);
            combined.AddRange(typeResult.Diagnostics);
            combined = diagOpts.Filter(combined);
            combined.Sort((a, b) =>
            {
                int cmp = a.Span.Line.CompareTo(b.Span.Line);
                return cmp != 0 ? cmp : a.Span.Column.CompareTo(b.Span.Column);
            });
            return new EraCompileResult(false, ast, "", new EraSourceMap(filePath), combined, [], typeResult);
        }

        var (ptEntries, ptDiags) = ParaTranzExtractor.Extract(ast, typeResult, _catalog);
        var allDiags = new List<EraDiagnostic>(parseDiags.Count + partialDiags.Count + typeResult.Diagnostics.Count + ptDiags.Count);
        allDiags.AddRange(parseDiags);
        allDiags.AddRange(partialDiags);
        allDiags.AddRange(typeResult.Diagnostics);
        allDiags.AddRange(ptDiags);
        var baseEntries = EraConfigInheritance.ResolveFile(ast, allDiags.Add);
        if (ast.FileKind == EraFileKind.Config)
            EraConfigValidation.ValidateFile(ast, Catalog.ConfigDesugarCatalog, [], baseEntries, allDiags.Add);
        allDiags = diagOpts.Filter(allDiags);

        if (allDiags.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new EraCompileResult(false, ast, "", new EraSourceMap(filePath), allDiags, ptEntries, typeResult);
        }

        var (luaCode, sourceMap) = LuaEmitter.Emit(ast, typeResult, opts, baseConfigEntries: baseEntries);
        var ok = new EraCompileResult(true, ast, luaCode, sourceMap, allDiags, ptEntries, typeResult);

        if (canCache)
        {
            _cache[cacheKey] = ok;
        }

        return ok;
    }

    public void ClearCache() => _cache.Clear();

    private string ComputeCacheKey(
        string filePath,
        string source,
        EraEmitOptions opts,
        bool strictFileSeparation,
        EraDiagnosticOptions diagOpts)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return $"{filePath}:v{_catalog.Version}:{opts.Target}:{opts.EmitLua54ConstAttributes}:{opts.EmitLuaAnnotations}:{opts.EmitSandboxGuard}:{opts.LocalSpillThreshold}:{strictFileSeparation}:{diagOpts.ComputeCacheKey()}:{Convert.ToHexString(hash)}";
    }
}
