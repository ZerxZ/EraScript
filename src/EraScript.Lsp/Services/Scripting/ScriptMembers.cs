using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;
using static EraScript.Lsp.Services.Scripting.ScriptDocumentation;

namespace EraScript.Lsp.Services.Scripting;

/// <summary>成员查询与可见性。using 和成员补全共用同一批带类型的成员。</summary>
internal sealed class ScriptMembers(EraLspWorkspace workspace)
{
    internal readonly record struct Member(string Name, EraType Type, int Kind);

    internal EraType? Resolve(EraType targetType, string memberName, AnalyzedDocument doc)
    {
        if (targetType is TypeParamType { Constraint: not null } tp)
        {
            return Resolve(tp.Constraint.UnwrapNullable(), memberName, doc);
        }

        switch (targetType)
        {
            case ClassType cls:
                return cls.Members.TryGetValue(memberName, out var cm) ? cm.Type : null;
            case RecordType rec:
                return rec.Fields.TryGetValue(memberName, out var rf) ? rf : null;
            case InterfaceType iface:
                return iface.Methods.TryGetValue(memberName, out var im) ? im : null;
            case EnumType en:
                return en.Members.ContainsKey(memberName) ? en : null;
            case ObjectShapeType shape:
                return shape.Fields.TryGetValue(memberName, out var sf) ? sf : null;
            case ArrayType arr:
                return BuiltInMembers.Resolve(arr, memberName);
            case ResultType result:
                return BuiltInMembers.Resolve(result, memberName);
            case MapType:
                return memberName == "length" ? EraType.Int : null;
            case PrimitiveType { Name: "string" }:
                return memberName == "length" ? EraType.Int : null;
            case HostObjectType host:
                if (host.Members.TryGetValue(memberName, out var hm)) return hm;
                if (host.Name == "TalentBag")
                {
                    if (doc.Catalog.TryGetTalentDefinition(memberName, out var td)) return td.ValueType;
                    if (doc.Catalog.TalentKeys.Contains(memberName)) return EraType.Bool;
                }

                if (host.Name == "FlagBag")
                    return doc.Catalog.FlagDefinitions.GetValueOrDefault(memberName)?.ValueType
                           ?? workspace.Entities.FlagType(memberName);

                if (host.IsCharacter && host.AllowedExpressions is not null && host.AllowedExpressions.Contains(memberName))
                {
                    return new FunctionType([("text", EraType.String, false), ("opts", EraType.Any, true)], EraType.Void);
                }

                return null;
            default:
                return null;
        }
    }

    internal IEnumerable<Member> Visible(EraType type, AnalyzedDocument doc, bool allowPrivate = false)
    {
        type = Receiver(type);
        foreach (string name in Names(type, doc, allowPrivate))
        {
            if (Resolve(type, name, doc) is not { } memberType) continue;
            int kind = type switch
            {
                ClassType cls when cls.Members[name].IsMethod => LspCompletionItemKind.Method,
                ClassType cls when !cls.Members[name].IsPropertyGetter => LspCompletionItemKind.Field,
                RecordType => LspCompletionItemKind.Field,
                EnumType => LspCompletionItemKind.EnumMember,
                _ when memberType is FunctionType => LspCompletionItemKind.Method,
                _ => LspCompletionItemKind.Property,
            };
            yield return new(name, memberType, kind);
        }
    }

    private IEnumerable<string> Names(EraType type, AnalyzedDocument doc, bool allowPrivate) => type switch
    {
        ClassType cls => cls.Members.Where(m => allowPrivate || !m.Value.IsPrivate).Select(m => m.Key),
        RecordType rec => rec.Fields.Keys,
        InterfaceType iface => iface.Methods.Keys,
        EnumType en => en.Members.Keys,
        ObjectShapeType shape => shape.Fields.Keys,
        ArrayType => BuiltInMembers.ArrayNames,
        ResultType => BuiltInMembers.ResultNames,
        MapType or PrimitiveType { Name: "string" } => ["length"],
        HostObjectType host => HostNames(host, doc).Distinct(StringComparer.Ordinal),
        _ => [],
    };

    private IEnumerable<string> HostNames(HostObjectType host, AnalyzedDocument doc)
    {
        foreach (string key in host.Members.Keys) yield return key;
        if (host.Name == "TalentBag")
        {
            foreach (string key in doc.Catalog.TalentKeys) yield return key;
        }
        else if (host.Name == "FlagBag")
        {
            foreach (string key in doc.Catalog.FlagDefinitions.Keys) yield return key;
            foreach (string key in workspace.Flags.Keys) yield return key;
        }

        if (host.IsCharacter && host.AllowedExpressions is not null)
            foreach (string key in host.AllowedExpressions.Order(StringComparer.Ordinal)) yield return key;
    }

    internal static EraType Receiver(EraType type) =>
        type.UnwrapNullable() is TypeParamType { Constraint: { } constraint }
            ? constraint.UnwrapNullable() : type.UnwrapNullable();

    internal static string Owner(EraType type) => type switch
    {
        ClassType cls => cls.Name,
        RecordType rec => rec.Name,
        InterfaceType iface => iface.Name,
        EnumType en => en.Name,
        HostObjectType host => host.Name,
        _ => type.ToString(),
    };

    internal string? Documentation(EraType type, string name)
    {
        if (type is HostObjectType { Name: "TalentBag" })
            return workspace.Talents.TryGetValue(name, out var talent) ? FormatErcEntityDoc(talent) : $"素質 `{name}`";
        if (type is HostObjectType { Name: "FlagBag" } && workspace.Flags.TryGetValue(name, out var flag))
            return FormatErcEntityDoc(flag);
        if (type is HostObjectType { IsCharacter: true } host && host.AllowedExpressions?.Contains(name) == true)
            return $"以 `{name}` 表情输出角色台词。";
        if (type is ArrayType)
            return name switch
            {
                "length" => "数组元素数量。",
                "push" => "向数组末尾追加元素。",
                "map" => "映射转换数组元素。",
                "filter" => "按条件过滤数组元素。",
                "find" => "查找首个满足条件的元素。",
                "some" => "是否存在任意满足条件的元素。",
                "every" => "是否全部元素都满足条件。",
                "count" => "统计满足条件的元素数量。",
                "sort_by" => "按键函数返回排序后的新数组。",
                _ => null,
            };
        if (type is MapType && name == "length") return "映射键值对数量。";
        if (type == EraType.String && name == "length") return "字符串的 UTF-8 字符长度。";
        return BuiltInDocs.GetValueOrDefault($"{Owner(type)}.{name}");
    }
}
