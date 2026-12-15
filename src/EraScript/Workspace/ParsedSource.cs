using System.Diagnostics.CodeAnalysis;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Workspace;

internal sealed record ParsedSource(
    string Path, EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> ParseDiagnostics, string? BaseRelativePath = null)
{
    [MemberNotNullWhen(true, nameof(Ast))]
    public bool IsValid => Ast is not null && ParseDiagnostics.Count == 0;
    public EraFileKind Kind => Ast?.FileKind ?? EraFileKindExtensions.FromFilePath(Path);

    public static ParsedSource Parse(string path, string source, HostTypeCatalog catalog, string? baseRelativePath = null)
    {
        var (ast, diagnostics) = EraParser.Parse(source, path, catalog);
        return new(path, ast, diagnostics, baseRelativePath);
    }
}
