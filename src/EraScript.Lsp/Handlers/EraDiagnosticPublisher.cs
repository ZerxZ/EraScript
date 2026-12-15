using EraScript.Lsp.Services;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;

namespace EraScript.Lsp.Handlers;

/// <summary>依赖文件也需要主动推送诊断。编辑操作携带的版本号只属于该次修改的文档。</summary>
internal sealed class EraDiagnosticPublisher(
    ILanguageServerFacade server,
    EraLspWorkspace workspace,
    EraLspFeatures features)
{
    public void Refresh(IEnumerable<string> paths, DocumentUri? edited = null, int? version = null)
    {
        foreach (string path in paths)
        {
            var uri = DocumentUri.FromFileSystemPath(path);
            var doc = workspace.AnalyzeDocument(uri.ToNormalizedUriString());
            server.TextDocument.PublishDiagnostics(new PublishDiagnosticsParams
            {
                Uri = uri,
                Version = uri.Equals(edited) ? version : null,
                Diagnostics = doc is null ? [] : new Container<Diagnostic>(features.GetDiagnostics(doc).Select(d => d.ToOmni())),
            });
        }
    }

    public void Clear(DocumentUri uri) =>
        server.TextDocument.PublishDiagnostics(new PublishDiagnosticsParams { Uri = uri, Diagnostics = [] });
}
