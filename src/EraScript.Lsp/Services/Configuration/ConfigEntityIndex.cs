using System.Collections.ObjectModel;
using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using Occurrence = EraScript.Lsp.Services.Configuration.ConfigFileIndex.Occurrence;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>从工作区配置 AST 建立按类型分组的实体索引。构建完毕后才发布给查询。</summary>
internal sealed record ConfigEntityIndex
{
    private Dictionary<string, ConfigEntitySet> ByKind { get; init; } = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Occurrence>> _byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ConfigEntityKey, List<Occurrence>> _byKey = [];
    private readonly Dictionary<string, IReadOnlyList<ConfigEntry>> _characters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _flagTypes = new(StringComparer.Ordinal);

    private readonly HashSet<string> _typedKinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _inferredKinds = new(StringComparer.OrdinalIgnoreCase);

    internal void RegisterInferredKinds(string path, HostTypeCatalog catalog)
    {
        if (_inferredKinds.TryGetValue(path, out var kinds)) catalog.RegisterConfigKind(kinds);
    }

    internal void IncludeCatalog(HostTypeCatalog catalog)
    {
        _typedKinds.UnionWith(catalog.CustomConfigKinds);
        foreach (var descriptor in catalog.ConfigDesugarCatalog.Descriptors.Values)
        foreach (var field in descriptor.Fields.Values)
        {
            if (field.KeyReference is { } key) _typedKinds.Add(ConfigScope.CanonicalKind(catalog, key.Kind));
            if (field.ValueReference is { } value) _typedKinds.Add(ConfigScope.CanonicalKind(catalog, value.Kind));
        }
    }

    internal IReadOnlyDictionary<string, ErcEntityInfo> Actors { get; private set; } =
        ReadOnlyDictionary<string, ErcEntityInfo>.Empty;

    // 额外实体只参与编辑器的发言人导航和候选，不替宿主注册运行时对象或改写其类型。
    internal void IndexActors(IEnumerable<string> kinds)
    {
        var actors = new Dictionary<string, ErcEntityInfo>(OfKind("chara"), StringComparer.Ordinal);
        foreach (string kind in kinds)
            foreach (var (key, actor) in OfKind(kind)) actors.TryAdd(key, actor);
        Actors = actors.AsReadOnly();
    }

    internal EraType? FlagType(string key) => _flagTypes.GetValueOrDefault(key);

    /// <summary>键、名称位置和推断作用域均未改变时，导航索引可以原样共享。</summary>
    internal ConfigEntityIndex? ReplaceValues(ConfigFileIndex? before, ConfigFileIndex? after, string[] actorKinds)
    {
        if (before is null || after is null || before.Entities.Count != after.Entities.Count ||
            !before.InferredKinds.SequenceEqual(after.InferredKinds) ||
            !before.Occurrences.SequenceEqual(after.Occurrences)) return null;

        var updated = new Dictionary<string, ConfigEntitySet>(ByKind, StringComparer.Ordinal);
        for (int i = 0; i < before.Entities.Count; i++)
        {
            var old = before.Entities[i].Info;
            var current = after.Entities[i].Info;
            if (old.Kind != current.Kind || old.Key != current.Key ||
                old.Kind is "chara" or "talent" or "flag" || actorKinds.Contains(old.Kind)) return null;
            updated[old.Kind] = updated[old.Kind].Replace(old, current);
        }

        return this with { ByKind = updated };
    }

    // 与 RegisterSymbols 对应。未编辑文件的实体共享同一对象，覆盖与撤销则会换成另一个对象。
    internal bool HasSameSymbols(ConfigEntityIndex previous)
    {
        return Unchanged("chara") && Unchanged("talent");

        bool Unchanged(string kind)
        {
            var old = previous.OfKind(kind);
            var current = OfKind(kind);
            if (old.Count != current.Count) return false;
            foreach (var (key, entity) in current)
                if (!ReferenceEquals(old.GetValueOrDefault(key), entity)) return false;
            return true;
        }
    }

    internal HashSet<string> ChangedKeyKinds(ConfigEntityIndex previous, ConfigFileIndex? before, ConfigFileIndex? after)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        CheckKeys(before, this);
        CheckKeys(after, previous);
        return kinds;

        void CheckKeys(ConfigFileIndex? file, ConfigEntityIndex other)
        {
            if (file is null) return;
            foreach (var (info, _, _) in file.Entities)
                if (!other.OfKind(info.Kind).ContainsKey(info.Key)) kinds.Add(info.Kind);
        }
    }

    internal void RegisterSymbols(HostTypeCatalog catalog)
    {
        if (catalog.NamedTypes.TryGetValue("Chara", out var character))
        {
            foreach (var (name, entries) in _characters)
                catalog.RegisterGlobal(name, catalog.BuildCharacterTypeWithExpressions(name, character, entries));
        }

        foreach (var info in OfKind("talent").Values)
            if (info.TalentDefinition is { } talent) catalog.RegisterTalent(talent);
    }

    internal IReadOnlyDictionary<string, ErcEntityInfo> OfKind(string kind) =>
        ByKind.TryGetValue(kind, out var entities) ? entities : ReadOnlyDictionary<string, ErcEntityInfo>.Empty;

    internal void Add(string path, ConfigFileIndex file)
    {
        if (file.InferredKinds.Length != 0)
        {
            _inferredKinds[path] = file.InferredKinds;
            _typedKinds.UnionWith(file.InferredKinds);
        }

        foreach (var (info, fields, flagType) in file.Entities)
        {
            if (!ByKind.TryGetValue(info.Kind, out var entries))
                ByKind[info.Kind] = entries = new();
            entries.Add(info);
            if (info.Kind == "chara") _characters[info.Key] = fields;
            if (flagType is not null) _flagTypes[info.Key] = flagType;
        }

        foreach (var occurrence in file.Occurrences)
        {
            var key = occurrence.Key;
            if (occurrence.RequiresTypedKind && !_typedKinds.Contains(key.Kind)) continue;
            if (!_byFile.TryGetValue(path, out var occurrences)) _byFile[path] = occurrences = [];
            if (!_byKey.TryGetValue(key, out var references)) _byKey[key] = references = [];
            occurrences.Add(occurrence);
            references.Add(occurrence);
        }
    }

    internal IEnumerable<EraDiagnostic> Diagnostics(AnalyzedDocument document)
    {
        if (document.CompileResult.Ast is not { FileKind: EraFileKind.Config } ast) return [];
        var catalog = document.Catalog;
        var references = new EraConfigReferences(catalog, kind =>
            OfKind(kind).Keys.Concat(catalog.GetConfigKeys(kind)).ToHashSet(StringComparer.Ordinal));
        return references.Validate(ast, [], null);
    }

    internal ConfigEntityKey? At(string filePath, LspPosition position)
    {
        if (!_byFile.TryGetValue(filePath, out var occurrences)) return null;
        foreach (var occurrence in occurrences)
        {
            var range = occurrence.Location.Range;
            if (range.Start.Line == position.Line && position.Character >= range.Start.Character &&
                position.Character <= range.End.Character) return occurrence.Key;
        }

        return null;
    }

    internal LspLocation? Definition(ConfigEntityKey key) =>
        _byKey.GetValueOrDefault(key)?.LastOrDefault(o => o.Declaration)?.Location;

    internal IReadOnlyList<LspLocation> References(ConfigEntityKey key, bool includeDeclaration) =>
        _byKey.TryGetValue(key, out var occurrences)
            ? occurrences.Where(o => includeDeclaration || !o.Declaration).Select(o => o.Location).ToArray() : [];
}
