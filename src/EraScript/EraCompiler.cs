using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
    public IReadOnlyList<string> FileTags => Ast?.FileTags ?? [];
    public IReadOnlyList<string> KojoFileTags => FileTags;
    public IReadOnlyList<string> EventTags => Ast?.EventTags ?? [];

    /// <summary>供直接从 AST 读取配置的宿主使用。按文件和配置块的标签共同筛选。</summary>
    public IEnumerable<ConfigDecl> GetVisibleConfigs(EraEventFilter filter) =>
        Ast?.Declarations.OfType<ConfigDecl>().Where(c => filter.Allows(c.EventTags)) ?? [];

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
    private readonly CompilationCache _cache = new();

    public EraCompiler(HostTypeCatalog? catalog = null)
    {
        _catalog = catalog ?? HostTypeCatalog.CreateDefault();
    }

    public HostTypeCatalog Catalog => _catalog;

    /// <summary>单文件编译缓存的条目上限，默认 256。缩小时立即淘汰最近最少使用的条目，设为 0 清空并停用。</summary>
    public int CacheCapacity
    {
        get => _cache.Capacity;
        set => _cache.Capacity = value;
    }

    /// <summary>当前编译器在内存中保留的成功结果数。</summary>
    public int CacheEntryCount => _cache.Count;

    /// <summary>单文件缓存的估算字节预算，默认 64 MiB。设为 0 清空并停用。单条超预算时跳过缓存。</summary>
    public long CacheByteCapacity
    {
        get => _cache.ByteCapacity;
        set => _cache.ByteCapacity = value;
    }

    /// <summary>按输入、输出和元数据规模计算的缓存权重，单位为字节。实际托管堆占用可能不同。</summary>
    public long EstimatedCacheBytes => _cache.EstimatedBytes;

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
        bool canCache = useCache && _cache.Enabled &&
                        fileSystem is null &&
                        !enforceWorkspaceBoundary &&
                        (comptimeDefines is null || comptimeDefines.Count == 0) &&
                        (importedModules is null || importedModules.Count == 0);
        var cacheKey = canCache ? ComputeCacheKey(filePath, source, opts, strictFileSeparation, diagOpts) : default;
        if (canCache && _cache.TryGet(cacheKey, out var cached))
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
            _cache.Store(cacheKey, result, source.Length);
        return result;
    }

    public void ClearCache() => _cache.Clear();

    private CompilationCacheKey ComputeCacheKey(
        string filePath,
        string source,
        EraEmitOptions opts,
        bool strictFileSeparation,
        EraDiagnosticOptions diagOpts)
    {
        // 缓存只在当前进程内使用。直接读取 UTF-16 码元，避免转码分配，也保留编辑中的孤立代理项。
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(source.AsSpan()), hash);
        return new(filePath, _catalog.Version, opts, strictFileSeparation, diagOpts.ComputeCacheKey(), Convert.ToHexString(hash));
    }
}
