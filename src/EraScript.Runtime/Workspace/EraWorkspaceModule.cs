using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Workspace;
using Lua;

namespace EraScript.Runtime.Workspace;

/// <summary>
/// 借鉴 Jai 语言 <c>first.jai</c> 元编程构建流：
/// 让 <c>build.ers</c> 脚本本身可以创建独立编译工作台、设置编译期常量、添加文件/内存源码、
/// 拦截编译器消息流并在编译中动态注入新代码（<c>add_build_string</c>）。
/// 所有 public 方法自动按 <c>snake_case</c>（自动剥离 <c>Async</c>）零反射生成绑定。
/// </summary>
[EraModule]
public sealed partial class EraWorkspaceModule(LuaState state, string? baseDirectory = null)
{
    private readonly Dictionary<int, EraWorkspace> _workspaces = [];
    private int _nextId;

    public int Create(string name)
    {
        int id = ++_nextId;
        var opts = new EraWorkspaceOptions { BaseDirectory = baseDirectory };
        _workspaces[id] = EraWorkspace.Create(name, opts);
        return id;
    }

    public void Define(int wsId, string key, LuaValue value)
    {
        var ws = GetWorkspace(wsId);
        ws.Define(key, ConvertLuaValue(value));
    }

    public void SetOutput(int wsId, string outputDir, bool emitLua = true)
    {
        var ws = GetWorkspace(wsId);
        ws.Options.OutputDirectory = outputDir;
        ws.Options.EmitLuaFiles = emitLua;
    }

    public void ExportLocalization(int wsId, string format)
    {
        if (!LocalizationCodec.TryParseFormat(format, out var parsed))
        {
            throw new ArgumentException($"不支持的本地化格式 '{format}'（支持 json / po / csv / tsv / godot_csv）。", nameof(format));
        }

        GetWorkspace(wsId).Options.ExportLocalizationFormats.Add(parsed);
    }

    public void SetStrict(int wsId, bool treatWarningsAsErrors)
    {
        GetWorkspace(wsId).Options.TreatWarningsAsErrors = treatWarningsAsErrors;
    }

    public void SetStrictRoles(int wsId, bool strictFileSeparation)
    {
        GetWorkspace(wsId).Options.StrictFileSeparation = strictFileSeparation;
    }

    public void SetHints(int wsId, bool enabled)
    {
        var d = GetWorkspace(wsId).Options.Diagnostics;
        d.EnableInfoHints = enabled;
        d.EnableLuaCompatHints = enabled;
        d.EnableUnknownFieldWarnings = enabled;
        d.EnableLocalizationWarnings = enabled;
    }

