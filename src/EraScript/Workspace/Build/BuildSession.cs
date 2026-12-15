using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Compilation;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Semantics;
using EraScript.Workspace.Configuration;

namespace EraScript.Workspace.Build;

/// <summary>队列和订阅由宿主持有。导出、默认值、生成器执行状态和产物只在本次运行中有效。</summary>
internal sealed class BuildSession(EraWorkspace workspace, bool writeFiles, CancellationToken ct)
{
    private string Name => workspace.Name;
    private EraWorkspaceOptions Options => workspace.Options;
    private HostTypeCatalog Catalog => workspace.Compiler.Catalog;

    private readonly WorkspaceOutput _output = new(workspace.Options, writeFiles);
    private readonly ConfigIndex _configs = new(workspace.Compiler.Catalog, workspace.Options.AutoIncludeConfigDefaults);
    private readonly WorkspaceModules _modules = new(workspace.Compiler, workspace.Options);
    private readonly List<EraWorkspaceUnit> _units = [];
    private readonly List<EraWorkspaceMessage> _messages = [];
    private readonly List<EraDiagnostic> _diagnostics = [];
    private readonly List<ParaTranzEntry> _entries = [];
    private readonly List<EraScriptFile> _parsed = [];
    private readonly List<EraGeneratedSource> _generated = [];
    private bool _generatedOnce;
    private bool ShouldGenerate => !_generatedOnce && workspace.Generators.Count > 0;

    public async ValueTask<EraWorkspaceBuildResult> RunAsync()
    {
        await PublishAsync(new(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "Compile"));
        EraFileKind? phase = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // 纯配置或口上项目也允许生成脚本，生成时机在进入口上层之前。
            if (ShouldGenerate && !workspace.Inputs.HasConfigsOrScripts)
            {
                await GenerateAsync(_parsed);
                foreach (var source in _generated) workspace.AddBuildString(source.VirtualPath, source.Source);
            }

            var inputs = workspace.Inputs.TakeNextLayer();
            if (inputs.Count == 0) break;
            if (phase != inputs[0].FileKind)
            {
                phase = inputs[0].FileKind;
                await PublishAsync(new(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: phase.ToString(), FileKind: phase));
            }

            var batch = await PrepareBatchAsync(inputs);
            var configs = _configs.Prepare(batch.Ordered, batch.Diagnostics);
            foreach (var file in batch.Ordered)
            {
                ct.ThrowIfCancellationRequested();
                await CompileAsync(file, batch, configs.GetValueOrDefault(file.Path));
            }
        }

