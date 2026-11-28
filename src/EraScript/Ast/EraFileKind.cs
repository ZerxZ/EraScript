namespace EraScript.Ast;

/// <summary>
/// EraScript 三层源码文件角色划分：
/// <list type="bullet">
///   <item><description><see cref="Config"/>（<c>.erc</c>）：角色与静态配置定义文件（纯声明式数据，禁止混入运行期口上与复杂控制流）。</description></item>
///   <item><description><see cref="Kojo"/>（<c>.erk</c>）：角色口上、对话演出与事件钩子文件（禁止声明静态配置块，支持按目录自动绑定角色与 ParaTranz 上下文）。</description></item>
///   <item><description><see cref="Script"/>（<c>.ers</c>）：通用逻辑脚本、可复用泛型库模块与 <c>build.ers</c> 元编程构建脚本。</description></item>
/// </list>
/// </summary>
public enum EraFileKind
{
    Script,
    Config,
    Kojo,
}

public static class EraFileKindExtensions
{
    public static readonly string[] AllExtensions = [".erc", ".erk", ".ers"];

    public static EraFileKind FromFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return EraFileKind.Script;
        string ext = Path.GetExtension(filePath);
        return ext.ToLowerInvariant() switch
        {
            ".erc" => EraFileKind.Config,
            ".erk" => EraFileKind.Kojo,
            _ => EraFileKind.Script,
        };
    }

    public static string GetExtension(this EraFileKind kind) => kind switch
    {
        EraFileKind.Config => ".erc",
        EraFileKind.Kojo => ".erk",
        _ => ".ers",
    };

    public static bool IsSupportedExtension(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        string ext = Path.GetExtension(filePath);
        return ext.Equals(".erc", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".erk", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ers", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 按约定路径推导 <c>.erk</c> 口上文件自动绑定的角色 Key：
    /// <list type="bullet">
    ///   <item><description><c>kojo/dark_magician_girl/daily_talk.erk</c> → <c>"dark_magician_girl"</c></description></item>
    ///   <item><description><c>kojo/dmg.erk</c> → <c>"dmg"</c></description></item>
    ///   <item><description><c>dmg/daily.erk</c>（直接扫描 <c>kojo/</c> 目录时的相对路径）→ <c>"dmg"</c></description></item>
    /// </list>
    /// 非 <c>.erk</c> 或无目录前缀的裸文件名（如 <c>daily.erk</c>）返回 <c>null</c>。
    /// </summary>
    public static string? InferKojoCharacterKey(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || FromFilePath(filePath) != EraFileKind.Kojo)
        {
            return null;
        }

        string normalized = filePath.Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (!parts[i].Equals("kojo", StringComparison.OrdinalIgnoreCase)) continue;

            // kojo/<chara_key>/<file>.erk
            if (i + 2 < parts.Length)
            {
                return parts[i + 1];
            }

            // kojo/<chara_key>.erk
            if (i + 1 < parts.Length)
            {
                string stem = Path.GetFileNameWithoutExtension(parts[i + 1]);
                int dot = stem.IndexOf('.');
                return dot > 0 ? stem[..dot] : stem;
            }
        }

        // 相对路径 <chara_key>/<file>.erk（例如 AddKojoDirectory("kojo") 后得到的 dmg/daily.erk）
        if (parts.Length >= 2)
        {
            string parent = parts[^2];
            if (!string.IsNullOrWhiteSpace(parent) && parent != "." && parent != "..")
            {
                return parent;
            }
        }

        return null;
    }
}
