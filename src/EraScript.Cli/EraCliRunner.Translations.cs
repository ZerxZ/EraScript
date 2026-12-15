using System.Text;
using EraScript.Kojo;
using EraScript.Localization;

namespace EraScript.Cli;

public static partial class EraCliRunner
{
    private static async Task<IReadOnlyList<ParaTranzEntry>> ReadTranslationsAsync(string file, CancellationToken ct,
        bool strict = false)
    {
        try
        {
            string content = await File.ReadAllTextAsync(file, new UTF8Encoding(false, strict), ct);
            return LocalizationCodec.Deserialize(content, DetectFormatFromPath(file), strict);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException($"{file} {ex.Message}", ex);
        }
    }

    private static async Task<int> ResolveTranslationsAsync(string[] args, TextWriter output, CancellationToken ct)
    {
        string? locale = null, fallback = null, destination = null;
        string sourceLocale = "zh_CN";
        var packs = new List<(string Tag, string File)>();
        for (int i = 1; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length) throw new ArgumentException($"{args[i]} 缺少参数。");
            string value = args[i + 1];
            switch (args[i])
            {
                case "--locale": locale = Language(value); break;
                case "--source-locale": sourceLocale = Language(value); break;
                case "--fallback-locale": fallback = Language(value); break;
                case "--out": destination = Path.GetFullPath(value); break;
                case "--pack":
                    int separator = value.IndexOf('=');
                    if (separator <= 0 || separator == value.Length - 1) throw new ArgumentException("--pack 需要 tag=file。");
                    packs.Add((Language(value[..separator]), value[(separator + 1)..]));
                    break;
                default: throw new ArgumentException($"未知参数 {args[i]}。");
            }
        }
        if (locale == null || destination == null || packs.Count == 0)
            throw new ArgumentException("用法 ers i18n resolve <sourceFile> --locale tag --pack tag=file --out file");
        if (packs.Select(p => p.File).Prepend(args[0]).Any(path =>
                string.Equals(Path.GetFullPath(path), destination, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("译文输出路径不能与原文或语言包相同。");

        var catalog = new EraTranslationCatalog(await ReadTranslationsAsync(args[0], ct));
        foreach (var pack in packs) catalog.AddLocale(pack.Tag, await ReadTranslationsAsync(pack.File, ct));
        var entries = catalog.ResolveAll(locale, fallback);
        string text = LocalizationCodec.Serialize(entries, DetectFormatFromPath(destination), sourceLocale, locale);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await File.WriteAllTextAsync(destination, text, new UTF8Encoding(false), ct);
        await output.WriteLineAsync($"[ers i18n resolve] {locale} 共 {entries.Count} 条 → {destination}");
        return 0;

        static string Language(string value) => EraResourceResolver.NormalizeLocale(value)
            ?? throw new ArgumentException($"语言标签无效 {value}。");
    }
}
