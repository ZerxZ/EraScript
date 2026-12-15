using EraScript.Ast;
using EraScript.Config;
using EraScript.Workspace.Dependencies;

namespace EraScript.Workspace.Configuration;

/// <summary>按声明顺序计算默认值。目录继承只取每层新增的值，显式 includes 则带入目标文件的全部默认值。</summary>
internal sealed class ConfigDefaults(bool autoInclude)
{
    private sealed record FileDefaults(List<ConfigEntry> All, List<ConfigEntry> Local, bool Reset);

    private readonly Dictionary<string, FileDefaults> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> KnownPaths => _files.Where(pair => pair.Value.All.Count > 0).Select(pair => pair.Key);

    public IReadOnlyList<ConfigEntry> Process(EraScriptFile file, Action<ConfigDecl, IReadOnlyList<ConfigEntry>> register)
    {
        bool reset = SourcePaths.HasResetInheritedDefaults(file);
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inherited = new List<ConfigEntry>();
        var local = new List<ConfigEntry>();

        if (autoInclude && !reset)
            CollectAncestors(file.FilePath, included, inherited);
        CollectIncludes(file, included, inherited, local);

        // 只把进入文件时的快照交给校验与发射，它们会自行遍历当前文件中的 defaults。
        var visible = new List<ConfigEntry>(inherited);
        foreach (var declaration in file.Declarations)
        {
            switch (declaration)
            {
                case DefaultsDecl defaults:
                    EraConfigValues.AppendDefaults(visible, defaults);
                    EraConfigValues.AppendDefaults(local, defaults);
                    break;
                case ConfigDecl entity:
                    register(entity, visible);
                    break;
            }
        }

        if (reset || visible.Count > 0 || local.Count > 0)
        {
            _paths.Add(file.FilePath);
            _files[file.FilePath] = new FileDefaults(visible, local, reset);
        }

        return inherited;
    }

    private void CollectAncestors(string path, HashSet<string> included, List<ConfigEntry> inherited)
    {
        foreach (string ancestor in SourcePaths.FindAncestorAutoDefaultPaths(path, _paths))
        {
            var defaults = _files[ancestor];
            if (defaults.Reset) inherited.Clear();
            if (included.Add(ancestor)) inherited.AddRange(defaults.Local);
        }
    }

    private void CollectIncludes(EraScriptFile file, HashSet<string> included,
        List<ConfigEntry> inherited, List<ConfigEntry> local)
    {
        foreach (var include in file.Declarations.OfType<IncludeDecl>())
        {
            var path = SourcePaths.Resolve(file.FilePath, include.Path, _paths);
            if (path is null || !included.Add(path)) continue;

            var entries = _files[path].All;
            inherited.AddRange(entries);
            local.AddRange(entries);
        }
    }
}
