using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Localization;
using EraScript.Semantics;

namespace EraScript.Compilation;

/// <summary>按文件创建语义状态，调用方提供已解析的依赖和宿主目录。这里不负责读取项目或写入产物。</summary>
internal sealed class FileAnalyzer(HostTypeCatalog catalog, EraDiagnosticOptions diagnostics)
{
    public IReadOnlyDictionary<string, object?>? Defines { get; init; }
    public IReadOnlyDictionary<string, EraModuleExports>? Imports { get; init; }
    public Func<string, string?>? FragmentResolver { get; init; }
    public CatalogReads? Reads { get; init; }
    public IEraFileSystem? FileSystem { get; init; }
    public string? VirtualFilePath { get; init; }
    public bool StrictFileSeparation { get; init; }
    public bool StrictRelativeImports { get; init; }
    public bool EnforceWorkspaceBoundary { get; init; }

    public FileAnalysis AnalyzeSingle(EraScriptFile file, IReadOnlyList<EraDiagnostic> parseDiagnostics)
    {
        var (merged, mergeDiagnostics) = EraPartialMerger.MergeSingleFile(file);
        return Analyze(merged, [.. parseDiagnostics, .. mergeDiagnostics],
            recovered: FileAnalysis.BlocksEmission(parseDiagnostics, false));
    }

    public FileAnalysis Analyze(EraScriptFile file, IReadOnlyList<EraDiagnostic> initialDiagnostics,
        ResolvedConfig? config = null, bool recovered = false)
    {
        var checker = new EraTypeChecker(catalog, Defines, StrictFileSeparation, Imports,
            StrictRelativeImports, FileSystem, EnforceWorkspaceBoundary, VirtualFilePath) { Reads = Reads, FragmentResolver = FragmentResolver };
        var types = checker.Check(file);
        var reported = new List<EraDiagnostic>(initialDiagnostics);

        // 编辑器需要恢复出的类型。残缺的 AST 不能用于翻译提取或配置展开。
        if (recovered)
        {
            reported.AddRange(types.Diagnostics);
            var filtered = diagnostics.Filter(reported);
            filtered.Sort((a, b) => a.Span.Line != b.Span.Line
                ? a.Span.Line.CompareTo(b.Span.Line)
                : a.Span.Column.CompareTo(b.Span.Column));
            return new(file, types, filtered, [], new ResolvedConfig([], null));
        }

        var (entries, localizationDiagnostics) = ParaTranzExtractor.Extract(file, types, catalog);
        reported.AddRange(types.Diagnostics);
        reported.AddRange(localizationDiagnostics);
        if (config is null)
        {
            var inheritance = new EraConfigInheritance();
            config = new ResolvedConfig([], inheritance.ResolveFile(file, reported.Add), inheritance.BaseTags);
        }
        if (file.FileKind == EraFileKind.Config)
        {
            file = ConfigContentTags.Apply(file, config.Defaults, config.BaseTags);
            EraConfigValidation.ValidateFile(file, catalog.ConfigDesugarCatalog, config.Defaults, config.Bases, reported.Add);
        }

        return new(file, types, diagnostics.Filter(reported), entries, config);
    }
}
