using EraScript.Lsp.Services;
using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;

namespace EraScript.Lsp.Handlers;

internal sealed class EraTextDocumentSyncHandler(
    EraLspWorkspace workspace,
    EraDiagnosticPublisher diagnostics) : TextDocumentSyncHandlerBase
{
    public override TextDocumentAttributes GetTextDocumentAttributes(DocumentUri uri)
    {
        string path = uri.GetFileSystemPath();
        string lang = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".erc" => "eraconfig",
            ".erk" => "erakojo",
            _ => "erascript",
        };
        return new TextDocumentAttributes(uri, lang);
    }

    public override Task<Unit> Handle(DidOpenTextDocumentParams request, CancellationToken cancellationToken)
    {
        Change(request.TextDocument.Uri, request.TextDocument.Text, request.TextDocument.Version);
        return Unit.Task;
    }

    public override Task<Unit> Handle(DidChangeTextDocumentParams request, CancellationToken cancellationToken)
    {
        if (request.ContentChanges.LastOrDefault() is { } change)
            Change(request.TextDocument.Uri, change.Text, request.TextDocument.Version);
        return Unit.Task;
    }

    public override async Task<Unit> Handle(DidSaveTextDocumentParams request, CancellationToken cancellationToken)
    {
        if (request.Text is { } text)
            Change(request.TextDocument.Uri, text, null);
        else
            diagnostics.Refresh(await workspace.ApplyDiskChangesAsync(
                [request.TextDocument.Uri.ToNormalizedUriString()], cancellationToken).ConfigureAwait(false));
        return Unit.Value;
    }

    public override Task<Unit> Handle(DidCloseTextDocumentParams request, CancellationToken cancellationToken)
    {
        var uri = request.TextDocument.Uri;
        var affected = workspace.ApplyDocumentChange(uri.ToNormalizedUriString(), null);
        diagnostics.Clear(uri);
        diagnostics.Refresh(affected);
        return Unit.Task;
    }

    private void Change(DocumentUri uri, string text, int? version)
    {
        var affected = workspace.ApplyDocumentChange(uri.ToNormalizedUriString(), text);
        diagnostics.Refresh(affected, uri, version);
    }

    protected override TextDocumentSyncRegistrationOptions CreateRegistrationOptions(
        TextSynchronizationCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        Change = TextDocumentSyncKind.Full,
        Save = new SaveOptions { IncludeText = true },
    };
}
