using EraScript.CodeGen;
using EraScript.Packaging;

namespace EraScript.Runtime;

/// <summary>跟踪当前执行的文件及其所属包。嵌套导入退出时恢复调用方，即使被导入的模块抛出异常。</summary>
internal sealed class RuntimeSources
{
    private readonly Dictionary<string, EraSourceMap> _maps = new(StringComparer.Ordinal);
    internal string? CurrentFile { get; private set; }
    internal EraBundle? CurrentBundle { get; private set; }

    internal Scope Enter(string file, EraSourceMap? map, EraBundle? bundle = null)
    {
        var scope = new Scope(this, CurrentFile, CurrentBundle);
        if (map != null) _maps[file] = map;
        CurrentFile = file;
        CurrentBundle = bundle;
        return scope;
    }

    internal readonly struct Scope(RuntimeSources sources, string? file, EraBundle? bundle) : IDisposable
    {
        public void Dispose()
        {
            sources.CurrentFile = file;
            sources.CurrentBundle = bundle;
        }
    }

    internal string MapError(string file, string raw)
    {
        string mapped = raw;
        foreach (var map in _maps.Values)
            mapped = map.RewriteErrorMessage(mapped, allowGenericChunk: false);

        // 没有明确文件名的 chunk:line 只能交给出错时的当前文件。
        return mapped == raw && _maps.TryGetValue(file, out var current)
            ? current.RewriteErrorMessage(raw, allowGenericChunk: true) : mapped;
    }
}
