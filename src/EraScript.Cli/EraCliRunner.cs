using System.Text;
using System.Text.Json;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Workspace;

namespace EraScript.Cli;

/// <summary>
/// <c>ers</c> 命令行工具分发器（单一职责、可脱离控制台直接单元测试）：
/// 支持 <c>check</c> / <c>build</c> / <c>run</c> / <c>i18n</c>（<c>extract</c> / <c>validate</c> / <c>convert</c> / <c>resolve</c> / <c>diff</c> / <c>status</c> / <c>sync</c> / <c>check</c>）。
/// </summary>
public static partial class EraCliRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return 0;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            await stdout.WriteLineAsync("ers (EraScript CLI) 1.0.0");
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        try
        {
            return command switch
            {
                "preview" => await RunPreviewAsync(rest, stdout, stderr, ct),
                "schema" => await RunSchemaAsync(rest, stdout, ct),
                "check" => await RunCheckAsync(rest, stdout, stderr, ct),
                "build" => await RunBuildAsync(rest, stdout, stderr, ct),
                "run" => await RunScriptAsync(rest, stdout, stderr, ct),
                "i18n" => await RunI18nAsync(rest, stdout, stderr, ct),
                "fmt" or "format" => await RunFormatAsync(rest, stdout, stderr, ct),
                "pack" => await RunPackAsync(rest, stdout, stderr, ct),
                "dap" => await RunDapAsync(rest, stdout, stderr, ct),
                _ => UnknownCommand(command, stderr),
            };
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"[ers] 错误: {ex.Message}");
            return 1;
        }
    }

    private static int UnknownCommand(string command, TextWriter stderr)
    {
        stderr.WriteLine($"未知子命令 '{command}'。运行 `ers --help` 查看可用命令。");
        return 1;
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("""
            EraScript CLI (ers) v1.0.0

            用法:
              ers preview <file.erk> [--root dir] [--data dir] [--section name] [--disable-tag tag ...] [--only-tag tag ...] [--set key=value] [--state-in before.json] [--state-out after.json] [--choose id] [--seed n] [--resources file.json [--locale tag ...] [--fallback-locale tag]] [--timeline file.html] [--branches file.html]
                  用常量预览一条剧情路线，不执行脚本。可多次指定 --set 和 --choose。

              ers schema [kind] [--json] [--out file]
                  从内置配置和 mod.erc 描述符生成 Markdown 手册或 JSON 目录。

              ers check <dir> [--strict] [--json]
                  全项目不落盘静态检查（.erc / .ers / .erk），适合本地与 CI 校验。

              ers build <dir> [--target lua51|luajit|lua52|lua53|lua54|luau] [--out dist] [--i18n json,po,csv,tsv,godot_csv]
                  构建工作台（若存在 build.ers 且未传 --no-build-script 则优先执行 build.ers）。

              ers fmt <fileOrDir> [--check] [--indent 4]
                  统一格式化 .ers / .erc / .erk 源码并保留注释（--check 仅校验不改写）。

              ers pack <dir> --out <bundle.erabundle | EmbeddedBundle.g.cs> [--target lua54] [--namespace EraScript.Embedded]
                  编译并打包为零解析离线二进制包或嵌入式 C# ReadOnlySpan<byte> 源文件。

              ers run <file.ers> [--backend luacsharp|nlua|moonsharp|nulua-lua54|nulua-luau]
                  在零 Lua 标准库沙箱中执行单个 .ers 脚本并打印返回值。

              ers i18n extract <dir> --out <file> [--format json|po|csv|tsv|godot_csv]
              ers i18n validate <translatedFile> [sourceFile]
              ers i18n convert <inputFile> <outputFile>
              ers i18n resolve <sourceFile> --locale tag [--fallback-locale tag] [--source-locale tag] --pack tag=file ... --out file
              ers i18n status <sourceFile> <translatedFile> [--json]
              ers i18n diff <sourceFile> <translatedFile> [--json]
              ers i18n check <sourceFile> <translatedFile> [--allow-missing] [--json]
              ers i18n sync <sourceFile> <translatedFile> --out file [--review report.json] [--source-locale tag] [--locale tag] [--json]
                  比较现有译文与当前原文。sync 输出新表，--review 保存变更、无效或移除的旧译文。
                  check 默认要求翻译完整，--allow-missing 允许缺项和空译文。

              ers dap [--port 4711]
                  启动 Debug Adapter Protocol (DAP) 调试适配器（省略 --port 时使用 Stdio）。

            """);
    }

    private static async Task<int> RunCheckAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string dir = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        bool strict = args.Contains("--strict", StringComparer.OrdinalIgnoreCase);
        bool json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(dir))
        {
            await stderr.WriteLineAsync($"目录不存在: {dir}");
            return 1;
        }

        var ws = CreateDirectoryWorkspace(Path.GetFullPath(dir), new EraWorkspaceOptions
        {
            BaseDirectory = Path.GetFullPath(dir),
            StrictFileSeparation = strict,
            TreatWarningsAsErrors = strict,
            EmitLuaFiles = false,
            EmitGeneratedSources = false,
        });

        var report = await ws.CheckAsync(ct);

        if (json)
        {
            var payload = new
            {
                workspace = report.WorkspaceName,
                success = report.Success,
                totalFiles = report.TotalFiles,
                passedFiles = report.PassedFiles,
                passRate = report.PassRate,
                errorCount = report.ErrorCount,
                warningCount = report.WarningCount,
                infoCount = report.InfoCount,
                exportedSymbols = report.ExportedSymbolCount,
                diagnosticsByCode = report.DiagnosticsByCode,
                failedFiles = report.FailedFilePaths,
                diagnostics = report.Diagnostics.Select(d => new
                {
                    code = d.Code,
                    severity = d.Severity.ToString(),
                    file = d.Span.FilePath,
                    line = d.Span.Line,
                    column = d.Span.Column,
                    message = d.Message,
                }),
            };
            await stdout.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else
        {
            await stdout.WriteLineAsync(report.FormatSummary());
            foreach (var d in report.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Info))
            {
                await stdout.WriteLineAsync($"  [{d.Severity}] {d.Code} {d.Span.FilePath}:{d.Span.Line}:{d.Span.Column} {d.Message}");
            }
        }

        return report.Success ? 0 : 1;
    }

    private static async Task<int> RunBuildAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string dir = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        string fullDir = Path.GetFullPath(dir);
        if (!Directory.Exists(fullDir))
        {
            await stderr.WriteLineAsync($"目录不存在: {fullDir}");
            return 1;
        }

        string outDir = GetOptionValue(args, "--out") ?? Path.Combine(fullDir, "dist");
        bool noBuildScript = args.Contains("--no-build-script", StringComparer.OrdinalIgnoreCase);
        string buildScript = Path.Combine(fullDir, "build.ers");

        if (!noBuildScript && File.Exists(buildScript))
        {
            // RunBuildScriptAsync 按 build.ers 所在目录初始化工作台，确保 includes 和文件匹配使用项目根。
            using var rt = new EraRuntime().UseCoreStd();
            var (compiled, report) = await rt.RunBuildScriptAsync(buildScript, Path.GetFullPath(outDir), ct: ct);
            if (!compiled.Success)
            {
                foreach (var d in compiled.Diagnostics)
                {
                    await stderr.WriteLineAsync($"  {d}");
                }

                return 1;
            }

            bool ok = report["success"].TryRead<bool>(out var b) && b;
            await stdout.WriteLineAsync($"[ers build] build.ers 构建{(ok ? "成功" : "失败")} -> {Path.GetFullPath(outDir)}");
            return ok ? 0 : 1;
        }

        var target = ParseLuaTarget(GetOptionValue(args, "--target"));
        var opts = new EraWorkspaceOptions
        {
            BaseDirectory = fullDir,
            OutputDirectory = Path.GetFullPath(outDir),
            TargetLua = target,
            EmitLuaFiles = true,
            EmitLuaAnnotations = args.Contains("--annotations", StringComparer.OrdinalIgnoreCase),
            EmitMetaLuaFile = args.Contains("--meta", StringComparer.OrdinalIgnoreCase),
            StrictFileSeparation = args.Contains("--strict", StringComparer.OrdinalIgnoreCase),
        };

        string? i18nOpt = GetOptionValue(args, "--i18n");
        if (!string.IsNullOrWhiteSpace(i18nOpt))
        {
            foreach (string raw in i18nOpt.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                opts.ExportLocalizationFormats.Add(ParseLocalizationFormat(raw));
            }
        }

        var ws = CreateDirectoryWorkspace(fullDir, opts);
        var result = await ws.BuildAsync(ct);

        await stdout.WriteLineAsync(
            $"[ers build] {result.WorkspaceName} ({target}): {(result.Success ? "PASS" : "FAIL")} | " +
            $"Units={result.Units.Count}, Diagnostics={result.Diagnostics.Count}, I18n={result.ParaTranzEntries.Count}");

        foreach (var d in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            await stderr.WriteLineAsync($"  {d}");
        }

        return result.Success ? 0 : 1;
    }

    private static async Task<int> RunScriptAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string? file = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            await stderr.WriteLineAsync($"找不到脚本文件: {file ?? "<未指定>"}");
            return 1;
        }

        string backendName = (GetOptionValue(args, "--backend") ?? "luacsharp").ToLowerInvariant();
        string source = await File.ReadAllTextAsync(file, Encoding.UTF8, ct);
        string fullPath = Path.GetFullPath(file);

        if (backendName == "luacsharp")
        {
            using var rt = new EraRuntime().UseCoreStd();
            var (compiled, retVals) = await rt.ExecuteAsync(source, fullPath, throwOnCompileErrors: false, ct);
            if (!compiled.Success)
            {
                foreach (var d in compiled.Diagnostics) await stderr.WriteLineAsync($"  {d}");
                return 1;
            }

            foreach (var v in retVals)
            {
                await stdout.WriteLineAsync(v.ToString());
            }

            return 0;
        }

        using IEraLuaBackend backend = backendName switch
        {
            "nlua" => new NLuaBackend(LuaTarget.Lua54),
            "moonsharp" => new MoonSharpBackend(LuaTarget.Lua52),
            "nulua" or "nulua-lua54" => NuLuaBackend.CreateLua54(),
            "nulua-luau" or "luau" => NuLuaBackend.CreateLuau(),
            _ => throw new ArgumentException($"不支持的后端 '{backendName}'（支持 luacsharp / nlua / moonsharp / nulua-lua54 / nulua-luau）。"),
        };

        using var engine = new EraEngine(backend).UseCoreStd();
        var (engCompiled, engRetVals) = await engine.ExecuteAsync(source, fullPath, throwOnCompileErrors: false, ct);
        if (!engCompiled.Success)
        {
            foreach (var d in engCompiled.Diagnostics) await stderr.WriteLineAsync($"  {d}");
            return 1;
        }

        foreach (var v in engRetVals)
        {
            await stdout.WriteLineAsync(v?.ToString() ?? "nil");
        }

        return 0;
    }

    private static async Task<int> RunI18nAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        if (args.Length == 0)
        {
            await stderr.WriteLineAsync("请指定 i18n 子命令：extract / validate / convert / resolve / diff / status / sync / check。");
            return 1;
        }

        string sub = args[0].ToLowerInvariant();
        string[] subArgs = args[1..];

        switch (sub)
        {
            case "extract":
            {
                string dir = subArgs.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
                string? outPath = GetOptionValue(subArgs, "--out");
                if (string.IsNullOrWhiteSpace(outPath))
                {
                    await stderr.WriteLineAsync("请通过 --out <file> 指定输出文件路径。");
                    return 1;
                }

                string fullDir = Path.GetFullPath(dir);
                var ws = CreateDirectoryWorkspace(fullDir, new EraWorkspaceOptions
                {
                    BaseDirectory = fullDir,
                    EmitLuaFiles = false,
                    EmitGeneratedSources = false,
                });
                var build = await ws.BuildAsync(ct);

                var fmt = GetOptionValue(subArgs, "--format") is { } fStr
                    ? ParseLocalizationFormat(fStr)
                    : DetectFormatFromPath(outPath);
                string serialized = LocalizationCodec.Serialize(build.ParaTranzEntries, fmt);
                string? parent = Path.GetDirectoryName(Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(outPath, serialized, new UTF8Encoding(false), ct);
                await stdout.WriteLineAsync($"[ers i18n extract] 已导出 {build.ParaTranzEntries.Count} 条词条 ({fmt}) -> {outPath}");
                return 0;
            }

            case "status":
            case "diff":
            case "check":
            case "sync":
                return await RunTranslationMaintenanceAsync(sub, subArgs, stdout, ct);

            case "resolve":
                return await ResolveTranslationsAsync(subArgs, stdout, ct);
            case "validate":
            {
                string[] positional = subArgs.Where(a => !a.StartsWith('-')).ToArray();
                if (positional.Length < 1)
                {
                    await stderr.WriteLineAsync("用法: ers i18n validate <translatedFile> [sourceFile]");
                    return 1;
                }

                var entries = await ReadTranslationsAsync(positional[0], ct);
                var diags = positional.Length >= 2
                    ? new EraTranslationCatalog(await ReadTranslationsAsync(positional[1], ct)).Validate(entries)
                    : LocalizationCodec.ValidateTranslations(entries);
                foreach (var d in diags)
                {
                    await stderr.WriteLineAsync($"  [{d.Severity}] {d.Code} {d.Message}");
                }

                await stdout.WriteLineAsync($"[ers i18n validate] 校验完成: 词条={entries.Count}, 问题={diags.Count}");
                return diags.Count == 0 ? 0 : 1;
            }

            case "convert":
            {
                string[] positional = subArgs.Where(a => !a.StartsWith('-')).ToArray();
                if (positional.Length < 2)
                {
                    await stderr.WriteLineAsync("用法: ers i18n convert <inputFile> <outputFile>");
                    return 1;
                }

                var inFmt = DetectFormatFromPath(positional[0]);
                var outFmt = DetectFormatFromPath(positional[1]);
                var entries = LocalizationCodec.Deserialize(
                    await File.ReadAllTextAsync(positional[0], Encoding.UTF8, ct),
                    inFmt);
                string converted = LocalizationCodec.Serialize(entries, outFmt);
                string? parent = Path.GetDirectoryName(Path.GetFullPath(positional[1]));
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(positional[1], converted, new UTF8Encoding(false), ct);
                await stdout.WriteLineAsync($"[ers i18n convert] 已转换 {entries.Count} 条词条 ({inFmt} -> {outFmt}) -> {positional[1]}");
                return 0;
            }

            default:
                await stderr.WriteLineAsync($"未知 i18n 子命令 '{sub}'（支持 extract / validate / convert / resolve / diff / status / sync / check）。");
                return 1;
        }
    }

    private static EraWorkspace CreateDirectoryWorkspace(string fullDir, EraWorkspaceOptions opts)
    {
        var ws = EraWorkspace.Create(Path.GetFileName(fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), opts);
        ws.AddBuildDirectory(fullDir, "*.erc", recursive: true);
        ws.AddBuildDirectory(fullDir, "*.ers", recursive: true);
        ws.AddBuildDirectory(fullDir, "*.erk", recursive: true);
        return ws;
    }

    private static string? GetOptionValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static LuaTarget ParseLuaTarget(string? value) => (value ?? "lua54").ToLowerInvariant() switch
    {
        "lua51" or "5.1" => LuaTarget.Lua51,
        "luajit" => LuaTarget.LuaJIT,
        "lua52" or "5.2" => LuaTarget.Lua52,
        "lua53" or "5.3" => LuaTarget.Lua53,
        "lua54" or "5.4" => LuaTarget.Lua54,
        "luau" => LuaTarget.Luau,
        _ => throw new ArgumentException($"不支持的 Lua 目标 '{value}'。"),
    };

    private static LocalizationFormat ParseLocalizationFormat(string value) => value.ToLowerInvariant() switch
    {
        "json" or "paratranz" => LocalizationFormat.ParaTranzJson,
        "po" or "gettext" => LocalizationFormat.GettextPo,
        "csv" => LocalizationFormat.Csv,
        "tsv" => LocalizationFormat.Tsv,
        "godot" or "godot_csv" => LocalizationFormat.GodotCsv,
        _ => throw new ArgumentException($"不支持的本地化格式 '{value}'。"),
    };

    private static LocalizationFormat DetectFormatFromPath(string path)
    {
        string lower = path.ToLowerInvariant();
        if (lower.EndsWith(".godot.csv", StringComparison.Ordinal)) return LocalizationFormat.GodotCsv;
        if (lower.EndsWith(".po", StringComparison.Ordinal)) return LocalizationFormat.GettextPo;
        if (lower.EndsWith(".tsv", StringComparison.Ordinal)) return LocalizationFormat.Tsv;
        if (lower.EndsWith(".csv", StringComparison.Ordinal)) return LocalizationFormat.Csv;
        return LocalizationFormat.ParaTranzJson;
    }
}
