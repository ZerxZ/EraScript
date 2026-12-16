using EraScript.Ast;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.HotReload;

/// <summary>缓存上次排序结果。比较合并前的源码，防止分部声明在合并后消失而被误判为普通正文。</summary>
internal sealed class ReloadLayout
{
    private readonly Dictionary<string, (ParsedSource Original, int Position)> _slots;
    private readonly ConfigValueEdits _configEdits;
    public SourceBatch Batch { get; private set; }

    public ReloadLayout(IReadOnlyList<ParsedSource> sources, SourceBatch batch, ConfigValueEdits configEdits)
    {
        _configEdits = configEdits;
        _slots = sources.ToDictionary(file => file.Path, file => (file, 0), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < batch.Ordered.Count; i++)
        {
            string path = batch.Ordered[i].Path;
            _slots[path] = (_slots[path].Original, i);
        }
        Batch = batch;
    }

    public bool TryUpdate(IReadOnlyList<ParsedSource> sources)
    {
        // 诊断可能附着在未编辑文件上，必须重新判断跨文件错误和位置。
        if (sources.Count != _slots.Count || !Batch.Diagnostics.IsEmpty) return false;
        List<(ParsedSource File, int Position)>? edits = null;
        foreach (var file in sources)
        {
            // 路径查找忽略大小写，但显式改名必须更新导入绑定和源位置。
            if (!_slots.TryGetValue(file.Path, out var slot) || slot.Original.Path != file.Path) return false;
            if (ReferenceEquals(file, slot.Original)) continue;
            if (!IsBodyEdit(slot.Original, file)) return false;
            (edits ??= []).Add((file, slot.Position));
        }

        if (edits is null) return true;
        // 全部通过后再替换，避免批量编辑中途回退时污染上一次的依赖图。
        var ordered = Batch.Ordered.ToArray();
        foreach (var (file, position) in edits)
        {
            _slots[file.Path] = (file, position);
            ordered[position] = file;
        }
        Batch = Batch with { Ordered = ordered };
        return true;
    }

    public bool Contains(string path) => _slots.ContainsKey(path);

    private bool IsBodyEdit(ParsedSource before, ParsedSource after)
    {
        if (!before.IsValid || !after.IsValid) return false;
        if (after.Kind == EraFileKind.Config) return _configEdits.CanReuseIndex(before.Ast, after.Ast);
        if (AffectsOtherDeclarations(before.Ast) || AffectsOtherDeclarations(after.Ast)) return false;
        return References(before.Ast).SequenceEqual(References(after.Ast));
    }

    private static bool AffectsOtherDeclarations(EraScriptFile file) => file.Declarations.Any(declaration =>
        declaration is ClassDecl or InterfaceDecl or EnumDecl or KojoStateDecl);

    private static IEnumerable<(bool Import, string Path)> References(EraScriptFile file)
    {
        foreach (var declaration in file.Declarations)
            if (ModuleReferences.Specifier(declaration) is { } path)
                yield return (declaration is ImportDecl, path);
    }
}
