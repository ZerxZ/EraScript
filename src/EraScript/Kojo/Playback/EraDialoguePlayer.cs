using EraScript.Runtime.Abstractions;

namespace EraScript.Kojo;

/// <summary>在发言回调中读取 Options。计划只保留普通 .NET 值，避免把 Lua 表带出回调。</summary>
public sealed class EraDialoguePlayer(IEraLuaBackend backend, EraKojoCatalog? catalog = null)
{
    private readonly EraDialoguePlanner _planner = new(catalog ?? EraBuiltInKojo.DefaultCatalog);

    public EraDialoguePlan Plan(string text, object? options = null) =>
        _planner.Plan(text, key => options is null ? null : backend.GetTableField(options, key));
}
