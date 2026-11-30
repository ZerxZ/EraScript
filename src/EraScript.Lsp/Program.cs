using EraScript.Lsp;
using EraScript.Lsp.Grammars;

int genIdx = Array.FindIndex(args, a => a.Equals("--generate-grammars", StringComparison.OrdinalIgnoreCase));
if (genIdx >= 0)
{
    int fmtIdx = Array.FindIndex(args, a => a.Equals("--format", StringComparison.OrdinalIgnoreCase));
    string format = fmtIdx >= 0 && fmtIdx + 1 < args.Length ? args[fmtIdx + 1].ToLowerInvariant() : "auto";
    string? customOut = genIdx + 1 < args.Length && !args[genIdx + 1].StartsWith("--", StringComparison.Ordinal)
        ? args[genIdx + 1]
        : null;

    var written = new List<string>();
    if (customOut is not null && format is "auto" or "textmate")
    {
        written.AddRange(EraTextMateGenerator.WriteAllToDirectory(customOut));
    }
    else if (customOut is not null && format == "codemirror")
    {
        written.AddRange(EraCodeMirrorGenerator.WriteAllToDirectory(customOut));
    }
    else if (customOut is not null && format is "hljs" or "highlightjs")
    {
        written.AddRange(EraHighlightJsGenerator.WriteAllToDirectory(customOut));
    }
    else
    {
        // 默认一键生成全部三端：TextMate + CodeMirror 6 + highlight.js
        string repoRoot = customOut ?? Directory.GetCurrentDirectory();
        if (format is "auto" or "all" or "textmate")
        {
            written.AddRange(EraTextMateGenerator.WriteAllToDirectory(Path.Combine(repoRoot, "tooling", "vscode-erascript", "syntaxes")));
        }

        if (format is "auto" or "all" or "codemirror")
        {
            written.AddRange(EraCodeMirrorGenerator.WriteAllToDirectory(Path.Combine(repoRoot, "tooling", "grammars", "codemirror")));
        }

        if (format is "auto" or "all" or "hljs" or "highlightjs")
        {
            written.AddRange(EraHighlightJsGenerator.WriteAllToDirectory(Path.Combine(repoRoot, "tooling", "grammars", "highlightjs")));
        }
    }

    foreach (string path in written)
    {
        Console.WriteLine($"Generated: {Path.GetFullPath(path)}");
    }

    return;
}

bool verbose = args.Contains("--verbose", StringComparer.OrdinalIgnoreCase) ||
               string.Equals(Environment.GetEnvironmentVariable("ERASCRIPT_LSP_LOG"), "1", StringComparison.Ordinal);

await EraLspServer.RunStdioAsync(verbose);
