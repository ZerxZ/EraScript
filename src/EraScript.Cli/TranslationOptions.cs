using EraScript.Kojo;

namespace EraScript.Cli;

internal sealed record TranslationOptions(
    string Source, string Translated, bool Json, bool AllowMissing,
    string? Destination, string? Review, string SourceLocale, string Locale)
{
    internal static TranslationOptions Parse(string command, string[] args)
    {
        if (args.Length < 2 || args.Take(2).Any(arg => string.IsNullOrWhiteSpace(arg) || arg.StartsWith("--")))
            throw new ArgumentException($"用法 ers i18n {command} <sourceFile> <translatedFile>");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? destination = null, review = null;
        string sourceLocale = "zh_CN", locale = "en";
        for (int i = 2; i < args.Length; i++)
        {
            string flag = args[i];
            if (!seen.Add(flag)) throw new ArgumentException($"重复选项 {flag}。");
            string Value()
            {
                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                    throw new ArgumentException($"{flag} 缺少参数。");
                return args[i];
            }
            switch (flag)
            {
                case "--json": break;
                case "--allow-missing" when command == "check": break;
                case "--out" when command == "sync": destination = Path.GetFullPath(Value()); break;
                case "--review" when command == "sync": review = Path.GetFullPath(Value()); break;
                case "--locale" when command == "sync": locale = Language(Value()); break;
                case "--source-locale" when command == "sync": sourceLocale = Language(Value()); break;
                default: throw new ArgumentException($"i18n {command} 不支持参数 {flag}。");
            }
        }

        if (command == "sync" && destination == null) throw new ArgumentException("i18n sync 需要 --out <file>。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(args[0]), Path.GetFullPath(args[1])
        };
        foreach (var path in new[] { destination, review })
        {
            if (path == null) continue;
            if (!paths.Add(path)) throw new ArgumentException("输出路径不能与输入文件或另一份输出相同。");
            if (Directory.Exists(path)) throw new ArgumentException($"输出路径是目录 {path}。");
        }

        return new(args[0], args[1], seen.Contains("--json"), seen.Contains("--allow-missing"),
            destination, review, sourceLocale, locale);
    }

    private static string Language(string value) => EraResourceResolver.NormalizeLocale(value)
        ?? throw new ArgumentException($"语言标签无效 {value}。");
}
