using EraScript.Ast;
using EraScript.Lsp.Protocol;

namespace EraScript.Lsp.Services.Kojo;

/// <summary>段名绑定到声明文件。只有显式导入了同一片段的文件才参与跨文件编辑。</summary>
internal sealed class KojoSectionSymbols(EraLspWorkspace workspace)
{
    internal sealed record Binding(string Path, EraScriptFile File, KojoSectionSite Declaration)
    {
        internal LspLocation Location => new(EraLspWorkspace.FilePathToUri(Path), Range(Declaration));
    }

    internal static LspRange Range(KojoSectionSite site)
    {
        int line = site.Span.Line - 1, column = site.Span.Column - 1;
        return new(new(line, column), new(line, column + site.Name.Length));
    }

    internal static KojoSectionSite? At(AnalyzedDocument doc, LspPosition pos) =>
        doc.CompileResult.Ast?.KojoSections.FirstOrDefault(site => site.Span.Line == pos.Line + 1 &&
            pos.Character >= site.Span.Column - 1 && pos.Character < site.Span.Column + site.Name.Length);

    internal static IEnumerable<(FunctionDecl Function, string? Module)> Targets(
        AnalyzedDocument doc, EraScriptFile ast, FunctionDecl? caller)
    {
        bool Eligible(FunctionDecl function) =>
            caller?.IsPreset != true || function.IsPreset && function.Name != caller.Name;
        foreach (var function in ast.Declarations.OfType<FunctionDecl>())
            if (Eligible(function)) yield return (function, null);
        foreach (var site in ast.KojoSections)
        {
            if (site.ModulePath is not { } path ||
                doc.ImportedModules.GetValueOrDefault(path)?.FunctionDecls.GetValueOrDefault(site.Name) is not { } function)
                continue;
            if (Eligible(function)) yield return (function, path);
        }
    }

    internal Binding? Resolve(AnalyzedDocument doc, KojoSectionSite site)
    {
        if (doc.CompileResult.Ast is not { } ast) return null;
        var binding = ast.KojoSections.FirstOrDefault(s => s.Name == site.Name && (s.Declaration || s.ModulePath != null));
        if (binding is { Declaration: true }) return new(doc.FilePath, ast, binding);
        if (binding?.ModulePath is not { } module || !doc.ResolvedImportPaths.TryGetValue(module, out var path) ||
            workspace.GetParsedAst(path) is not { IsFragmentLibrary: true } library) return null;
        var exported = library.KojoSections.FirstOrDefault(s => s.Name == site.Name && s.Declaration);
        return exported == null ? null : new(path, library, exported);
    }

    internal LspHover? Hover(AnalyzedDocument doc, LspPosition pos)
    {
        if (At(doc, pos) is not { } site || Resolve(doc, site) is not { } binding ||
            workspace.GetDocumentText(binding.Path) is not { } text) return null;
        var lines = EraLspWorkspace.SplitLines(text);
        int line = binding.Declaration.Span.Line - 1;
        if ((uint)line >= (uint)lines.Length) return null;
        string header = lines[line].Trim();
        return new(new("plaintext", $"{header}\n{Path.GetFileName(binding.Path)} · 第 {line + 1} 行"), Range(site));
    }

    internal IReadOnlyList<LspLocation> References(Binding binding, bool includeDeclaration, CancellationToken cancellationToken)
    {
        var result = new List<LspLocation>();
        foreach (var (path, file) in BoundFiles(binding, cancellationToken))
        {
            string uri = EraLspWorkspace.FilePathToUri(path);
            foreach (var site in file.KojoSections)
                if (site.Name == binding.Declaration.Name && (includeDeclaration || !site.Declaration))
                    result.Add(new(uri, Range(site)));
        }
        return result;
    }

    internal bool CanRename(Binding binding, string replacement, CancellationToken cancellationToken)
    {
        if (replacement.StartsWith("__", StringComparison.Ordinal) ||
            !workspace.GetWorkspaceRoots().Any(root => WithinRoot(root, binding.Path))) return false;
        foreach (var (_, file) in BoundFiles(binding, cancellationToken))
        {
            if (file.KojoLocals.Any(v => v.Name == replacement) ||
                file.Declarations.OfType<FunctionDecl>().Any(f => f.Name == replacement || f.Parameters.Any(p => p.Name == replacement)) ||
                file.Declarations.OfType<ImportDecl>().Any(d => d.Names.Contains(replacement))) return false;
        }
        return true;
    }

    private static bool WithinRoot(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private IEnumerable<(string Path, EraScriptFile File)> BoundFiles(Binding binding, CancellationToken cancellationToken)
    {
        yield return (binding.Path, binding.File);
        if (!binding.File.IsFragmentLibrary) yield break;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string path in workspace.ReferenceCandidates(binding.Declaration.Name, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!path.EndsWith(".erk", StringComparison.OrdinalIgnoreCase) || path.Equals(binding.Path, comparison) ||
                workspace.GetParsedAst(path) is not { } file) continue;
            if (file.KojoSections.Any(s => s.Name == binding.Declaration.Name && s.ModulePath is { } module &&
                binding.Path.Equals(workspace.ResolvePath(path, module), comparison)))
                yield return (path, file);
        }
    }
}
