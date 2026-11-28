using System.Text.RegularExpressions;
using EraScript.Diagnostics;

namespace EraScript.CodeGen;

/// <summary>
/// 记录编译后的 Lua 行号到原始 <c>.ers</c> 源文件位置的映射表，
/// 用于运行期报错栈还原与未来的 DAP 断点调试。
/// </summary>
public sealed partial class EraSourceMap
{
    private readonly Dictionary<int, SourceSpan> _luaLineToSpan = [];

    public string FilePath { get; }

    public EraSourceMap(string filePath)
    {
        FilePath = filePath;
    }

    public void AddMapping(int luaLine, SourceSpan eraSpan)
    {
        _luaLineToSpan[luaLine] = eraSpan;
    }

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
        // 先精准匹配当前文件路径（如 buggy_script.ers:4）
        string escapedPath = Regex.Escape(FilePath);
        string result = Regex.Replace(luaError, $@"{escapedPath}:(\d+)", m =>
        {
            if (int.TryParse(m.Groups[1].Value, out int luaLine) && Resolve(luaLine) is { } span)
            {
                return $"{span.FilePath}:{span.Line}:{span.Column}";
            }

            return m.Value;
        });

        if (!allowGenericChunk || result != luaError)
        {
            return result;
        }

        // 再回落匹配 Lua VM 的通用 chunk / [string "..."] 行号格式
        return GenericChunkLineRegex().Replace(result, m =>
        {
            if (int.TryParse(m.Groups[1].Value, out int luaLine) && Resolve(luaLine) is { } span)
            {
                return $"{span.FilePath}:{span.Line}:{span.Column}";
            }

            return m.Value;
        });
    }

    [GeneratedRegex(@"(?:chunk|\[string [^\]]+\]|[^:\s]+\.lua):(\d+)", RegexOptions.Compiled)]
    private static partial Regex GenericChunkLineRegex();
}
