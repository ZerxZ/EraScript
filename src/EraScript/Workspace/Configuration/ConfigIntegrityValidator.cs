using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Workspace.Configuration;

/// <summary>目录登记完成后检查重名、重复数值 ID 和悬空引用。只读取目录，所有错误归属到原声明。</summary>
internal sealed class ConfigIntegrityValidator(HostTypeCatalog catalog, BatchDiagnostics diagnostics)
{
    private readonly Dictionary<(string Kind, string Key), string> _keyOwners = [];
    private readonly Dictionary<(string Kind, int Id), string> _idOwners = [];
    private readonly IReadOnlySet<string> _characters = catalog.GetConfigKeys("chara");
    private readonly IReadOnlySet<string> _locations = catalog.GetConfigKeys("location");

    public void Validate(IEnumerable<EraScriptFile> files)
    {
        foreach (var file in files)
        {
            foreach (var declaration in file.Declarations)
            {
                switch (declaration)
                {
                    case DefaultsDecl defaults:
                        CheckReferences("defaults", defaults.Entries);
                        break;
                    case ConfigDecl entity:
                        CheckEntity(entity, file.FilePath);
                        break;
                }
            }
        }
    }

    private void CheckEntity(ConfigDecl entity, string path)
    {
        string kind = entity.Kind.ToLowerInvariant();
        string owner = $"{entity.Kind}(\"{entity.Key}\")";
        if (!string.IsNullOrWhiteSpace(entity.Key) && !_keyOwners.TryAdd((kind, entity.Key), path))
        {
            string firstPath = _keyOwners[(kind, entity.Key)];
            Error("ERA228", $"重复声明的配置实体 {owner}（已在 '{firstPath}' 中定义）。", entity.Span);
        }

        foreach (var entry in entity.Entries)
        {
            if (entry.Key == "extends" && entry.Value is StringLiteralExpr parent)
                CheckBase(entity, parent.Value, entry.Span);
            if (entry.Key != "id" || !HostTypeCatalog.TryReadConstInt(entry.Value, out int id)) continue;

            if (!_idOwners.TryAdd((kind, id), $"{owner}@{path}"))
            {
                string firstOwner = _idOwners[(kind, id)];
                Error("ERA228", $"重复的 {entity.Kind} 数值 ID ({id})（已在 '{firstOwner}' 中占用）。", entry.Span);
            }
        }

        CheckReferences(owner, entity.Entries);
    }

    private void CheckBase(ConfigDecl entity, string parent, SourceSpan span)
    {
        if (catalog.GetConfigKeys(entity.Kind.ToLowerInvariant()).Contains(parent)) return;
        // 重复实体可能未进入继承索引。只补报索引未覆盖的位置。
        if (diagnostics.For(span.FilePath).Any(d => d.Code == "ERA229" && d.Span == span)) return;

        Error("ERA229", $"配置实体 {entity.Kind}(\"{entity.Key}\") 继承了不存在的基类 {entity.Kind}(\"{parent}\")。", span);
    }

    private void CheckReferences(string owner, IReadOnlyList<ConfigEntry> entries)
    {
        foreach (var entry in entries)
        {
            switch (entry.Key, entry.Value)
            {
                case ("relations" or "add_relations", ObjectLiteralExpr relations) when _characters.Count > 0:
                    foreach (var relation in relations.Entries)
                    {
                        if (relation.IsSpread || string.IsNullOrWhiteSpace(relation.Key)) continue;
                        if (!_characters.Contains(relation.Key))
                            Error("ERA229", $"{owner} 的 relations 引用了未声明的角色 '{relation.Key}'。", relation.Span);
                    }
                    break;
                case ("schedule" or "add_schedule", ObjectLiteralExpr schedule):
                    foreach (var slot in schedule.Entries)
                        if (!slot.IsSpread) CheckLocation(owner, "schedule", slot.Value, slot.Span);
                    break;
                case ("connections" or "add_connections", ArrayLiteralExpr connections):
                    foreach (var link in connections.Elements)
                        if (!link.IsSpread) CheckLocation(owner, "connections", link.Expression, link.Expression.Span);
                    break;
            }
        }
    }

    private void CheckLocation(string owner, string field, EraExpr expression, SourceSpan span)
    {
        if (_locations.Count == 0 || expression is not StringLiteralExpr location) return;
        if (!_locations.Contains(location.Value))
            Error("ERA229", $"{owner} 的 {field} 引用了未声明的地点 '{location.Value}'。", span);
    }

    private void Error(string code, string message, SourceSpan span) =>
        diagnostics.Report(new EraDiagnostic(code, DiagnosticSeverity.Error, message, span));
}
