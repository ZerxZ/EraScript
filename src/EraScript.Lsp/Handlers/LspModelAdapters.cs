using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using LspDiag = OmniSharp.Extensions.LanguageServer.Protocol.Models.Diagnostic;
using LspDiagSeverity = OmniSharp.Extensions.LanguageServer.Protocol.Models.DiagnosticSeverity;
using LspPos = OmniSharp.Extensions.LanguageServer.Protocol.Models.Position;
using LspRng = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace EraScript.Lsp.Handlers;

internal static class LspModelAdapters
{
    public static readonly TextDocumentSelector DocumentSelector = new(
        new TextDocumentFilter { Language = "erascript" },
        new TextDocumentFilter { Language = "eraconfig" },
        new TextDocumentFilter { Language = "erakojo" },
        new TextDocumentFilter { Pattern = "**/*.ers" },
        new TextDocumentFilter { Pattern = "**/*.erc" },
        new TextDocumentFilter { Pattern = "**/*.erk" });

    public static LspPosition ToDomain(this LspPos pos) => new(pos.Line, pos.Character);
    public static LspRange ToDomain(this LspRng range) => new(range.Start.ToDomain(), range.End.ToDomain());

    public static LspPos ToOmni(this LspPosition pos) => new(pos.Line, pos.Character);
    public static LspRng ToOmni(this LspRange range) => new(range.Start.ToOmni(), range.End.ToOmni());

    public static string ToNormalizedUriString(this DocumentUri uri)
    {
        string fsPath = uri.GetFileSystemPath();
        return !string.IsNullOrWhiteSpace(fsPath)
            ? EraLspWorkspace.FilePathToUri(fsPath)
            : uri.ToString();
    }

    public static LspDiag ToOmni(this LspDiagnostic d) => new()
    {
        Range = d.Range.ToOmni(),
        Severity = d.Severity switch
        {
            LspDiagnosticSeverity.Error => LspDiagSeverity.Error,
            LspDiagnosticSeverity.Warning => LspDiagSeverity.Warning,
            LspDiagnosticSeverity.Hint => LspDiagSeverity.Hint,
            _ => LspDiagSeverity.Information,
        },
        Code = d.Code is not null ? new DiagnosticCode(d.Code) : (DiagnosticCode?)null,
        Source = d.Source,
        Message = d.Message,
    };

    private static StringOrMarkupContent? ToDocumentation(LspMarkupContent? content) =>
        content is null ? null : new StringOrMarkupContent(new MarkupContent
        {
            Kind = content.Kind == "markdown" ? MarkupKind.Markdown : MarkupKind.PlainText,
            Value = content.Value,
        });

    public static CompletionItem ToOmni(this LspCompletionItem item) => new()
    {
        Label = item.Label,
        Kind = (CompletionItemKind)item.Kind,
        Detail = item.Detail,
        Documentation = ToDocumentation(item.Documentation),
        InsertText = item.InsertText,
        InsertTextFormat = item.InsertTextFormat is int fmt ? (InsertTextFormat)fmt : InsertTextFormat.PlainText,
        SortText = item.SortText,
        FilterText = item.FilterText,
        TextEdit = item.TextEdit is { } edit ? new TextEditOrInsertReplaceEdit(edit.ToOmni()) : null,
    };

    public static Hover ToOmni(this LspHover hover) => new()
    {
        Contents = new MarkedStringsOrMarkupContent(new MarkupContent
        {
            Kind = hover.Contents.Kind == "markdown" ? MarkupKind.Markdown : MarkupKind.PlainText,
            Value = hover.Contents.Value,
        }),
        Range = hover.Range?.ToOmni(),
    };

    public static Location ToOmni(this LspLocation loc) => new()
    {
        Uri = DocumentUri.From(loc.Uri),
        Range = loc.Range.ToOmni(),
    };

    public static TextEdit ToOmni(this LspTextEdit edit) => new()
    {
        Range = edit.Range.ToOmni(),
        NewText = edit.NewText,
    };

    public static WorkspaceEdit ToOmni(this LspWorkspaceEdit edit)
    {
        var changes = new Dictionary<DocumentUri, IEnumerable<TextEdit>>();
        foreach (var (uri, edits) in edit.Changes)
        {
            changes[DocumentUri.From(uri)] = edits.Select(ToOmni).ToArray();
        }

        return new WorkspaceEdit { Changes = changes };
    }

    public static SignatureHelp ToOmni(this LspSignatureHelp sig) => new()
    {
        ActiveSignature = sig.ActiveSignature,
        ActiveParameter = sig.ActiveParameter,
        Signatures = new Container<SignatureInformation>(sig.Signatures.Select(s => new SignatureInformation
        {
            Label = s.Label,
            Documentation = ToDocumentation(s.Documentation),
            Parameters = new Container<ParameterInformation>(s.Parameters.Select(p => new ParameterInformation
            {
                Label = new ParameterInformationLabel(p.Label),
                Documentation = ToDocumentation(p.Documentation),
            })),
        })),
    };

    public static DocumentSymbol ToOmni(this LspDocumentSymbol sym) => new()
    {
        Name = sym.Name,
        Detail = sym.Detail,
        Kind = (SymbolKind)sym.Kind,
        Range = sym.Range.ToOmni(),
        SelectionRange = sym.SelectionRange.ToOmni(),
        Children = sym.Children is { Count: > 0 }
            ? new Container<DocumentSymbol>(sym.Children.Select(ToOmni))
            : null,
    };

    public static InlayHint ToOmni(this LspInlayHint hint) => new()
    {
        Position = hint.Position.ToOmni(),
        Label = new StringOrInlayHintLabelParts(hint.Label),
        Kind = (InlayHintKind)hint.Kind,
        PaddingLeft = hint.PaddingLeft,
        PaddingRight = hint.PaddingRight,
    };
}
