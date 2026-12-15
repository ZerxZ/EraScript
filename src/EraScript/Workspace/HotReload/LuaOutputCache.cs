using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EraScript.CodeGen;
using EraScript.Diagnostics;

namespace EraScript.Workspace.HotReload;

/// <summary>磁盘只缓存 Lua 和完整源位置。类型、诊断、翻译与导出始终来自本次分析。</summary>
internal sealed class LuaOutputCache
{
    private sealed record CachedMap(string SourceFile, Dictionary<int, SourceSpan> Lines,
        Dictionary<string, string> Identifiers, string LuaHash);

    private readonly string _directory;

    public LuaOutputCache(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string SourceHash(string path, string source) => Hash($"{path.Length}:{path}{source}");

    public static string Key(string path, IEnumerable<string> inputs, Func<string, string> sourceHash,
        EraEmitOptions options, long catalogVersion)
    {
        // 包括根节点身份，避免循环依赖或 partial 的多个文件共享同一份 Lua。
        var input = new StringBuilder($"v3|{options}|{catalogVersion}|{sourceHash(path)}|");
        foreach (var file in inputs.Order(StringComparer.OrdinalIgnoreCase)) input.Append(sourceHash(file));
        return Hash(input.ToString());
    }

    public bool TryRead(string key, string path, [NotNullWhen(true)] out string? lua, [NotNullWhen(true)] out EraSourceMap? map)
    {
        lua = null;
        map = null;
        string luaPath = Path.Combine(_directory, key + ".lua");
        string mapPath = Path.Combine(_directory, key + ".map.json");
        if (!File.Exists(luaPath) || !File.Exists(mapPath)) return false;
        try
        {
            var data = JsonSerializer.Deserialize<CachedMap>(File.ReadAllText(mapPath));
            if (data?.SourceFile != path || data.Lines is null || data.Identifiers is null) return false;
            var text = File.ReadAllText(luaPath);
            if (Hash(text) != data.LuaHash) return false;
            var result = new EraSourceMap(path);
            foreach (var (line, span) in data.Lines) result.AddMapping(line, span);
            foreach (var (identifier, original) in data.Identifiers) result.AddIdentifierMapping(identifier, original);
            map = result;
            lua = text;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public void Write(string key, EraCompileResult result)
    {
        var map = result.SourceMap;
        var data = new CachedMap(map.FilePath, new(map.LineMappings), new(map.IdentifierMappings), Hash(result.LuaCode));
        try
        {
            File.WriteAllText(Path.Combine(_directory, key + ".lua"), result.LuaCode);
            File.WriteAllText(Path.Combine(_directory, key + ".map.json"), JsonSerializer.Serialize(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存不可写时仍然返回内存中的编译结果。
        }
    }
}
