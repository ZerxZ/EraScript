using EraScript.Localization;

namespace EraScript.Cli;

public static partial class EraCliRunner
{
    private static async Task<int> RunTranslationMaintenanceAsync(string command, string[] args, TextWriter output,
        CancellationToken ct)
    {
        var options = TranslationOptions.Parse(command, args);
        var catalog = new EraTranslationCatalog(await ReadTranslationsAsync(options.Source, ct, strict: true));
        var comparison = catalog.Compare(await ReadTranslationsAsync(options.Translated, ct, strict: true));
        bool success = command != "check" || comparison.Summary.Passes(options.AllowMissing);
        var report = new TranslationReport(command, comparison, options, success);

        if (options.Destination is { } destination)
        {
            string table = LocalizationCodec.Serialize(comparison.Synchronize(), DetectFormatFromPath(destination),
                options.SourceLocale, options.Locale);
            // 先保存待复核内容，报告无法写入时不发布新表。
            if (options.Review is { } review)
                await WriteAtomicTextAsync(review, report.ReviewJson(), ct);
            await WriteAtomicTextAsync(destination, table, ct);
        }

        await report.WriteAsync(output);
        return success ? 0 : 1;
    }
}
