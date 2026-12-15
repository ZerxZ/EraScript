using EraScript.Ast;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.Build;

internal sealed record BuildInput(string VirtualPath, string Source, EraFileKind FileKind, string? BaseRelativePath = null);

/// <summary>管理工作台的待编译输入。同一路径只接收一次，生成文件和手写文件共用同一份记录。</summary>
internal sealed class BuildQueue
{
    private readonly HashSet<string> _accepted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<EraFileKind, List<BuildInput>> _pending = [];

    public bool HasConfigsOrScripts =>
        _pending.ContainsKey(EraFileKind.Config) || _pending.ContainsKey(EraFileKind.Script);

    public void Enqueue(string virtualPath, string source, string? baseRelativePath = null)
    {
        string path = virtualPath.Replace('\\', '/');
        if (!_accepted.Add(path)) return;

        var kind = EraFileKindExtensions.FromFilePath(path);
        if (!_pending.TryGetValue(kind, out var layer))
        {
            layer = [];
            _pending.Add(kind, layer);
        }

        layer.Add(new BuildInput(path, source, kind, baseRelativePath?.Replace('\\', '/')));
    }

    // 当前脚本批次还没有合并 partial，生成的脚本可以直接加入。其余输入仍遵循分层顺序。
    public BuildInput? AcceptGenerated(EraGeneratedSource source)
    {
        if (source.FileKind != EraFileKind.Script)
        {
            Enqueue(source.VirtualPath, source.Source);
            return null;
        }

        return _accepted.Add(source.VirtualPath)
            ? new BuildInput(source.VirtualPath, source.Source, source.FileKind)
            : null;
    }

    public IReadOnlyList<BuildInput> TakeNextLayer()
    {
        if (_pending.Count == 0) return [];

        // 先取出整层。回调中同层的新输入会进入下一批次。
        var kind = _pending.Keys.MinBy(CompilationOrder.Layer);
        var inputs = _pending[kind];
        _pending.Remove(kind);
        return inputs;
    }
}