    public void SuppressDiagnostic(int wsId, string code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            GetWorkspace(wsId).Options.Diagnostics.SuppressedCodes.Add(code.Trim());
        }
    }

    public void UseLuarc(int wsId, string luaRcPath = ".luarc.json") =>
        GetWorkspace(wsId).UseLuaRc(luaRcPath);

    public void AddLuaLib(int wsId, string pathOrDir) =>
        GetWorkspace(wsId).AddLuaLibrary(pathOrDir);

    public void UseLuaStdlib(int wsId, string luaTarget = "lua54")
    {
        if (!LuaTargetExtensions.TryParse(luaTarget, out var parsed))
        {
            throw new ArgumentException($"不支持的 Lua 标准目标 '{luaTarget}'。", nameof(luaTarget));
        }

        GetWorkspace(wsId).UseLuaStdLib(parsed);
    }

    public void EmitAnnotations(int wsId, bool enabled = true) =>
        GetWorkspace(wsId).Options.EmitLuaAnnotations = enabled;

    public void EmitMeta(int wsId, bool emitMetaLua = true, bool emitLuaRc = true)
    {
        var opts = GetWorkspace(wsId).Options;
        opts.EmitMetaLuaFile = emitMetaLua;
        opts.EmitLuaRcJson = emitLuaRc;
    }

    public void SetTarget(int wsId, string luaTarget)
    {
        if (!LuaTargetExtensions.TryParse(luaTarget, out var parsed))
        {
            throw new ArgumentException($"不支持的 Lua 标准目标 '{luaTarget}'（支持 lua51 / luajit / lua52 / lua53 / lua54 / luau）。", nameof(luaTarget));
        }

        GetWorkspace(wsId).Options.TargetLua = parsed;
    }

    public void AddBuildFile(int wsId, string filePath) => GetWorkspace(wsId).AddBuildFile(filePath);

    public void AddBuildDir(int wsId, string dirPath, string pattern = "*") =>
        GetWorkspace(wsId).AddBuildDirectory(dirPath, pattern);

    public void AddDataDir(int wsId, string dirPath) => GetWorkspace(wsId).AddDataDirectory(dirPath);

    public void AddConfigDir(int wsId, string dirPath) => GetWorkspace(wsId).AddConfigDirectory(dirPath);

    public void AddScriptDir(int wsId, string dirPath) => GetWorkspace(wsId).AddScriptDirectory(dirPath);

    public void AddKojoDir(int wsId, string dirPath) => GetWorkspace(wsId).AddKojoDirectory(dirPath);

    public void AddBuildString(int wsId, string virtualPath, string source) =>
        GetWorkspace(wsId).AddBuildString(virtualPath, source);

    public void OnMessage(int wsId, LuaFunction callback)
    {
        var ws = GetWorkspace(wsId);
        ws.OnMessageAsync(async (msg, ct) =>
        {
            await state.CallAsync(callback, [ToMessageTable(msg)], ct);
        });
    }

    public async ValueTask<LuaTable> BuildAsync(int wsId, CancellationToken ct)
    {
        var ws = GetWorkspace(wsId);
        var result = await ws.BuildAsync(ct);
        return ToReportTable(result);
    }

    private EraWorkspace GetWorkspace(int wsId) =>
        _workspaces.TryGetValue(wsId, out var ws)
            ? ws
            : throw new KeyNotFoundException($"找不到 EraScript 工作台句柄: {wsId}");

    internal static object? ConvertLuaValue(LuaValue value) => value.Type switch
    {
        LuaValueType.Boolean => value.Read<bool>(),
        LuaValueType.String => value.Read<string>(),
        LuaValueType.Number => ConvertNumber(value.Read<double>()),
        _ => null,
    };

    internal static LuaTable ToMessageTable(EraWorkspaceMessage msg)
    {
        var tbl = new LuaTable
        {
            ["kind"] = msg.Kind.ToString(),
            ["workspace"] = msg.WorkspaceName,
        };

        if (msg.FilePath is not null) tbl["file"] = msg.FilePath;
        if (msg.FileKind is { } fk) tbl["file_kind"] = fk.ToString();
        if (msg.Phase is not null) tbl["phase"] = msg.Phase;
        if (msg.LuaCode is not null) tbl["lua_code"] = msg.LuaCode;
        if (msg.Diagnostic is not null)
        {
            tbl["code"] = msg.Diagnostic.Code;
            tbl["severity"] = msg.Diagnostic.Severity.ToString();
            tbl["message"] = msg.Diagnostic.Message;
        }

        if (msg.ParaTranzEntries is not null)
        {
            tbl["paratranz_count"] = msg.ParaTranzEntries.Count;
        }

        return tbl;
    }

    internal static LuaTable ToReportTable(EraWorkspaceBuildResult result)
    {
        var luaByFile = new LuaTable();
        foreach (var unit in result.Units)
        {
            if (unit.CompileResult.Success)
            {
                luaByFile[unit.VirtualPath] = unit.CompileResult.LuaCode;
            }
        }

        int errors = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        int warnings = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
        int configCount = result.Units.Count(u => u.FileKind == Ast.EraFileKind.Config);
        int kojoCount = result.Units.Count(u => u.FileKind == Ast.EraFileKind.Kojo);
        int scriptCount = result.Units.Count(u => u.FileKind == Ast.EraFileKind.Script);
        int parsedCount = result.Messages.Count(m => m.Kind == EraWorkspaceMessageKind.FileParsed);

        var diagTable = new LuaTable();
        int diagIdx = 1;
        foreach (var d in result.Diagnostics)
        {
            diagTable[diagIdx++] = $"{d.Span.FilePath} [{d.Code}] {d.Severity}: {d.Message}";
        }

        var genFilesTable = new LuaTable();
        int genIdx = 1;
        var generatedSources = result.GeneratedSources ?? [];
        foreach (var g in generatedSources)
        {
            genFilesTable[genIdx++] = g.VirtualPath;
        }

        var report = new LuaTable
        {
            ["workspace"] = result.WorkspaceName,
            ["success"] = result.Success,
            ["file_count"] = result.Units.Count,
            ["config_count"] = configCount,
            ["kojo_count"] = kojoCount,
            ["script_count"] = scriptCount,
            ["parsed_count"] = parsedCount,
            ["generated_count"] = generatedSources.Count,
            ["generated_files"] = genFilesTable,
            ["error_count"] = errors,
            ["warning_count"] = warnings,
            ["diagnostics"] = diagTable,
            ["paratranz_count"] = result.ParaTranzEntries.Count,
            ["lua_by_file"] = luaByFile,
        };

        if (result.ExportedLocalizationPaths.Count > 0)
        {
            var locTable = new LuaTable();
            foreach (var (fmt, path) in result.ExportedLocalizationPaths)
            {
                locTable[fmt.ToString()] = path;
            }

            report["localization_paths"] = locTable;
        }

        if (result.EmittedMetaLuaPath is not null) report["meta_lua_path"] = result.EmittedMetaLuaPath;
        if (result.EmittedLuaRcPath is not null) report["luarc_path"] = result.EmittedLuaRcPath;

        return report;
    }

    private static object ConvertNumber(double d) =>
        !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && Math.Abs(d) < 1e15
            ? (long)d
            : d;
}
