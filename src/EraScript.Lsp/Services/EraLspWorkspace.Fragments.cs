using EraScript.Ast;
using EraScript.Lsp.Services.Modules;
using EraScript.Parsing;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    // 一次查找共用同一挂载表。先核对可访问的相对路径，再读缓冲区或源码。
    internal IEnumerable<(string File, string Relative)> FindFragmentLibraries(
        AnalyzedDocument doc, string name, bool preset, CancellationToken ct)
    {
        LspProjectFiles files;
        lock (_sync) files = ProjectFiles(doc.FilePath);
        string directory = Path.GetDirectoryName(doc.FilePath)!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string file in GetAllEraDocumentPaths())
        {
            ct.ThrowIfCancellationRequested();
            if (!file.EndsWith(".erk", StringComparison.OrdinalIgnoreCase) || file.Equals(doc.FilePath, comparison)) continue;
            string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative.IndexOfAny(['"', '\r', '\n']) >= 0) continue;
            if (!relative.StartsWith("../", StringComparison.Ordinal)) relative = "./" + relative;
            if (files.Resolve(files.Entry, relative) is not { } target || !file.Equals(target.Physical, comparison)) continue;

            lock (_sync)
            {
                if (!_cache.SyntaxTrees.TryGetValue(file, out var ast))
                {
                    if (files.Read(target) is not { } text || !text.Contains(name, StringComparison.Ordinal)) continue;
                    (ast, _) = EraParser.Parse(text, file, BuildCatalogForFile(file, text).Catalog);
                    if (ast == null) continue;
                    _cache.SyntaxTrees[file] = ast;
                }
                if (!ast.IsFragmentLibrary ||
                    !ast.Declarations.OfType<FunctionDecl>().Any(f => f.Name == name && (!preset || f.IsPreset))) continue;
            }
            yield return (file, relative);
        }
    }
}
