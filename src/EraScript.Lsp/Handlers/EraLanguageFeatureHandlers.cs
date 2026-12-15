using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using MediatR;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Workspace;

namespace EraScript.Lsp.Handlers;

internal sealed class EraCompletionHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : CompletionHandlerBase
{
    public override Task<CompletionList> Handle(CompletionParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult(new CompletionList());

        var list = features.GetCompletions(doc, request.Position.ToDomain(), spaceTrigger: request.Context?.TriggerCharacter == " ");
        return Task.FromResult(new CompletionList(list.Items.Select(i => i.ToOmni()), list.IsIncomplete));
    }

    public override Task<CompletionItem> Handle(CompletionItem request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    protected override CompletionRegistrationOptions CreateRegistrationOptions(
        CompletionCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        ResolveProvider = false,
        TriggerCharacters = new Container<string>(".", "?", "@", "#", "(", ",", "\"", "/", ":", "{", "[", " "),
    };
}

internal sealed class EraHoverHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : HoverHandlerBase
{
    public override Task<Hover?> Handle(HoverParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<Hover?>(null);

        var hover = features.GetHover(doc, request.Position.ToDomain());
        return Task.FromResult(hover?.ToOmni());
    }

    protected override HoverRegistrationOptions CreateRegistrationOptions(
        HoverCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
    };
}

internal sealed class EraDefinitionHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : DefinitionHandlerBase
{
    public override Task<LocationOrLocationLinks?> Handle(DefinitionParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<LocationOrLocationLinks?>(null);

        var def = features.GetDefinition(doc, request.Position.ToDomain());
        if (def is null) return Task.FromResult<LocationOrLocationLinks?>(null);

        return Task.FromResult<LocationOrLocationLinks?>(new LocationOrLocationLinks(def.ToOmni()));
    }

    protected override DefinitionRegistrationOptions CreateRegistrationOptions(
        DefinitionCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
    };
}

internal sealed class EraReferencesHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : ReferencesHandlerBase
{
    public override Task<LocationContainer?> Handle(ReferenceParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<LocationContainer?>(null);

        bool includeDecl = request.Context?.IncludeDeclaration ?? true;
        var refs = features.GetReferences(doc, request.Position.ToDomain(), includeDecl).Select(r => r.ToOmni());
        return Task.FromResult<LocationContainer?>(new LocationContainer(refs));
    }

    protected override ReferenceRegistrationOptions CreateRegistrationOptions(
        ReferenceCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
    };
}

internal sealed class EraRenameHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : RenameHandlerBase
{
    public override Task<WorkspaceEdit?> Handle(RenameParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<WorkspaceEdit?>(null);

        var edit = features.RenameSymbol(doc, request.Position.ToDomain(), request.NewName);
        return Task.FromResult(edit?.ToOmni());
    }

    protected override RenameRegistrationOptions CreateRegistrationOptions(
        RenameCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        PrepareProvider = false,
    };
}

internal sealed class EraDocumentFormattingHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : DocumentFormattingHandlerBase
{
    public override Task<TextEditContainer?> Handle(DocumentFormattingParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<TextEditContainer?>(null);

        int tabSize = request.Options.TabSize > 0 ? request.Options.TabSize : 4;
        var edits = features.FormatDocument(doc, tabSize).Select(e => e.ToOmni());
        return Task.FromResult<TextEditContainer?>(new TextEditContainer(edits));
    }

    protected override DocumentFormattingRegistrationOptions CreateRegistrationOptions(
        DocumentFormattingCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
    };
}

internal sealed class EraSignatureHelpHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : SignatureHelpHandlerBase
{
    public override Task<SignatureHelp?> Handle(SignatureHelpParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<SignatureHelp?>(null);

        var sig = features.GetSignatureHelp(doc, request.Position.ToDomain());
        return Task.FromResult(sig?.ToOmni());
    }

