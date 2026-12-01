using System.Text.RegularExpressions;
using EraScript.Diagnostics;

namespace EraScript.CodeGen;

/// <summary>
/// 记录编译后的 Lua 行号到原始 <c>.ers</c> 源文件位置，以及 Unicode 混淆标识符到原始符号名的双向映射表，
/// 用于运行期报错栈还原与 DAP/LSP 调试。
/// </summary>
public sealed partial class EraSourceMap
{
    private readonly Dictionary<int, SourceSpan> _luaLineToSpan = [];
    private readonly Dictionary<string, string> _mangledToOriginalIdent = new(StringComparer.Ordinal);

    public string FilePath { get; }
    public IReadOnlyDictionary<int, SourceSpan> LineMappings => _luaLineToSpan;
    public IReadOnlyDictionary<string, string> IdentifierMappings => _mangledToOriginalIdent;

    public EraSourceMap(string filePath)
    {
        FilePath = filePath;
    }

    public void AddMapping(int luaLine, SourceSpan eraSpan)
    {
        _luaLineToSpan[luaLine] = eraSpan;
    }

    public void AddIdentifierMapping(string mangledLuaIdent, string originalIdent)
    {
        if (!string.IsNullOrEmpty(mangledLuaIdent) && !string.IsNullOrEmpty(originalIdent))
        {
            _mangledToOriginalIdent[mangledLuaIdent] = originalIdent;
        }
    }

    public string? TryDemangleIdentifier(string mangledLuaIdent) =>
        _mangledToOriginalIdent.TryGetValue(mangledLuaIdent, out var orig) ? orig : null;

    public SourceSpan? Resolve(int luaLine)
    {
        if (_luaLineToSpan.TryGetValue(luaLine, out var exact)) return exact;
        for (int probe = luaLine - 1; probe >= 1; probe--)
        {
            if (_luaLineToSpan.TryGetValue(probe, out var nearest)) return nearest;
        }

        return null;
    }

    public string RewriteErrorMessage(string luaError, bool allowGenericChunk = true)
    {
        // 1. 先精准匹配当前文件路径（支持 file.ers:4 与 [string "file.ers"]:4 两种 Lua VM 格式）
        string escapedPath = Regex.Escape(FilePath);
        string result = Regex.Replace(luaError, $@"(?:\[string\s+""{escapedPath}""\]|{escapedPath}):(\d+)", m =>
        {
            if (int.TryParse(m.Groups[1].Value, out int luaLine) && Resolve(luaLine) is { } span)
            {
                return $"{span.FilePath}:{span.Line}:{span.Column}";
            }

            return m.Value;
        });

        if (allowGenericChunk && result == luaError)
        {
            // 2. 回落匹配 Lua VM 的通用 chunk / [string "..."] 行号格式
            result = GenericChunkLineRegex().Replace(result, m =>
            {
                if (int.TryParse(m.Groups[1].Value, out int luaLine) && Resolve(luaLine) is { } span)
                {
                    return $"{span.FilePath}:{span.Line}:{span.Column}";
                }

                return m.Value;
            });
        }

        // 3. 反向还原所有被混淆的 Unicode 标识符（_u_xxxx -> 原始中文/Unicode 标识符）
        if (_mangledToOriginalIdent.Count > 0 && result.Contains("_u_", StringComparison.Ordinal))
        {
            result = MangledIdentRegex().Replace(result, m =>
                _mangledToOriginalIdent.TryGetValue(m.Value, out string? orig) ? orig : m.Value);
        }

        return result;
    }

    [GeneratedRegex(@"(?:chunk|\[string [^\]]+\]|[^:\s]+\.lua):(\d+)", RegexOptions.Compiled)]
    private static partial Regex GenericChunkLineRegex();

    [GeneratedRegex(@"_u_[0-9A-Za-z_]+", RegexOptions.Compiled)]
    private static partial Regex MangledIdentRegex();
}
