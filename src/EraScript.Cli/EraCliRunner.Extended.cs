using System.Text;
using EraScript.Debugging;
using EraScript.Formatting;
using EraScript.Packaging;
using EraScript.Workspace;

namespace EraScript.Cli;

public static partial class EraCliRunner
{
    private static async Task<int> RunFormatAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string target = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        bool checkOnly = args.Contains("--check", StringComparer.OrdinalIgnoreCase);
        int indent = int.TryParse(GetOptionValue(args, "--indent"), out int parsed) ? parsed : 4;

        var files = new List<string>();
        if (File.Exists(target))
        {
            files.Add(Path.GetFullPath(target));
        }
        else if (Directory.Exists(target))
        {
            string fullDir = Path.GetFullPath(target);
            foreach (string ext in new[] { "*.ers", "*.erc", "*.erk" })
            {
                files.AddRange(Directory.GetFiles(fullDir, ext, SearchOption.AllDirectories));
            }
        }
        else
        {
            await stderr.WriteLineAsync($"路径不存在: {target}");
            return 1;
        }

        int changed = 0;
        var utf8NoBom = new UTF8Encoding(false);
        foreach (string file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string raw = await File.ReadAllTextAsync(file, Encoding.UTF8, ct);
            string normalizedRaw = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            string formatted = EraFormatter.Format(normalizedRaw, file, indent);

            if (!string.Equals(normalizedRaw, formatted, StringComparison.Ordinal))
            {
                changed++;
                if (checkOnly)
                {
                    await stderr.WriteLineAsync($"[未格式化] {file}");
                }
                else
                {
                    await File.WriteAllTextAsync(file, formatted, utf8NoBom, ct);
                }
            }
        }

        if (checkOnly)
        {
            await stdout.WriteLineAsync($"[ers fmt --check] 共检查 {files.Count} 个文件，需格式化 {changed} 个。");
            return changed == 0 ? 0 : 1;
        }

        await stdout.WriteLineAsync($"[ers fmt] 共处理 {files.Count} 个文件，已更新 {changed} 个。");
        return 0;
    }

    private static async Task<int> RunPackAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string dir = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        string? outPath = GetOptionValue(args, "--out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            await stderr.WriteLineAsync("用法: ers pack <dir> --out <bundle.erabundle | EmbeddedBundle.g.cs>");
            return 1;
        }

        if (!Directory.Exists(dir))
        {
            await stderr.WriteLineAsync($"目录不存在: {dir}");
            return 1;
        }

        string fullDir = Path.GetFullPath(dir);
        var targetLua = ParseLuaTarget(GetOptionValue(args, "--target"));
        var ws = CreateDirectoryWorkspace(fullDir, new EraWorkspaceOptions
        {
            BaseDirectory = fullDir,
            TargetLua = targetLua,
            EmitLuaFiles = false,
            EmitGeneratedSources = false,
        });

        var build = await ws.BuildAsync(ct);
        if (!build.Success)
        {
            foreach (var d in build.Diagnostics)
            {
                await stderr.WriteLineAsync($"  {d}");
            }

            return 1;
        }

        var bundle = EraBundle.FromBuildResult(build, targetLua);
        byte[] bytes = bundle.ToBytes();

        string fullOut = Path.GetFullPath(outPath);
        string? parent = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (fullOut.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            string ns = GetOptionValue(args, "--namespace") ?? "EraScript.Embedded";
            string cls = GetOptionValue(args, "--class")
                         ?? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fullOut));
            string csSource = EraBundle.GenerateEmbeddedCSharpSource(bytes, ns, cls);
            await File.WriteAllTextAsync(fullOut, csSource, new UTF8Encoding(false), ct);
            await stdout.WriteLineAsync($"[ers pack] 已生成嵌入式 C# 包 ({bundle.Entries.Count} 个单元, {bytes.Length} B) -> {fullOut}");
        }
        else
        {
            await File.WriteAllBytesAsync(fullOut, bytes, ct);
            await stdout.WriteLineAsync($"[ers pack] 已生成离线二进制包 ({bundle.Entries.Count} 个单元, {bytes.Length} B) -> {fullOut}");
        }

        return 0;
    }

    private static async Task<int> RunDapAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        using var debugger = new EraDebugger();
        string? portStr = GetOptionValue(args, "--port");
        if (!string.IsNullOrWhiteSpace(portStr))
        {
            if (!int.TryParse(portStr, out int port) || port is <= 0 or > 65535)
            {
                await stderr.WriteLineAsync($"无效的端口号: {portStr}");
                return 1;
            }

            await stdout.WriteLineAsync($"[ers dap] Listening on 127.0.0.1:{port} ...");
            await EraDapSession.RunTcpSingleSessionAsync(debugger, port, ct);
            return 0;
        }

        using var stdin = Console.OpenStandardInput();
        using var stdoutStream = Console.OpenStandardOutput();
        using var session = new EraDapSession(debugger, stdin, stdoutStream);
        await session.RunLoopAsync(ct);
        return 0;
    }
}
