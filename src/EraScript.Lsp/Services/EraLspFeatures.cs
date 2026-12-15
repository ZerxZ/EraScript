using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services.Configuration;
using EraScript.Lsp.Services.Kojo;
using EraScript.Lsp.Services.Scripting;
using static EraScript.Lsp.Services.LspPresentation;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services;

/// <summary>编辑器查询入口。每次请求使用当前文档的目录与作用域。</summary>
public sealed partial class EraLspFeatures
{
    private readonly EraLspWorkspace _workspace;
    private readonly ScriptTypeResolver _types;
    private readonly ScriptSymbols _script;
    private readonly ScriptCompletions _scriptCompletions;
    private readonly KojoCompletions _kojoCompletions;
    private readonly ConfigArguments _configArguments;

    public EraLspFeatures(EraLspWorkspace workspace)
    {
        _workspace = workspace;
        var members = new ScriptMembers(workspace);
        _types = new ScriptTypeResolver(members);
        _script = new ScriptSymbols(workspace, _types, members);
        _scriptCompletions = new ScriptCompletions(workspace, _types, members);
        _kojoCompletions = new KojoCompletions(workspace, _scriptCompletions);
        _configArguments = new ConfigArguments(workspace);
    }

    public LspHover? GetHover(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        if (KojoTextSymbols.At(doc, pos) is { } text) return KojoTextSymbols.Hover(doc, text);
        var entities = _workspace.Entities;
        if (entities.At(doc.FilePath, pos) is { } key)
            return entities.OfKind(key.Kind).TryGetValue(key.Name, out var info) ? EntityHover(info) : null;
        if (TryGetStringLiteralAt(line, pos.Character, out string literal) && EntityHover(literal) is { } entity)
            return entity;

        if (!TryGetWordRangeAt(line, pos.Character, out string word, out int start, out int end)) return null;
        var range = new LspRange(new(pos.Line, start), new(pos.Line, end));
        string before = line[..start].TrimEnd();

        if (doc.FileKind == EraFileKind.Kojo || before.EndsWith('@'))
        {
            if (KojoSymbols.GetHover(doc, line, word, range) is { } kojo) return kojo;
        }

        if (before.EndsWith('.'))
        {
            if (_script.MemberHover(doc, before, word, range) is { } member) return member;
        }
        else if (doc.FileKind == EraFileKind.Config && before.Length == 0)
        {
            if (ConfigAt(doc, pos.Line).GetHover(word, range) is { } config) return config;
        }

        return _script.LocalHover(doc, word, range) ?? EntityHover(word) ?? ScriptSymbols.GlobalHover(doc, word, range);
    }

    private LspHover? EntityHover(string key)
    {
        if (!TryFindErcEntity(key, out var entity) || entity is null) return null;
        return EntityHover(entity);
    }

    private static LspHover EntityHover(ErcEntityInfo entity)
    {
        string markdown = $"```eraconfig\n{entity.Kind}(\"{entity.Key}\")\n```\n\n{FormatErcEntityDoc(entity)}";
        return new LspHover(new LspMarkupContent("markdown", markdown));
    }

    private static ConfigSymbols ConfigAt(AnalyzedDocument doc, int line) =>
        new(doc.Catalog, ConfigScope.At(doc, line));

    public LspSignatureHelp? GetSignatureHelp(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        string prefix = line[..Math.Clamp(pos.Character, 0, line.Length)];
        if (CallContext.Find(prefix) is not { } call)
            return doc.FileKind == EraFileKind.Kojo
                ? KojoSymbols.UnparenthesizedAction(doc.Catalog.KojoCatalog, prefix) : null;

        if (call.IsDirective)
            return KojoSymbols.Signature(doc.Catalog.KojoCatalog, call.Name)?.ToHelp(call.Argument, call.ArgumentName);

        if (doc.FileKind == EraFileKind.Config && ConfigAt(doc, pos.Line).Signature(call.Name) is { } config)
            return config.ToHelp(call.Argument);

        return _script.Signature(doc, pos.Line, call.Name)?.ToHelp(call.Argument, call.ArgumentName);
    }

    public IReadOnlyList<LspDiagnostic> GetDiagnostics(AnalyzedDocument doc)
    {
        var result = new List<LspDiagnostic>(doc.CompileResult.Diagnostics.Count);
        foreach (var d in doc.CompileResult.Diagnostics)
        {
            if (!string.IsNullOrEmpty(d.Span.FilePath) &&
                !d.Span.FilePath.StartsWith('<') &&
                !PathEquals(d.Span.FilePath, doc.FilePath))
            {
                continue;
            }

            int sev = d.Severity switch
            {
                DiagnosticSeverity.Error => LspDiagnosticSeverity.Error,
                DiagnosticSeverity.Warning => LspDiagnosticSeverity.Warning,
                _ => LspDiagnosticSeverity.Information,
            };

            result.Add(new LspDiagnostic(
                SpanToRange(d.Span, doc.Lines),
                sev,
                d.Code,
                "EraScript",
                d.Message));
        }

        return result;
    }
}
