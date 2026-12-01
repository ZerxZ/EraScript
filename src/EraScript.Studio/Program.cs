using System.Text.Json;
using System.Text.Json.Serialization;
using EraScript.Studio;
using EraScript.Visual;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    opts.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

string contentRoot = ResolveContentRoot(args);
var projectService = new StudioProjectService(contentRoot);
var workbenchService = new StudioWorkbenchService(contentRoot);
builder.Services.AddSingleton(projectService);
builder.Services.AddSingleton(workbenchService);

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

string assetsPath = Path.Combine(contentRoot, "assets");
if (Directory.Exists(assetsPath))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(assetsPath),
        RequestPath = "/assets",
    });
}

app.MapGet("/api/project", (StudioProjectService svc) => Results.Ok(svc.LoadProjectOverview()));

app.MapGet("/api/file", (string path, string? activeBlockId, StudioProjectService svc) =>
{
    try
    {
        return Results.Ok(svc.OpenFile(path, activeBlockId));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/erk/parse", (ErkParseRequest req, StudioProjectService svc) =>
    Results.Ok(svc.AnalyzeSource(req.Path, req.Source, req.ActiveBlockId)));

app.MapPost("/api/erk/serialize", (ErkSerializeRequest req, StudioProjectService svc) =>
    Results.Ok(svc.SerializeErk(req.Path, req.Doc, req.ActiveBlockId)));

app.MapPost("/api/erc/parse", (ErcParseRequest req, StudioProjectService svc) =>
    Results.Ok(svc.AnalyzeSource(req.Path, req.Source)));

app.MapPost("/api/erc/serialize", (ErcSerializeRequest req, StudioProjectService svc) =>
    Results.Ok(svc.SerializeErc(req.Path, req.Doc)));

app.MapPost("/api/file/save", (SaveFileRequest req, StudioProjectService svc) =>
{
    try
    {
        return Results.Ok(svc.SaveFile(req.Path, req.Source, req.ActiveBlockId));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/file/create", (CreateFileRequest req, StudioProjectService svc) =>
{
    try
    {
        return Results.Ok(svc.CreateFile(req.Path, req.Kind));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// S2–S4 扩展接口：素材与自定义协议、真运行时沙箱试玩、多格式双语翻译台、覆盖率与全局引用反查
app.MapGet("/api/assets", (StudioWorkbenchService wb) => Results.Ok(wb.LoadAssetsAndManifest()));

app.MapPost("/api/playtest/run", async (PlaytestRequest req, StudioWorkbenchService wb, CancellationToken ct) =>
    Results.Ok(await wb.RunPlaytestAsync(req.Path, req.HookName ?? "Talk", req.ChoicePicks, req.FavorOverrides, req.FlagOverrides, ct)));

app.MapGet("/api/i18n/load", async (string? file, StudioWorkbenchService wb, CancellationToken ct) =>
    Results.Ok(await wb.LoadTranslationsAsync(file, ct)));

app.MapPost("/api/i18n/save", async (I18nSaveRequest req, StudioWorkbenchService wb, CancellationToken ct) =>
    Results.Ok(await wb.SaveTranslationsAsync(req.File, req.Entries, ct)));

app.MapGet("/api/analytics/coverage", async (StudioWorkbenchService wb, CancellationToken ct) =>
    Results.Ok(await wb.BuildCoverageMatrixAsync(ct)));

app.MapGet("/api/analytics/references", (string symbol, StudioWorkbenchService wb) =>
    Results.Ok(wb.FindReferences(symbol)));

string listenUrl = args.FirstOrDefault(a => a.StartsWith("--url=", StringComparison.OrdinalIgnoreCase))?[6..]
    ?? "http://127.0.0.1:5270";

Console.WriteLine("============================================================");
Console.WriteLine("  EraScript Studio (WebGAL-Style Visual Editor for .erk / .erc)");
Console.WriteLine($"  Content Root : {contentRoot}");
Console.WriteLine($"  Studio URL   : {listenUrl}");
Console.WriteLine("============================================================");

app.Run(listenUrl);

static string ResolveContentRoot(string[] cliArgs)
{
    string? positional = cliArgs.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
    if (!string.IsNullOrWhiteSpace(positional) && Directory.Exists(positional))
    {
        return Path.GetFullPath(positional);
    }

    string[] candidates =
    [
        Path.Combine(Environment.CurrentDirectory, "example", "content"),
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "example", "content"),
        Environment.CurrentDirectory,
    ];

    foreach (string c in candidates)
    {
        string full = Path.GetFullPath(c);
        if (Directory.Exists(full)) return full;
    }

    return Environment.CurrentDirectory;
}

internal sealed record ErkParseRequest(string Path, string Source, string? ActiveBlockId = null);
internal sealed record ErkSerializeRequest(string Path, ErkVisualDocument Doc, string? ActiveBlockId = null);
internal sealed record ErcParseRequest(string Path, string Source);
internal sealed record ErcSerializeRequest(string Path, ErcVisualDocument Doc);
internal sealed record SaveFileRequest(string Path, string Source, string? ActiveBlockId = null);
internal sealed record CreateFileRequest(string Path, string Kind);
internal sealed record PlaytestRequest(
    string? Path = null,
    string? HookName = "Talk",
    IReadOnlyList<string>? ChoicePicks = null,
    IReadOnlyDictionary<string, double>? FavorOverrides = null,
    IReadOnlyDictionary<string, bool>? FlagOverrides = null);
internal sealed record I18nSaveRequest(string File, IReadOnlyList<EraScript.Localization.ParaTranzEntry> Entries);
