using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Workspace.Configuration;

/// <summary>目录登记完成后检查重名、重复数值 ID 和悬空引用。只读取目录，所有错误归属到原声明。</summary>
internal sealed class ConfigIntegrityValidator(HostTypeCatalog catalog, BatchDiagnostics diagnostics)
{
    private readonly Dictionary<(string Kind, string Key), string> _keyOwners = [];
    private readonly Dictionary<(string Kind, int Id), string> _idOwners = [];

    public void Validate(IEnumerable<EraScriptFile> files,
        IReadOnlyDictionary<string, IReadOnlyList<ConfigEntry>> inherited,
        IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>> bases)
    {
        var references = new EraConfigReferences(catalog, catalog.GetConfigKeys);
        foreach (var file in files)
        {
            foreach (var entity in file.Declarations.OfType<ConfigDecl>())
                CheckEntity(entity, file.FilePath);
            foreach (var issue in references.Validate(file, inherited[file.FilePath], bases))
                diagnostics.Report(issue);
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
    }

    private void CheckBase(ConfigDecl entity, string parent, SourceSpan span)
    {
        if (catalog.GetConfigKeys(entity.Kind.ToLowerInvariant()).Contains(parent)) return;
        // 重复实体可能未进入继承索引。只补报索引未覆盖的位置。
        if (diagnostics.For(span.FilePath).Any(d => d.Code == "ERA229" && d.Span == span)) return;

        Error("ERA229", $"配置实体 {entity.Kind}(\"{entity.Key}\") 继承了不存在的基类 {entity.Kind}(\"{parent}\")。", span);
    }

    private void Error(string code, string message, SourceSpan span) =>
        diagnostics.Report(new EraDiagnostic(code, DiagnosticSeverity.Error, message, span));
}
