using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Runtime;

/// <summary>
/// <see cref="EraEngine"/> 与 <c>EraRuntime</c> 共享的单一真源辅助逻辑，消除跨运行时实现重复。
/// </summary>
public static class EraRuntimeHelpers
{
    public static string EnsureExtension(string filePath, string extension) =>
        Path.GetExtension(filePath).Equals(extension, StringComparison.OrdinalIgnoreCase)
            ? filePath
            : $"{filePath}{extension}";

    /// <summary>
    /// 若该角色尚未登记专属强类型（如来自 <c>.erc</c> 的含专属表情白名单 <c>Chara&lt;key&gt;</c>），
    /// 则将其注册为内置 <c>Chara</c> 全局变量；已存在专属角色 Schema 时保留不覆写。
    /// </summary>
    public static void RegisterCharacterTypeIfMissing(HostTypeCatalog catalog, string name)
    {
        bool alreadyHasCharaSchema = catalog.Globals.TryGetValue(name, out var existing) &&
                                     existing is HostObjectType { IsCharacter: true };
        if (!alreadyHasCharaSchema && catalog.NamedTypes.TryGetValue("Chara", out var charaType))
        {
            catalog.RegisterGlobal(name, charaType);
        }
    }

    public static void SuppressHints(EraCompiler compiler, string[] codes)
    {
        if (codes.Length == 0)
        {
            compiler.DiagnosticOptions = EraDiagnosticOptions.Quiet();
            return;
        }

        foreach (string code in codes)
        {
            if (!string.IsNullOrWhiteSpace(code))
            {
                compiler.DiagnosticOptions.SuppressedCodes.Add(code.Trim());
            }
        }
    }

    public static string RewriteErrorMessage(
        string message,
        IReadOnlyDictionary<string, EraSourceMap> sourceMaps,
        string? preferredPath = null)
    {
        string result = message;
        if (preferredPath is not null && sourceMaps.TryGetValue(preferredPath, out var prefMap))
        {
            result = prefMap.RewriteErrorMessage(result);
        }

        foreach (var kv in sourceMaps)
        {
            if (preferredPath is not null && string.Equals(kv.Key, preferredPath, StringComparison.Ordinal))
            {
                continue;
            }

            result = kv.Value.RewriteErrorMessage(result);
        }

        return result;
    }
}
