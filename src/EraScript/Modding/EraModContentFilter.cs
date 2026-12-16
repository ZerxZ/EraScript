using EraScript.Kojo;

namespace EraScript.Modding;

internal static class EraModContentFilter
{
    // 仅传播本次被过滤的必选依赖。原本缺失的依赖仍交给加载顺序解析器报告 ERA230。
    internal static IReadOnlyList<EraModPackage> ExcludeDisabled(List<EraModPackage> active, EraEventFilter? filter)
    {
        if (filter is null) return [];
        var excluded = new List<EraModPackage>();
        var removedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool ShouldExclude(EraModPackage package) =>
            !filter.Allows(package.Manifest.EventTags) ||
            package.Manifest.Dependencies.Any(d => !d.Optional && removedIds.Contains(d.ModId));

        while (true)
        {
            int start = excluded.Count;
            active.RemoveAll(package =>
            {
                if (!ShouldExclude(package)) return false;
                excluded.Add(package);
                return true;
            });
            if (start == excluded.Count) break;
            removedIds.UnionWith(excluded.Skip(start).Select(m => m.Manifest.Id));
            // 同 ID 还有可用副本时，依赖方仍然可以加载。
            removedIds.ExceptWith(active.Select(m => m.Manifest.Id));
        }
        return excluded.AsReadOnly();
    }
}
