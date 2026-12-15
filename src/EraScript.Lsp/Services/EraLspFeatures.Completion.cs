using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services.Configuration;
using static EraScript.Lsp.Services.LspPresentation;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    public LspCompletionList GetCompletions(AnalyzedDocument doc, LspPosition pos) => GetCompletions(doc, pos, false);

    internal LspCompletionList GetCompletions(AnalyzedDocument doc, LspPosition pos, bool spaceTrigger)
    {
        string line = GetLine(doc.Lines, pos.Line);
        int col = Math.Clamp(pos.Character, 0, line.Length);
        string prefix = line[..col];
        if (spaceTrigger)
            return doc.FileKind == EraFileKind.Kojo ? _kojoCompletions.AfterSpace(doc, pos, prefix) : new(false, []);

        // A. 字符串路径补全：import ... from "./|" 或 includes("./|")
        if (TryGetPathCompletionContext(prefix, out string partialPath))
        {
            return new LspCompletionList(false, CompleteRelativePaths(doc, partialPath));
        }

        // B. import { | } from "./models.ers" 或 "../lua/plain_utils.lua" 导出符号补全
        if (TryGetImportSymbolsContext(line, col, out string? importModulePath) && importModulePath is not null)
        {
            return new LspCompletionList(false, CompleteImportSymbols(doc, importModulePath));
        }

        if (doc.FileKind == EraFileKind.Kojo) return _kojoCompletions.Complete(doc, pos, prefix);
        if (doc.FileKind == EraFileKind.Config && !TryExtractMemberAccessReceiver(prefix, out _))
        {
            var scope = ConfigScope.At(doc, pos.Line);
            var arguments = _configArguments.Complete(doc, scope.Kind, prefix);
            if (arguments is not null) return new(false, arguments);

            var config = new ConfigSymbols(doc.Catalog, scope);
            bool manifest = Path.GetFileName(doc.FilePath).Equals("mod.erc", StringComparison.OrdinalIgnoreCase);
            return config.Complete(prefix, manifest);
        }

        return _scriptCompletions.Complete(doc, pos, prefix);
    }

    private List<LspCompletionItem> CompleteRelativePaths(AnalyzedDocument doc, string partialPath)
    {
        string prefix = partialPath[..(partialPath.LastIndexOf('/') + 1)];
        var items = new List<LspCompletionItem>();
        foreach (string entry in _workspace.ListImportDirectory(doc, prefix))
        {
            if (entry.EndsWith('/'))
            {
                if (entry.StartsWith('.') || entry is "bin/" or "obj/" or "node_modules/") continue;
                items.Add(new(entry, LspCompletionItemKind.File, "目录"));
                continue;
            }

            string ext = Path.GetExtension(entry).ToLowerInvariant();
            if (ext is not (".ers" or ".erc" or ".erk" or ".lua")) continue;
            string label = ext == ".lua" ? "原生 Lua 模块 (.lua)" : $"EraScript 文件 ({ext})";
            items.Add(new(entry, LspCompletionItemKind.File, label));
        }
        return items;
    }

    private List<LspCompletionItem> CompleteImportSymbols(AnalyzedDocument doc, string modulePath)
    {
        var exports = _workspace.GetImportSymbols(doc, modulePath);
        if (exports is null) return [];

        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in exports.NamedTypes)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        foreach (var (k, v) in exports.Values)
        {
            if (seen.Add(k)) items.Add(new LspCompletionItem(k, TypeToCompletionKind(v), v.ToString()));
        }

        return items;
    }

    private static bool TryGetPathCompletionContext(string prefix, out string partialPath)
    {
        var m = Regex.Match(prefix, @"(?:\b(?:from|FROM|includes)\s*\(?\s*)""([^""]*)$");
        if (m.Success)
        {
            partialPath = m.Groups[1].Value;
            return true;
        }

        partialPath = "";
        return false;
    }

    private static bool TryGetImportSymbolsContext(string line, int col, out string? modulePath)
    {
        var m = Regex.Match(line, @"\b(?:import|@IMPORT)\s*\{([^}]*)\}\s*(?:from|FROM)\s*""([^""]+)""");
        if (m.Success)
        {
            int braceStart = m.Groups[1].Index;
            int braceEnd = braceStart + m.Groups[1].Length;
            if (col >= braceStart && col <= braceEnd)
            {
                modulePath = m.Groups[2].Value;
                return true;
            }
        }

        modulePath = null;
        return false;
    }
}
