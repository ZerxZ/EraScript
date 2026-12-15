namespace EraScript.Semantics;

/// <summary>单文件分析实际查找过的目录项。保留未命中的名称，以便后续新增声明时重新绑定。</summary>
internal sealed class CatalogReads
{
    public HashSet<string> Globals { get; } = new(StringComparer.Ordinal);
    public bool UsesTalents { get; set; }
    public bool UsesFlags { get; set; }
}
