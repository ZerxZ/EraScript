using EraScript.Lsp.Services;
using MediatR;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Server.Capabilities;

namespace EraScript.Lsp.Handlers;

internal sealed class EraTextDocumentSyncHandler(
    ILanguageServerFacade server,
    EraLspWorkspace workspace,
    EraLspFeatures features) : TextDocumentSyncHandlerBase
{
    private readonly ILanguageServerFacade _server = server;
    private readonly EraLspWorkspace _workspace = workspace;
    private readonly EraLspFeatures _features = features;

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
        string uriStr = request.TextDocument.Uri.ToNormalizedUriString();
        _workspace.OpenDocument(uriStr, request.TextDocument.Text);
        PublishDiagnostics(request.TextDocument.Uri, uriStr, request.TextDocument.Version);
        return Unit.Task;
    }

    public override Task<Unit> Handle(DidChangeTextDocumentParams request, CancellationToken cancellationToken)
    {
        string uriStr = request.TextDocument.Uri.ToNormalizedUriString();
        string? latestText = null;
        foreach (var change in request.ContentChanges)
        {
            latestText = change.Text;
        }

        if (latestText is not null)
        {
            _workspace.UpdateDocument(uriStr, latestText);
            PublishDiagnostics(request.TextDocument.Uri, uriStr, request.TextDocument.Version);
        }

        return Unit.Task;
    }

    public override Task<Unit> Handle(DidSaveTextDocumentParams request, CancellationToken cancellationToken)
    {
        string uriStr = request.TextDocument.Uri.ToNormalizedUriString();
        if (request.Text is not null)
        {
            _workspace.UpdateDocument(uriStr, request.Text);
        }

        PublishDiagnostics(request.TextDocument.Uri, uriStr, null);
        return Unit.Task;
    }

    public override Task<Unit> Handle(DidCloseTextDocumentParams request, CancellationToken cancellationToken)
    {
        string uriStr = request.TextDocument.Uri.ToNormalizedUriString();
        _workspace.CloseDocument(uriStr);
        _server.TextDocument.PublishDiagnostics(new PublishDiagnosticsParams
        {
            Uri = request.TextDocument.Uri,
            Diagnostics = new Container<Diagnostic>(),
        });
        return Unit.Task;
    }

    protected override TextDocumentSyncRegistrationOptions CreateRegistrationOptions(
        TextSynchronizationCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        Change = TextDocumentSyncKind.Full,
        Save = new SaveOptions { IncludeText = true },
    };

    private void PublishDiagnostics(DocumentUri rawUri, string normalizedUri, int? version)
    {
        var doc = _workspace.AnalyzeDocument(normalizedUri);
        var diagnostics = doc is not null
            ? _features.GetDiagnostics(doc).Select(d => d.ToOmni())
            : [];

        _server.TextDocument.PublishDiagnostics(new PublishDiagnosticsParams
        {
            Uri = rawUri,
            Version = version,
            Diagnostics = new Container<Diagnostic>(diagnostics),
        });
    }
}
