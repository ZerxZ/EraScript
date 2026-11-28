using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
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

    public EraCompileResult Compile(
        string source,
        string filePath = "<memory>.ers",
        bool useCache = true,
        IReadOnlyDictionary<string, object?>? comptimeDefines = null,
        EraEmitOptions? emitOptions = null,
        bool strictFileSeparation = false,
        IReadOnlyDictionary<string, EraModuleExports>? importedModules = null)
    {
        var opts = emitOptions ?? EraEmitOptions.Default;
        bool canCache = useCache &&
                        (comptimeDefines is null || comptimeDefines.Count == 0) &&
                        (importedModules is null || importedModules.Count == 0);
        string cacheKey = canCache ? ComputeCacheKey(filePath, source, opts, strictFileSeparation) : "";
        if (canCache && _cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var (ast, parseDiags) = EraParser.Parse(source, filePath, _catalog);
        if (ast is null || parseDiags.Count > 0)
        {
            var failed = new EraCompileResult(false, null, "", new EraSourceMap(filePath), parseDiags, []);
            return failed;
        }

        var checker = new EraTypeChecker(_catalog, comptimeDefines, strictFileSeparation, importedModules);
        var typeResult = checker.Check(ast);

        var (ptEntries, ptDiags) = ParaTranzExtractor.Extract(ast, typeResult, _catalog);
        var allDiags = new List<EraDiagnostic>(typeResult.Diagnostics.Count + ptDiags.Count);
        allDiags.AddRange(typeResult.Diagnostics);
        allDiags.AddRange(ptDiags);

        if (typeResult.HasErrors)
        {
            return new EraCompileResult(false, ast, "", new EraSourceMap(filePath), allDiags, ptEntries, typeResult);
        }

        var (luaCode, sourceMap) = LuaEmitter.Emit(ast, typeResult, opts);
        var ok = new EraCompileResult(true, ast, luaCode, sourceMap, allDiags, ptEntries, typeResult);

        if (canCache)
        {
            _cache[cacheKey] = ok;
        }

        return ok;
    }

    public void ClearCache() => _cache.Clear();

    private string ComputeCacheKey(string filePath, string source, EraEmitOptions opts, bool strictFileSeparation)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return $"{filePath}:v{_catalog.Version}:{opts.Target}:{opts.EmitLua54ConstAttributes}:{opts.EmitLuaAnnotations}:{opts.EmitSandboxGuard}:{strictFileSeparation}:{Convert.ToHexString(hash)}";
    }
}
