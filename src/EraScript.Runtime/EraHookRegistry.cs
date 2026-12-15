using EraScript.Kojo;
using Lua;

namespace EraScript.Runtime;

/// <summary>
/// 通过 C# 风格特性（如 <c>[Talk(priority: 250, once: true)]</c>、<c>[Duel("summon")]</c>）注册的钩子条目。
/// </summary>
public sealed class EraHookEntry
{
    public required string AttributeName { get; init; }
    public required string FunctionName { get; init; }
    public required int Priority { get; init; }
    public required bool Once { get; init; }
    public required IReadOnlyDictionary<string, LuaValue> NamedArgs { get; init; }
    public required IReadOnlyList<LuaValue> PositionalArgs { get; init; }
    public required LuaFunction Handler { get; init; }
    public string? EventId { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? SourceFile { get; init; }
    public bool HasFired { get; internal set; }
}

/// <summary>
/// 钩子注册与按优先级（降序）调度中心。
/// 借鉴 ChibiRuby 与 YueEventBus 的高内聚解耦事件机制。
/// </summary>
public sealed class EraHookRegistry
{
    private readonly Dictionary<string, List<EraHookEntry>> _hooks = new(StringComparer.Ordinal);
    public EraEventFilter EventFilter { get; } = new();

    public void Register(string attributeName, string functionName, LuaTable? argsTable, LuaFunction handler, string? sourceFile = null)
    {
        int priority = 0;
        bool once = false;
        var named = new Dictionary<string, LuaValue>(StringComparer.Ordinal);
        var positional = new List<LuaValue>();

        if (argsTable is not null)
        {
            // 先按 1-based 顺序提取位置参数
            int arrLen = argsTable.ArrayLength;
            for (int i = 1; i <= arrLen; i++)
            {
                positional.Add(argsTable[i]);
            }

            // 再提取命名参数
            foreach (var kv in argsTable)
            {
                if (kv.Key.TryRead<string>(out var keyStr))
                {
                    named[keyStr] = kv.Value;
                    if (keyStr == "priority" && kv.Value.TryRead<double>(out var p))
                    {
                        priority = (int)p;
                    }
                    else if (keyStr == "once" && kv.Value.TryRead<bool>(out var o))
                    {
                        once = o;
                    }
                }
            }
        }

        if (!_hooks.TryGetValue(attributeName, out var list))
        {
            list = [];
            _hooks[attributeName] = list;
        }

        var id = named.GetValueOrDefault("event_id", positional.FirstOrDefault());
        list.Add(new EraHookEntry
        {
            AttributeName = attributeName,
            FunctionName = functionName,
            Priority = priority,
            Once = once,
            NamedArgs = named,
            PositionalArgs = positional,
            EventId = attributeName == "Event" && id.TryRead<string>(out var eventId) ? eventId : null,
            Tags = ReadTags(named),
            Handler = handler,
            SourceFile = sourceFile,
        });

        // 稳定按优先级降序排序（高优先级先执行）
        list.Sort((a, b) => b.Priority.CompareTo(a.Priority));
    }

    public IReadOnlyList<EraHookEntry> GetHooks(string attributeName) =>
        _hooks.TryGetValue(attributeName, out var list) ? list : [];

    private static IReadOnlyList<string> ReadTags(Dictionary<string, LuaValue> named)
    {
        if (!named.TryGetValue("tags", out var value) || !value.TryRead<LuaTable>(out var table)) return [];
        var tags = new List<string>();
        for (int i = 1; i <= table.ArrayLength; i++)
            if (table[i].TryRead<string>(out var tag)) tags.Add(tag);
        return tags.AsReadOnly();
    }

    private bool Eligible(EraHookEntry entry) =>
        !(entry.Once && entry.HasFired) && EventFilter.Allows(entry.Tags);

    /// <summary>供宿主在随机抽选前取候选，不会消耗一次性事件。</summary>
    public IReadOnlyList<EraHookEntry> GetEligibleHooks(string attributeName) =>
        GetHooks(attributeName).Where(Eligible).ToArray();

    /// <summary>
    /// 按优先级依次触发匹配的钩子（自动处理 <c>once: true</c>）。
    /// 当某个钩子返回 <c>true</c>（含 .erk 段落自然结束）且 <paramref name="stopOnHandled"/> 为真时停止后续调度。
    /// </summary>
    public async ValueTask<int> InvokeAsync(
        LuaState state,
        string attributeName,
        LuaValue[]? args = null,
        Func<EraHookEntry, bool>? predicate = null,
        bool stopOnHandled = false,
        CancellationToken ct = default)
    {
        if (!_hooks.TryGetValue(attributeName, out var list) || list.Count == 0)
        {
            return 0;
        }

        int invoked = 0;
        var snapshot = list.ToArray();
        var callArgs = args ?? [];

        foreach (var entry in snapshot)
        {
            if (!Eligible(entry)) continue;
            if (predicate is not null && !predicate(entry)) continue;

            entry.HasFired = true;
            invoked++;

            var results = await state.CallAsync(entry.Handler, callArgs, ct);
            if (stopOnHandled && results.Length > 0 && results[0].TryRead<bool>(out var handled) && handled)
            {
                break;
            }
        }

        return invoked;
    }

    public void Clear() => _hooks.Clear();

    /// <summary>
    /// 移除由指定源文件注册的全部钩子（供热重载按文件无痕替换钩子使用），返回实际移除条数。
    /// </summary>
    public int UnregisterBySourceFile(string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(sourceFile)) return 0;
        int removed = 0;
        foreach (var list in _hooks.Values)
        {
            removed += list.RemoveAll(e => string.Equals(e.SourceFile, sourceFile, StringComparison.OrdinalIgnoreCase));
        }

        return removed;
    }
}
