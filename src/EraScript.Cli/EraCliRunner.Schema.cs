using EraScript.Config;
using EraScript.Modding;

namespace EraScript.Cli;

public static partial class EraCliRunner
{
    private static async Task<int> RunSchemaAsync(string[] args, TextWriter output, CancellationToken ct)
    {
        string? kind = null, path = null;
        bool json = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--json" && !json) json = true;
            else if (arg == "--out" && path == null && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                path = Path.GetFullPath(args[++i]);
            else if (!arg.StartsWith('-') && kind == null) kind = arg;
            else throw new ArgumentException($"无效的 schema 参数 '{arg}'。用法 ers schema [kind] [--json] [--out file]。");
        }

        var blocks = EraBuiltInConfigs.AllDescriptors.Append(EraModManifest.ConfigDescriptor)
            .Where(d => kind == null || d.Kind == kind || d.Aliases.Contains(kind)).ToArray();
        if (blocks.Length == 0) throw new ArgumentException($"未知的配置块 '{kind}'。");
        string document = json ? EraConfigDocumentation.ToJson(blocks) : EraConfigDocumentation.ToMarkdown(blocks);
        if (path == null) await output.WriteLineAsync(document);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, document, ct);
        }
        return 0;
    }
}
