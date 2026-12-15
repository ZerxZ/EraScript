using System.Globalization;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;

namespace EraScript.Cli;

public static partial class EraCliRunner
{
    private static async Task<int> RunPreviewAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (args.Length == 0 || !args[0].EndsWith(".erk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("ers preview 需要一个 .erk 文件。");
        string? section = null;
        string? data = null;
        string? root = null;
        string? timeline = null;
        string? branches = null;
        string? resources = null;
        string? stateInput = null;
        string? stateOutput = null;
        var locales = new HashSet<string>(StringComparer.Ordinal);
        string? fallbackLocale = null;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var picks = new List<string>();
        var eventFilter = new EraEventFilter();
        int seed = 0;
        for (int i = 1; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length) throw new ArgumentException($"{args[i]} 缺少参数。");
            string value = args[i + 1];
            switch (args[i])
            {
                case "--state-in": stateInput = Path.GetFullPath(value); break;
                case "--state-out": stateOutput = Path.GetFullPath(value); break;
                case "--resources": resources = value; break;
                case "--locale": locales.Add(ErkResourceManifest.RequireLocale(value)); break;
                case "--fallback-locale": fallbackLocale = ErkResourceManifest.RequireLocale(value); break;
                case "--timeline": timeline = ReportPath(args[i], value); break;
                case "--branches": branches = ReportPath(args[i], value); break;
                case "--data": data = value; break;
                case "--root": root = value; break;
                case "--section": section = value; break;
                case "--disable-tag": eventFilter.SetEnabled(value, false); break;
                case "--only-tag":
                    eventFilter.EnabledByDefault = false;
                    eventFilter.SetEnabled(value, true);
                    break;
                case "--choose": picks.Add(value); break;
                case "--seed":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                        throw new ArgumentException("--seed 需要 32 位整数。");
                    break;
                case "--set":
                    int eq = value.IndexOf('=');
                    if (eq < 1) throw new ArgumentException("--set 需要 key=value。");
                    values.Add(value[..eq], PreviewValue(value[(eq + 1)..]));
                    break;
                default: throw new ArgumentException($"未知参数 {args[i]}。");
            }
        }

        if (stateOutput != null)
        {
            if (!stateOutput.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--state-out 需要 .json 输出文件。");
            if (string.Equals(stateOutput, stateInput, StringComparison.OrdinalIgnoreCase) ||
                resources != null && string.Equals(stateOutput, Path.GetFullPath(resources), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--state-out 请使用与输入快照和资源清单不同的路径。");
        }
        if (timeline != null && string.Equals(timeline, branches, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--timeline 与 --branches 须使用不同的输出文件。");

        if (resources == null && (locales.Count != 0 || fallbackLocale != null))
            throw new ArgumentException("语言资源检查需要 --resources 清单。");
        if (fallbackLocale != null && locales.Count == 0)
            throw new ArgumentException("--fallback-locale 需要指定 --locale。");
        string source = await File.ReadAllTextAsync(args[0], ct);
        var workspace = EraWorkspace.Create("preview", new EraWorkspaceOptions
        {
            BaseDirectory = Path.GetFullPath(data ?? Path.GetDirectoryName(Path.GetFullPath(args[0]))!)
        });
        if (data is not null)
        {
            if (!Directory.Exists(data)) throw new DirectoryNotFoundException(data);
            var report = await workspace.AddDataDirectory(".").CheckAsync(ct);
            if (!report.Success)
            {
                foreach (var diagnostic in report.Diagnostics) error.WriteLine(diagnostic);
                return 1;
            }
        }
        var files = new EraPhysicalFileSystem(root ?? Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
        string entry = files.NormalizePath(Path.GetRelativePath(files.RootDirectory, Path.GetFullPath(args[0])));
        string? Resolve(string path) => files.ResolveImportPath(path, entry) is { } file ? files.ReadAllText(file) : null;
        var doc = ErkVisualCodec.FromSource(source, args[0], workspace.Compiler.Catalog, Resolve);
        foreach (var diagnostic in doc.Diagnostics.Where(d => d.Severity == "Error" || d.Code is "ERA244" or "ERA245"))
            error.WriteLine($"{diagnostic.SourceFile ?? args[0]}:{diagnostic.Line} {diagnostic.Code} {diagnostic.Message}");
        if (doc.Diagnostics.Any(d => d.Severity == "Error")) return 1;

        var snapshot = stateInput == null ? null : EraStorySnapshot.FromJson(await File.ReadAllTextAsync(stateInput, ct));
        var route = ErkVisualCodec.PreviewRoute(doc, section, values, picks, seed, snapshot, eventFilter);
        if (route.Stop == ErkPreviewStop.Filtered)
        {
            output.WriteLine(route.Detail);
            return 0;
        }
        if (resources != null)
        {
            var catalog = ErkResourceManifest.Parse(await File.ReadAllTextAsync(resources, ct));
            var references = ErkVisualCodec.CollectStageResources(doc, route);
            bool missing = false;
            foreach (string locale in locales.DefaultIfEmpty(""))
            {
                var languages = EraResourceResolver.LanguageChain(locale, fallbackLocale).ToArray();
                string context = locale.Length == 0 ? "" : $" [{string.Join(" → ", languages[..^1])} → 通用]";
                foreach (var item in references.Where(r => !catalog.Contains(r, languages)))
                {
                    error.WriteLine($"{item.FilePath}:{item.Line} 缺少资源 {item.Kind} {item.Key}{context}");
                    missing = true;
                }
            }
            if (missing) return 1;
        }
        if (timeline is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(timeline)!);
            await File.WriteAllTextAsync(timeline, PreviewTimeline.Render(route, args[0], section, seed), ct);
        }
        if (branches is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(branches)!);
            await File.WriteAllTextAsync(branches, PreviewBranches.Render(route, args[0], section, seed), ct);
        }
        foreach (var line in route.Lines)
        {
            string location = line.FilePath == doc.FilePath ? "" : line.FilePath + ":";
            output.WriteLine($"{location}{line.Line}  {(line.Speaker is null ? "" : line.Speaker + "  ")}{line.Text}");
        }
        foreach (var choice in route.Choices)
        {
            string reason = choice.Locked ? $"  [锁定] {choice.Reason}" : "";
            output.WriteLine($"[{choice.Id}] {choice.Label}{reason}");
        }
        if (stateOutput != null)
        {
            if (route.Stop == ErkPreviewStop.End)
                await WriteAtomicTextAsync(stateOutput, EraStorySnapshot.ToJson(route.StoryState), ct);
            else if (route.Stop == ErkPreviewStop.Choice)
                error.WriteLine("等待选择，未写入剧本快照。用 --choose 指定选项后重新试走。");
        }
        if (route.Stop is ErkPreviewStop.Choice or ErkPreviewStop.End) return 0;
        error.WriteLine($"{route.StopFilePath ?? args[0]}:{route.Line} {route.Stop} {route.Detail}");
        return 1;
    }

    private static string ReportPath(string option, string value)
    {
        if (!value.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"缺少 {option} 的 .html 输出路径。");
        return Path.GetFullPath(value);
    }

    private static object? PreviewValue(string value)
    {
        if (value == "null") return null;
        if (bool.TryParse(value, out bool flag)) return flag;
        if (long.TryParse(value, CultureInfo.InvariantCulture, out long number)) return number;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double real)) return real;
        return value;
    }
}