        await _output.WriteProjectAsync(Name, Catalog, _entries, ct);
        bool success = !FileAnalysis.BlocksEmission(_diagnostics, Options.TreatWarningsAsErrors);
        await PublishAsync(new(EraWorkspaceMessageKind.Complete, Name, Phase: success ? "Succeeded" : "Failed"));
        return new(Name, success, _units, _diagnostics, _entries, _messages,
            _output.LocalizationPaths, _output.MetaPath, _output.LuaRcPath, _generated);
    }

    private async ValueTask<SourceBatch> PrepareBatchAsync(IReadOnlyList<BuildInput> inputs)
    {
        var files = new List<ParsedSource>(inputs.Count);
        foreach (var input in inputs) files.Add(await ParseAsync(input));

        // 生成的脚本必须和手写脚本一起合并分部声明。其他文件交回各自的层。
        if (inputs[0].FileKind == EraFileKind.Script && ShouldGenerate)
        {
            await GenerateAsync([.. _parsed, .. files.Where(f => f.IsValid).Select(f => f.Ast!)]);
            foreach (var source in _generated)
            {
                var script = workspace.Inputs.AcceptGenerated(source);
                if (script is not null) files.Add(await ParseAsync(script));
            }
        }

        if (ShouldGenerate) _parsed.AddRange(files.Where(f => f.IsValid).Select(f => f.Ast!));
        return SourceBatch.Prepare(files, _modules.Paths.Concat(_configs.KnownPaths), Options.AutoIncludeConfigDefaults);
    }

    private async ValueTask<ParsedSource> ParseAsync(BuildInput input)
    {
        ct.ThrowIfCancellationRequested();
        await PublishAsync(new(EraWorkspaceMessageKind.FileAdded, Name, FilePath: input.VirtualPath, FileKind: input.FileKind));
        return ParsedSource.Parse(input.VirtualPath, input.Source, Catalog, input.BaseRelativePath);
    }

    private async ValueTask GenerateAsync(IReadOnlyList<EraScriptFile> files)
    {
        _generatedOnce = true;
        await PublishAsync(new(EraWorkspaceMessageKind.PhaseChanged, Name, Phase: "SourceGenerate"));
        var context = new EraGeneratorContext(Name, Options.ComptimeDefines, files);
        foreach (var generator in workspace.Generators)
        {
            ct.ThrowIfCancellationRequested();
            context.SetCurrentGenerator(generator.Name);
            await generator.ExecuteAsync(context, ct);
        }

        foreach (var diagnostic in Options.Diagnostics.Filter(context.Diagnostics))
            await ReportAsync(diagnostic, diagnostic.Span.FilePath, null);
        foreach (var source in context.GeneratedSources)
        {
            _generated.Add(source);
            await _output.WriteGeneratedAsync(source, ct);
            await PublishAsync(new(EraWorkspaceMessageKind.SourceGenerated, Name, FilePath: source.VirtualPath,
                Phase: source.GeneratorName, FileKind: source.FileKind));
        }
    }

    private async ValueTask CompileAsync(ParsedSource file, SourceBatch batch, ResolvedConfig? config)
    {
        if (!file.IsValid)
        {
            var failed = new EraCompileResult(false, null, "", new EraSourceMap(file.Path), file.ParseDiagnostics, []);
            _units.Add(new(file.Path, failed));
            foreach (var diagnostic in file.ParseDiagnostics) await ReportAsync(diagnostic, file.Path, file.Kind);
            return;
        }

        await PublishAsync(new(EraWorkspaceMessageKind.FileParsed, Name, FilePath: file.Path, Ast: file.Ast, FileKind: file.Kind));
        var analysis = Analyze(file.Ast, file.BaseRelativePath ?? file.Path, batch, config);
        foreach (var diagnostic in analysis.Diagnostics) await ReportAsync(diagnostic, file.Path, file.Kind);
        await PublishAsync(new(EraWorkspaceMessageKind.TypeChecked, Name, FilePath: file.Path, Ast: file.Ast, FileKind: file.Kind));
        if (analysis.Entries.Count > 0)
        {
            _entries.AddRange(analysis.Entries);
            await PublishAsync(new(EraWorkspaceMessageKind.ParaTranzExtracted, Name, FilePath: file.Path,
                ParaTranzEntries: analysis.Entries, FileKind: file.Kind));
        }

        // 即使告警阻止发射，依赖方仍需要类型信息。
        _modules.Register(file.Path, analysis.Types.Exports);
        var result = analysis.Emit(EraEmitOptions.ForTarget(Options.TargetLua, Options.EmitLuaAnnotations), Options.TreatWarningsAsErrors);
        string? path = result.Success ? await _output.WriteLuaAsync(file, result.LuaCode, ct) : null;
        _units.Add(new(file.Path, result, path));
        if (result.Success)
            await PublishAsync(new(EraWorkspaceMessageKind.CodeEmitted, Name, FilePath: file.Path, Ast: file.Ast,
                LuaCode: result.LuaCode, SourceMap: result.SourceMap, FileKind: file.Kind));
    }

    private FileAnalysis Analyze(EraScriptFile file, string boundaryPath, SourceBatch batch, ResolvedConfig? config)
    {
        var fileSystem = workspace.GetEffectiveFileSystem();
        var analyzer = new FileAnalyzer(Catalog, Options.Diagnostics)
        {
            Defines = Options.ComptimeDefines,
            Imports = _modules.Bind(file, batch.References, boundaryPath, fileSystem),
            FileSystem = fileSystem,
            VirtualFilePath = boundaryPath,
            StrictFileSeparation = Options.StrictFileSeparation,
            StrictRelativeImports = true,
            EnforceWorkspaceBoundary = Options.EnforceWorkspaceImportBoundary,
        };
        return analyzer.Analyze(file, batch.Diagnostics.For(file.FilePath), config);
    }

    private async ValueTask ReportAsync(EraDiagnostic diagnostic, string path, EraFileKind? kind)
    {
        _diagnostics.Add(diagnostic);
        await PublishAsync(new(EraWorkspaceMessageKind.Diagnostic, Name, FilePath: path, Diagnostic: diagnostic, FileKind: kind));
    }

    private async ValueTask PublishAsync(EraWorkspaceMessage message)
    {
        _messages.Add(message);
        await workspace.NotifyAsync(message, ct);
    }
}
