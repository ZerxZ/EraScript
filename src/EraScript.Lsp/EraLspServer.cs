using EraScript.Lsp.Handlers;
using EraScript.Lsp.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Server;

namespace EraScript.Lsp;

/// <summary>
/// 基于 <c>OmniSharp.Extensions.LanguageServer</c> 的 EraScript LSP 3.17 服务器入口工厂。
/// </summary>
public static class EraLspServer
{
    public static Task<LanguageServer> StartAsync(
        Stream input,
        Stream output,
        bool verbose = false,
        EraLspWorkspace? workspace = null,
        CancellationToken cancellationToken = default)
    {
        var ws = workspace ?? new EraLspWorkspace();
        var features = new EraLspFeatures(ws);

        return LanguageServer.From(options =>
        {
            options
                .WithInput(input)
                .WithOutput(output)
                .WithServerInfo(new ServerInfo
                {
                    Name = "EraScript.Lsp",
                    Version = "0.4.0",
                })
                .ConfigureLogging(builder =>
                {
                    builder.SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Warning);
                })
                .WithServices(services =>
                {
                    services.AddSingleton(ws);
                    services.AddSingleton(features);
                    services.AddSingleton<EraDiagnosticPublisher>();
                })
                .WithHandler<EraTextDocumentSyncHandler>()
                .WithHandler<EraCompletionHandler>()
                .WithHandler<EraHoverHandler>()
                .WithHandler<EraDefinitionHandler>()
                .WithHandler<EraReferencesHandler>()
                .WithHandler<EraRenameHandler>()
                .WithHandler<EraCodeActionHandler>()
                .WithHandler<EraDocumentFormattingHandler>()
                .WithHandler<EraSignatureHelpHandler>()
                .WithHandler<EraDocumentSymbolHandler>()
                .WithHandler<EraInlayHintHandler>()
                .WithHandler<EraSemanticTokensHandler>()
                .WithHandler<EraDidChangeConfigurationHandler>()
                .WithHandler<EraDidChangeWorkspaceFoldersHandler>()
                .WithHandler<EraDidChangeWatchedFilesHandler>()
                .OnInitialize(async (_, request, token) =>
                {
                    var roots = new List<string>();
                    if (request.WorkspaceFolders is not null)
                    {
                        foreach (var folder in request.WorkspaceFolders)
                        {
                            roots.Add(folder.Uri.ToNormalizedUriString());
                        }
                    }

                    if (roots.Count == 0 && request.RootUri is not null)
                    {
                        roots.Add(request.RootUri.ToNormalizedUriString());
                    }

#pragma warning disable CS0618 // 兼容仅传递 rootPath 的旧版客户端
                    if (roots.Count == 0 && !string.IsNullOrWhiteSpace(request.RootPath))
                    {
                        roots.Add(request.RootPath);
                    }
#pragma warning restore CS0618

                    // 首次扫描就使用客户端提供的角色类别与挂载，避免按默认目录扫描后立即重建。
                    if (request.InitializationOptions is JObject initObj)
                    {
                        EraDidChangeConfigurationHandler.ApplySettingsFromJObject(ws, initObj);
                    }

                    if (roots.Count > 0)
                    {
                        await ws.SetWorkspaceRootsAsync(roots, token).ConfigureAwait(false);
                    }
                });
        }, cancellationToken);
    }

    public static async Task RunStdioAsync(bool verbose = false, CancellationToken cancellationToken = default)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        var server = await StartAsync(stdin, stdout, verbose, cancellationToken: cancellationToken).ConfigureAwait(false);
        await server.WaitForExit.ConfigureAwait(false);
    }
}
