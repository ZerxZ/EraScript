using EraScript.Lsp.Services;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

namespace EraScript.Lsp.Handlers;

internal sealed class EraCodeActionHandler(EraLspWorkspace workspace, EraLspFeatures features) : CodeActionHandlerBase
{
    public override Task<CommandOrCodeActionContainer?> Handle(CodeActionParams request, CancellationToken cancellationToken)
    {
        if (request.Context.Only is { } only && only.Any() && !only.Contains(CodeActionKind.QuickFix))
            return Task.FromResult<CommandOrCodeActionContainer?>(null);
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc == null) return Task.FromResult<CommandOrCodeActionContainer?>(null);

        var actions = features.GetCodeActions(doc, request.Range.ToDomain(), cancellationToken);
        var results = actions.Select(action => new CommandOrCodeAction(new CodeAction
        {
            Title = action.Title,
            Kind = CodeActionKind.QuickFix,
            Edit = action.Edit.ToOmni(),
        }));
        return Task.FromResult<CommandOrCodeActionContainer?>(new CommandOrCodeActionContainer(results));
    }

    public override Task<CodeAction> Handle(CodeAction request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    protected override CodeActionRegistrationOptions CreateRegistrationOptions(
        CodeActionCapability capability, ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        CodeActionKinds = new Container<CodeActionKind>(CodeActionKind.QuickFix),
        ResolveProvider = false,
    };
}
