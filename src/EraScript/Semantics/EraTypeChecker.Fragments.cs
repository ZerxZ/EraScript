using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    internal Func<string, string?>? FragmentResolver { get; init; }
    private readonly Dictionary<string, IReadOnlyList<EraParam>> _importedFragments = new(StringComparer.Ordinal);
    private readonly Dictionary<CallExpr, IReadOnlyList<EraCallArg>> _fragmentArguments = new(ReferenceEqualityComparer.Instance);

    // 工作台和 LSP 优先提供已经检查过的模块。直接执行源码时只解析纯片段库，不执行依赖。
    private EraModuleExports? LoadFragmentLibrary(ImportDecl import)
    {
        if (!import.IsFragmentImport) return null;
        string path = import.ModulePath;
        string? source;
        try
        {
            if (_fileSystem is null) source = FragmentResolver?.Invoke(path);
            else
            {
                string? resolved = _fileSystem.ResolveImportPath(path, _currentFilePath);
                source = resolved is null ? null : _fileSystem.ReadAllText(resolved);
                path = resolved ?? path;
            }
        }
        catch (EraSecurityException e)
        {
            Report(e.Code, DiagnosticSeverity.Error, e.Message, import.Span);
            return null;
        }
        if (source is null)
        {
            Report("ERA221", DiagnosticSeverity.Error, $"找不到导入模块 '{path}'。", import.Span);
            return null;
        }

        var (file, errors) = ErkKojoParser.Parse(source, path, _catalog);
        if (errors.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            _diagnostics.AddRange(errors);
            return null;
        }
        if (file is not { IsFragmentLibrary: true })
        {
            Report("ERA221", DiagnosticSeverity.Error, $"模块 '{path}' 只能包含 @FRAGMENT、@PRESET、@TEXT 和 @ALIAS。", import.Span);
            return null;
        }
        var result = new EraTypeChecker(_catalog).Check(file);
        _diagnostics.AddRange(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        return result.Exports;
    }
}
