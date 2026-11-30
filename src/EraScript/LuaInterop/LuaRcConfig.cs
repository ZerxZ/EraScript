using System.Text.Encodings.Web;
using System.Text.Json;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

/// <summary>
/// 原生 <c>.luarc.json</c>（兼容 LuaLS 与 EmmyLua）配置模型与加载器：
/// 自动识别 <c>runtime.version</c>（映射 <see cref="LuaTarget"/>）、<c>runtime.builtin</c>（Lua 内置库开关）、
/// <c>workspace.library</c>（自动扫描 <c>.lua</c> 注解库与普通 Lua 文件推导类型）、
/// <c>workspace.ignoreDir</c> 与 <c>diagnostics.globals</c>。
/// </summary>
public sealed class LuaRcConfig
{
    public string? BaseDirectory { get; set; }
    public LuaTarget? RuntimeVersion { get; set; }
    public Dictionary<string, string> RuntimeBuiltin { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> WorkspaceLibrary { get; } = [];
    public HashSet<string> WorkspaceIgnoreDir { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> DiagnosticsGlobals { get; } = [];
    public List<string> DiagnosticsDisable { get; } = [];

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static LuaRcConfig LoadFromFile(string luaRcPath)
    {
        string fullPath = Path.GetFullPath(luaRcPath);
        string json = File.ReadAllText(fullPath);
        return Parse(json, Path.GetDirectoryName(fullPath));
    }

    public static LuaRcConfig Parse(string json, string? baseDirectory = null)
    {
        var cfg = new LuaRcConfig { BaseDirectory = baseDirectory };
        using var doc = JsonDocument.Parse(json, ReadOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return cfg;

        // 1. runtime.version（同时支持嵌套对象与扁平点号键）
        if (TryGetString(root, "runtime", "version", out var ver) &&
            LuaTargetExtensions.TryParse(ver!, out var target))
        {
            cfg.RuntimeVersion = target;
        }

        // 2. runtime.builtin
        if (TryGetObject(root, "runtime", "builtin", out var builtinObj))
        {
            foreach (var prop in builtinObj.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    cfg.RuntimeBuiltin[prop.Name] = prop.Value.GetString()!;
                }
            }
        }

        // 3. workspace.library
        if (TryGetStringArray(root, "workspace", "library", out var libs))
        {
            cfg.WorkspaceLibrary.AddRange(libs);
        }

        // 4. workspace.ignoreDir
        if (TryGetStringArray(root, "workspace", "ignoreDir", out var ignores))
        {
            foreach (string ig in ignores) cfg.WorkspaceIgnoreDir.Add(ig.Trim('/', '\\'));
        }

        // 5. diagnostics.globals & diagnostics.disable（支持通过 .luarc.json 声明关闭 ERA401/ERA214 等提示）
        if (TryGetStringArray(root, "diagnostics", "globals", out var globals))
        {
            cfg.DiagnosticsGlobals.AddRange(globals);
        }

        if (TryGetStringArray(root, "diagnostics", "disable", out var disabled))
        {
            cfg.DiagnosticsDisable.AddRange(disabled);
        }

        return cfg;
    }

    /// <summary>
    /// 将当前 <c>.luarc.json</c> 配置应用到 <see cref="HostTypeCatalog"/>：
    /// 按需启用 Lua 内置库、扫描并推导 <c>workspace.library</c> 下全部 <c>.lua</c> 文件，并登记 <c>diagnostics.globals</c>。
    /// </summary>
    public void ApplyTo(HostTypeCatalog catalog, bool loadStdLib = true)
    {
        if (loadStdLib && (RuntimeBuiltin.Count > 0 || RuntimeVersion.HasValue))
        {
            LuaStdLibCatalog.Install(
                catalog,
                RuntimeVersion ?? LuaTarget.Lua54,
                RuntimeBuiltin.Count > 0 ? RuntimeBuiltin : null);
        }

        foreach (string libEntry in WorkspaceLibrary)
        {
            if (string.IsNullOrWhiteSpace(libEntry) || libEntry.StartsWith("${", StringComparison.Ordinal))
            {
                continue;
            }

            string resolved = ResolvePath(libEntry);
            if (File.Exists(resolved))
            {
                LuaAnnotationLoader.LoadFromFile(catalog, resolved);
            }
            else if (Directory.Exists(resolved))
            {
                LuaAnnotationLoader.LoadFromDirectory(catalog, resolved, WorkspaceIgnoreDir);
            }
        }

        foreach (string g in DiagnosticsGlobals)
        {
            if (!string.IsNullOrWhiteSpace(g) && !catalog.Globals.ContainsKey(g))
            {
                catalog.RegisterGlobal(g, EraType.Any);
            }
        }
    }

    /// <summary>
    /// 将 <c>.luarc.json</c> 中的 <c>diagnostics.disable</c> 同步至 <see cref="EraDiagnosticOptions"/>
    ///（例如 <c>["ERA401", "ERA214"]</c> 或 <c>["hints"]</c> 关闭全部非阻塞提示）。
    /// </summary>
    public void ApplyDiagnosticsTo(EraDiagnosticOptions options)
    {
        foreach (string item in DiagnosticsDisable)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (item.Equals("hints", StringComparison.OrdinalIgnoreCase) ||
                item.Equals("info", StringComparison.OrdinalIgnoreCase) ||
                item.Equals("all-hints", StringComparison.OrdinalIgnoreCase))
            {
                options.EnableInfoHints = false;
                options.EnableLuaCompatHints = false;
                options.EnableUnknownFieldWarnings = false;
                options.EnableLocalizationWarnings = false;
            }
            else
            {
                options.SuppressedCodes.Add(item.Trim());
            }
        }
    }

    /// <summary>
    /// 生成标准 LuaLS / EmmyLua 兼容的 <c>.luarc.json</c> 内容。
    /// </summary>
    public static string GenerateJson(
        LuaTarget target = LuaTarget.Lua52,
        IReadOnlyList<string>? libraries = null,
        IReadOnlyList<string>? globals = null,
        bool disableLuaBuiltins = true)
    {
        var obj = new Dictionary<string, object?>
        {
            ["$schema"] = "https://raw.githubusercontent.com/LuaLS/vscode-lua/master/setting/schema.json",
            ["runtime.version"] = target switch
            {
                LuaTarget.Lua51 => "Lua 5.1",
                LuaTarget.LuaJIT => "LuaJIT",
                LuaTarget.Lua52 => "Lua 5.2",
                LuaTarget.Lua53 => "Lua 5.3",
                LuaTarget.Lua54 => "Lua 5.4",
                LuaTarget.Luau => "Lua 5.1",
                _ => "Lua 5.2",
            },
            ["workspace.library"] = libraries is { Count: > 0 } ? libraries : new[] { "meta" },
            ["diagnostics.globals"] = globals is { Count: > 0 } ? globals : Array.Empty<string>(),
        };

        if (disableLuaBuiltins)
        {
            obj["runtime.builtin"] = new Dictionary<string, string>
            {
                ["basic"] = "disable",
                ["bit"] = "disable",
                ["bit32"] = "disable",
                ["builtin"] = "disable",
                ["coroutine"] = "disable",
                ["debug"] = "disable",
                ["ffi"] = "disable",
                ["io"] = "disable",
                ["jit"] = "disable",
                ["math"] = "disable",
                ["os"] = "disable",
                ["package"] = "disable",
                ["string"] = "disable",
                ["table"] = "disable",
                ["utf8"] = "disable",
            };
        }

        return JsonSerializer.Serialize(obj, WriteOptions);
    }

    private string ResolvePath(string entry) =>
        Path.IsPathRooted(entry) || string.IsNullOrWhiteSpace(BaseDirectory)
            ? Path.GetFullPath(entry)
            : Path.GetFullPath(Path.Combine(BaseDirectory, entry));

    private static bool TryGetString(JsonElement root, string section, string key, out string? value)
    {
        string flatKey = $"{section}.{key}";
        if (root.TryGetProperty(flatKey, out var flat) && flat.ValueKind == JsonValueKind.String)
        {
            value = flat.GetString();
            return true;
        }

        if (root.TryGetProperty(section, out var sec) && sec.ValueKind == JsonValueKind.Object &&
            sec.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.String)
        {
            value = nested.GetString();
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryGetObject(JsonElement root, string section, string key, out JsonElement obj)
    {
        string flatKey = $"{section}.{key}";
        if (root.TryGetProperty(flatKey, out var flat) && flat.ValueKind == JsonValueKind.Object)
        {
            obj = flat;
            return true;
        }

        if (root.TryGetProperty(section, out var sec) && sec.ValueKind == JsonValueKind.Object &&
            sec.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            obj = nested;
            return true;
        }

        obj = default;
        return false;
    }

    private static bool TryGetStringArray(JsonElement root, string section, string key, out List<string> values)
    {
        values = [];
        JsonElement arr = default;
        string flatKey = $"{section}.{key}";

        if (root.TryGetProperty(flatKey, out var flat) && flat.ValueKind == JsonValueKind.Array)
        {
            arr = flat;
        }
        else if (root.TryGetProperty(section, out var sec) && sec.ValueKind == JsonValueKind.Object &&
                 sec.TryGetProperty(key, out var nested) && nested.ValueKind == JsonValueKind.Array)
        {
            arr = nested;
        }
        else
        {
            return false;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
            {
                values.Add(s);
            }
        }

        return true;
    }
}
