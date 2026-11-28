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
        object? clrVal = value.Type switch
        {
            LuaValueType.Boolean => value.Read<bool>(),
            LuaValueType.String => value.Read<string>(),
            LuaValueType.Number => ConvertNumber(value.Read<double>()),
            _ => null,
        };
        ws.Define(key, clrVal);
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

    public void SetTarget(int wsId, string luaTarget)
    {
        if (!LuaTargetExtensions.TryParse(luaTarget, out var parsed))
        {
            throw new ArgumentException($"不支持的 Lua 标准目标 '{luaTarget}'（支持 lua51 / luajit / lua52 / lua53 / lua54 / luau）。", nameof(luaTarget));
        }

        GetWorkspace(wsId).Options.TargetLua = parsed;
    }

    public void AddBuildFile(int wsId, string filePath) => GetWorkspace(wsId).AddBuildFile(filePath);

    public void AddBuildDir(int wsId, string dirPath, string pattern = "*.ers") =>
        GetWorkspace(wsId).AddBuildDirectory(dirPath, pattern);

    public void AddBuildString(int wsId, string virtualPath, string source) =>
        GetWorkspace(wsId).AddBuildString(virtualPath, source);

    public void OnMessage(int wsId, LuaFunction callback)
    {
        var ws = GetWorkspace(wsId);
        ws.OnMessageAsync(async (msg, ct) =>
        {
            var tbl = new LuaTable
            {
                ["kind"] = msg.Kind.ToString(),
                ["workspace"] = msg.WorkspaceName,
            };

            if (msg.FilePath is not null) tbl["file"] = msg.FilePath;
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

            await state.CallAsync(callback, [tbl], ct);
        });
    }

    public async ValueTask<LuaTable> BuildAsync(int wsId, CancellationToken ct)
    {
        var ws = GetWorkspace(wsId);
        var result = await ws.BuildAsync(ct);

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

        var report = new LuaTable
        {
            ["workspace"] = result.WorkspaceName,
            ["success"] = result.Success,
            ["file_count"] = result.Units.Count,
            ["error_count"] = errors,
            ["warning_count"] = warnings,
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

        return report;
    }

    private EraWorkspace GetWorkspace(int wsId) =>
        _workspaces.TryGetValue(wsId, out var ws)
            ? ws
            : throw new KeyNotFoundException($"找不到 EraScript 工作台句柄: {wsId}");

    private static object ConvertNumber(double d) =>
        !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && Math.Abs(d) < 1e15
            ? (long)d
            : d;
}