    protected override SignatureHelpRegistrationOptions CreateRegistrationOptions(
        SignatureHelpCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        TriggerCharacters = new Container<string>("(", ","),
        RetriggerCharacters = new Container<string>(","),
    };
}

internal sealed class EraDocumentSymbolHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : DocumentSymbolHandlerBase
{
    public override Task<SymbolInformationOrDocumentSymbolContainer?> Handle(
        DocumentSymbolParams request,
        CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<SymbolInformationOrDocumentSymbolContainer?>(null);

        var syms = features.GetDocumentSymbols(doc)
            .Select(s => new SymbolInformationOrDocumentSymbol(s.ToOmni()));
        return Task.FromResult<SymbolInformationOrDocumentSymbolContainer?>(
            new SymbolInformationOrDocumentSymbolContainer(syms));
    }

    protected override DocumentSymbolRegistrationOptions CreateRegistrationOptions(
        DocumentSymbolCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
    };
}

internal sealed class EraInlayHintHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : InlayHintsHandlerBase
{
    public override Task<InlayHintContainer?> Handle(InlayHintParams request, CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(request.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.FromResult<InlayHintContainer?>(null);

        var hints = features.GetInlayHints(doc, request.Range?.ToDomain()).Select(h => h.ToOmni());
        return Task.FromResult<InlayHintContainer?>(new InlayHintContainer(hints));
    }

    public override Task<InlayHint> Handle(InlayHint request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    protected override InlayHintRegistrationOptions CreateRegistrationOptions(
        InlayHintClientCapabilities capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        ResolveProvider = false,
    };
}

internal sealed class EraSemanticTokensHandler(
    EraLspWorkspace workspace,
    EraLspFeatures features) : SemanticTokensHandlerBase
{
    private static readonly SemanticTokensLegend Legend = new()
    {
        TokenTypes = new Container<SemanticTokenType>(LspSemanticTokenLegend.TokenTypes.Select(t => new SemanticTokenType(t))),
        TokenModifiers = new Container<SemanticTokenModifier>(LspSemanticTokenLegend.TokenModifiers.Select(m => new SemanticTokenModifier(m))),
    };

    protected override Task<SemanticTokensDocument> GetSemanticTokensDocument(
        ITextDocumentIdentifierParams @params,
        CancellationToken cancellationToken) =>
        Task.FromResult(new SemanticTokensDocument(Legend));

    protected override Task Tokenize(
        SemanticTokensBuilder builder,
        ITextDocumentIdentifierParams identifier,
        CancellationToken cancellationToken)
    {
        var doc = workspace.AnalyzeDocument(identifier.TextDocument.Uri.ToNormalizedUriString());
        if (doc is null) return Task.CompletedTask;

        var raw = features.GetSemanticTokens(doc).Data;
        int line = 0;
        int col = 0;
        for (int i = 0; i + 4 < raw.Length; i += 5)
        {
            int dLine = raw[i];
            int dCol = raw[i + 1];
            int len = raw[i + 2];
            int typeIdx = raw[i + 3];
            int modsMask = raw[i + 4];

            line += dLine;
            col = dLine == 0 ? col + dCol : dCol;

            var tokenType = typeIdx >= 0 && typeIdx < LspSemanticTokenLegend.TokenTypes.Length
                ? new SemanticTokenType(LspSemanticTokenLegend.TokenTypes[typeIdx])
                : SemanticTokenType.Variable;

            var mods = new List<SemanticTokenModifier>();
            for (int bit = 0; bit < LspSemanticTokenLegend.TokenModifiers.Length; bit++)
            {
                if ((modsMask & (1 << bit)) != 0)
                {
                    mods.Add(new SemanticTokenModifier(LspSemanticTokenLegend.TokenModifiers[bit]));
                }
            }

            builder.Push(line, col, len, tokenType, mods.ToArray());
        }

        return Task.CompletedTask;
    }

    protected override SemanticTokensRegistrationOptions CreateRegistrationOptions(
        SemanticTokensCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = LspModelAdapters.DocumentSelector,
        Legend = Legend,
        Full = new SemanticTokensCapabilityRequestFull { Delta = false },
        Range = false,
    };
}

internal sealed class EraDidChangeConfigurationHandler(EraLspWorkspace workspace, EraDiagnosticPublisher diagnostics) : DidChangeConfigurationHandlerBase
{
    public override Task<Unit> Handle(DidChangeConfigurationParams request, CancellationToken cancellationToken)
    {
        if (request.Settings is JObject root)
        {
            var section = root["erascript"] as JObject ?? root;
            ApplySettingsFromJObject(workspace, section);
            diagnostics.Refresh(workspace.OpenEraFiles());
        }

        return Unit.Task;
    }

    internal static void ApplySettingsFromJObject(EraLspWorkspace workspace, JObject obj)
    {
        if (obj["inlayHints"] is JObject ih && ih["enable"]?.Type == JTokenType.Boolean)
        {
            workspace.EnableInlayHints = ih["enable"]!.Value<bool>();
        }

        if (obj["diagnostics"] is JObject dg && dg["enableInfoHints"]?.Type == JTokenType.Boolean)
        {
            workspace.EnableInfoHints = dg["enableInfoHints"]!.Value<bool>();
        }

        if (obj["actorConfigKinds"] is JArray kinds)
            workspace.SetActorConfigKinds(kinds.Where(k => k.Type == JTokenType.String).Select(k => k.ToString()));

        if (obj["externalModules"] is JObject extObj)
        {
            var mounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in extObj.Properties())
            {
                if (prop.Value.Type == JTokenType.String)
                {
                    string val = prop.Value.Value<string>() ?? "";
                    if (!string.IsNullOrWhiteSpace(val)) mounts[prop.Name] = val;
                }
            }

            workspace.SetExternalModules(mounts);
        }
    }
}

internal sealed class EraDidChangeWorkspaceFoldersHandler(EraLspWorkspace workspace, EraDiagnosticPublisher diagnostics) : DidChangeWorkspaceFoldersHandlerBase
{
    public override Task<Unit> Handle(DidChangeWorkspaceFoldersParams request, CancellationToken cancellationToken)
    {
        var current = new List<string>(workspace.GetWorkspaceRoots());
        foreach (var rem in request.Event.Removed)
        {
            string path = EraLspWorkspace.UriToFilePath(rem.Uri.ToNormalizedUriString());
            current.RemoveAll(c => string.Equals(c, path, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var add in request.Event.Added)
        {
            current.Add(add.Uri.ToNormalizedUriString());
        }

        workspace.SetWorkspaceRoots(current);
        diagnostics.Refresh(workspace.OpenEraFiles());
        return Unit.Task;
    }

    protected override DidChangeWorkspaceFolderRegistrationOptions CreateRegistrationOptions(
        ClientCapabilities clientCapabilities) => new();
}

internal sealed class EraDidChangeWatchedFilesHandler(EraLspWorkspace workspace, EraDiagnosticPublisher diagnostics) : DidChangeWatchedFilesHandlerBase
{
    public override Task<Unit> Handle(DidChangeWatchedFilesParams request, CancellationToken cancellationToken)
    {
        var uris = request.Changes.Select(change => change.Uri.ToNormalizedUriString());
        diagnostics.Refresh(workspace.ApplyDiskChanges(uris));
        return Unit.Task;
    }

    protected override DidChangeWatchedFilesRegistrationOptions CreateRegistrationOptions(
        DidChangeWatchedFilesCapability capability,
        ClientCapabilities clientCapabilities) => new()
    {
        Watchers = new Container<OmniSharp.Extensions.LanguageServer.Protocol.Models.FileSystemWatcher>(
            new OmniSharp.Extensions.LanguageServer.Protocol.Models.FileSystemWatcher
            {
                GlobPattern = new GlobPattern("**/{*.ers,*.erc,*.erk,*.lua,*.luarc.json,mod.json,stage-resources.json,erascript.schema.json}"),
                Kind = WatchKind.Create | WatchKind.Change | WatchKind.Delete,
            }),
    };
}
