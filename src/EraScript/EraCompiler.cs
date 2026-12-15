using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Compilation;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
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
    /// <summary>当前文件的 @TEXT 段。宿主在编译成功后即可读取，无需执行脚本。</summary>
    public IEnumerable<KojoTextDecl> KojoTexts => Ast?.Declarations.OfType<KojoTextDecl>() ?? [];
    public IReadOnlyList<string> KojoFileTags => Ast?.KojoFileTags ?? [];

    /// <summary>按当前玩家偏好读取整份文件的静态文案。翻译工具仍可读取完整的 KojoTexts。</summary>
    public IEnumerable<KojoTextDecl> GetVisibleKojoTexts(EraEventFilter filter) =>
        filter.Allows(KojoFileTags) ? KojoTexts : [];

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
        string? virtualFilePath = null,
        Func<string, string?>? fragmentResolver = null)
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
        if (ast is null)
            return new(false, null, "", new EraSourceMap(filePath), diagOpts.Filter(parseDiags), []);

        var analyzer = new FileAnalyzer(_catalog, diagOpts)
        {
            Defines = comptimeDefines,
            Imports = importedModules,
            FragmentResolver = fragmentResolver,
            FileSystem = fileSystem,
            VirtualFilePath = virtualFilePath,
            StrictFileSeparation = strictFileSeparation,
            EnforceWorkspaceBoundary = enforceWorkspaceBoundary,
        };
        var result = analyzer.AnalyzeSingle(ast, parseDiags).Emit(opts);
        // 片段签名来自外部源码，单文件哈希无法代表这条依赖。
        if (canCache && result.Success && !ast.Declarations.Any(d => d is ImportDecl { IsFragmentImport: true }))
            _cache[cacheKey] = result;
        return result;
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
