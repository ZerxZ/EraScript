using System.Text.Encodings.Web;
using System.Text.Json;
using EraScript.Localization;

namespace EraScript.Cli;

internal sealed class TranslationReport(
    string command, EraTranslationComparison comparison, TranslationOptions options, bool success)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private IEnumerable<TranslationChange> Rows() => command switch
    {
        "status" => [],
        "sync" => comparison.Items.Where(row => row.NeedsReview),
        "check" when options.AllowMissing => comparison.Items.Where(row => row.NeedsReview),
        _ => comparison.Items.Where(row => row.State != TranslationState.Ready)
    };

    private static object Detail(TranslationChange row) => new
    {
        row.Key,
        state = row.State.ToString().ToLowerInvariant(),
        row.Source,
        row.Previous,
        diagnostics = row.Diagnostics.Select(d => new { d.Code, d.Message })
    };

    internal string ReviewJson() => JsonSerializer.Serialize(new
    {
        comparison.Summary,
        items = comparison.Items.Where(row => row.NeedsReview).Select(Detail)
    }, Json);

    internal async Task WriteAsync(TextWriter writer)
    {
        var summary = comparison.Summary;
        if (options.Json)
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                command, success, summary, options.Destination, options.Review, items = Rows().Select(Detail)
            }, Json));
            return;
        }

        await writer.WriteLineAsync($"[ers i18n {command}] 可用 {summary.Ready}/{summary.Total} ({summary.CoveragePercent:0.00}%)  " +
            $"新增 {summary.Added}  未译 {summary.Untranslated}  原文变更 {summary.Changed}  无效 {summary.Invalid}  移除 {summary.Removed}");
        foreach (var row in Rows())
        {
            await writer.WriteLineAsync($"[{row.State.ToString().ToLowerInvariant()}] {row.Key}");
            if (row.State is TranslationState.Changed or TranslationState.Removed)
                await writer.WriteLineAsync($"  - {row.Previous!.Original}");
            if (row.Source != null) await writer.WriteLineAsync($"  + {row.Source.Original}");
            if (row.Previous is { } previous && !string.IsNullOrWhiteSpace(previous.Translation))
                await writer.WriteLineAsync($"  旧译 {previous.Translation}");
            foreach (var diagnostic in row.Diagnostics)
                await writer.WriteLineAsync($"  {diagnostic.Code} {diagnostic.Message}");
        }
        if (options.Destination != null) await writer.WriteLineAsync($"译文表 → {options.Destination}");
        if (options.Review != null) await writer.WriteLineAsync($"复核报告 → {options.Review}");
    }
}
