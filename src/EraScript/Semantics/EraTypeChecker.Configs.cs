using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Parsing;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private void CheckConfigEntries(string? kind, IReadOnlyList<ConfigEntry> entries, Scope scope)
    {
        _catalog.ConfigDesugarCatalog.TryGetDescriptor(kind, out var descriptor);
        foreach (var entry in entries)
        {
            CheckExpr(entry.Value, scope);
            // 仅按当前作用域的描述符校验。未指定类型的默认值和仅注册名称的块仍可动态扩展。
            if (descriptor is null) continue;
            bool remove = entry.Key.StartsWith("remove_", StringComparison.Ordinal);
            string key = remove ? entry.Key[7..] :
                entry.Key.StartsWith("add_", StringComparison.Ordinal) ? entry.Key[4..] : entry.Key;
            if (!descriptor.Fields.TryGetValue(key, out var field) || field.AcceptsLiteral is not { } accepts)
                continue;

            void CheckLiteral(EraExpr value, bool expectObject = false)
            {
                // 常量引用和计算表达式由原有类型检查及运行时求值，不能按字面量拒绝。
                if (!EraConfigAstReader.IsScalarLiteral(value) && value is not (ArrayLiteralExpr or ObjectLiteralExpr or NullLiteralExpr))
                    return;
                if (value is NullLiteralExpr && !field.IsArray && !field.IsMap) return;
                bool valid = expectObject ? value is ObjectLiteralExpr : accepts(value);
                if (!valid)
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"配置字段 '{kind}.{key}' 的字面量类型不匹配或数值超出范围。", value.Span);
            }

            if (field.IsMap)
            {
                // remove_* 操作接收映射键，不检查为映射值。
                if (remove) continue;
                if (entry.Value is ObjectLiteralExpr obj)
                {
                    foreach (var pair in obj.Entries)
                        if (!pair.IsSpread) CheckLiteral(pair.Value);
                }
                else CheckLiteral(entry.Value, expectObject: true);
            }
            else if (field.IsArray && entry.Value is ArrayLiteralExpr array)
            {
                foreach (var element in array.Elements)
                    if (!element.IsSpread) CheckLiteral(element.Expression);
            }
            else
            {
                CheckLiteral(entry.Value);
            }
        }
    }

    private bool TryResolveTalent(string key, out EraTalentDefinition def)
    {
        if (_localTalents.TryGetValue(key, out def!)) return true;
        if (_catalog.TryGetTalentDefinition(key, out def!)) return true;
        if (_catalog.TalentKeys.Contains(key))
        {
            def = new EraTalentDefinition(key, EraTalentKind.Bool);
            return true;
        }

        def = null!;
        return false;
    }

    private void ValidateFlagConfigDecl(ConfigDecl cfg)
    {
        EraType? declaredType = null;
        EraExpr? defaultExpr = null;
        SourceSpan defaultSpan = cfg.Span;

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "scope" when e.Value is StringLiteralExpr sc:
                {
                    string s = sc.Value.ToLowerInvariant();
                    if (s is not ("global" or "session" or "chara"))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"标志 '{cfg.Key}' 的 scope '{sc.Value}' 非法（仅支持 \"global\" / \"session\" / \"chara\"）。",
                            e.Span);
                    }

                    break;
                }
                case "type" when e.Value is StringLiteralExpr tp:
                {
                    string t = tp.Value.ToLowerInvariant();
                    declaredType = t switch
                    {
                        "bool" => EraType.Bool,
                        "int" => EraType.Int,
                        "float" => EraType.Float,
                        "string" => EraType.String,
                        _ => null,
                    };
                    if (declaredType is null)
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"标志 '{cfg.Key}' 的 type '{tp.Value}' 非法（仅支持 \"bool\" / \"int\" / \"float\" / \"string\"）。",
                            e.Span);
                    }

                    break;
                }
                case "default":
                    defaultExpr = e.Value;
                    defaultSpan = e.Span;
                    break;
            }
        }

        if (declaredType is not null && defaultExpr is not null &&
            _exprTypes.TryGetValue(defaultExpr, out var defType) &&
            defType != EraType.Any &&
            !defType.IsAssignableTo(declaredType))
        {
            Report("ERA222", DiagnosticSeverity.Error,
                $"标志 '{cfg.Key}' 的默认值类型 '{defType}' 与声明类型 '{declaredType}' 不匹配。",
                defaultSpan);
        }
    }

    private void ValidateItemConfigDecl(ConfigDecl cfg)
    {
        foreach (var e in cfg.Entries)
        {
            if (e.Key == "price" && HostTypeCatalog.TryReadConstInt(e.Value, out int price) && price < 0)
            {
                Report("ERA222", DiagnosticSeverity.Error,
                    $"道具 '{cfg.Key}' 的 price ({price}) 不能为负数。",
                    e.Span);
            }
            else if (e.Key == "max_stack" && HostTypeCatalog.TryReadConstInt(e.Value, out int stack) && stack < 1)
            {
                Report("ERA222", DiagnosticSeverity.Error,
                    $"道具 '{cfg.Key}' 的 max_stack ({stack}) 必须 >= 1。",
                    e.Span);
            }
        }
    }

    private void ValidateCharaConfigDecl(ConfigDecl cfg)
    {
        ValidateTalentAssignmentEntries(cfg.Entries);
        foreach (var e in cfg.Entries)
        {
            if (e.Key == "color" && e.Value is StringLiteralExpr cs && !IsValidHexColor(cs.Value))
            {
                Report("ERA222", DiagnosticSeverity.Error,
                    $"角色 '{cfg.Key}' 的 color \"{cs.Value}\" 不是合法 Hex 颜色（应为 #RGB / #RRGGBB / #RRGGBBAA）。",
                    e.Span);
            }
        }
    }

    private static bool IsValidHexColor(string s)
    {
        if (string.IsNullOrEmpty(s) || s[0] != '#') return false;
        int hexLen = s.Length - 1;
        if (hexLen is not (3 or 4 or 6 or 8)) return false;
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (!((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F')))
            {
                return false;
            }
        }

        return true;
    }

    private void ValidateTalentConfigDecl(ConfigDecl cfg)
    {
        int? min = null;
        int? max = null;
        string? explicitKind = null;
        bool hasValues = false;
        SourceSpan? valuesSpan = null;

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "kind" when e.Value is StringLiteralExpr ks:
                    explicitKind = ks.Value.ToLowerInvariant();
                    if (explicitKind is not ("bool" or "graded" or "int" or "enum"))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"素質 '{cfg.Key}' 的 kind '{ks.Value}' 非法（仅支持 \"bool\" / \"graded\" / \"enum\"）。",
                            e.Span);
                    }

                    break;
                case "min" when HostTypeCatalog.TryReadConstInt(e.Value, out int mv):
                    min = mv;
                    break;
                case "max" when HostTypeCatalog.TryReadConstInt(e.Value, out int xv):
                    max = xv;
                    break;
                case "values":
                    hasValues = e.Value is ArrayLiteralExpr { Elements.Count: > 0 };
                    valuesSpan = e.Span;
                    break;
            }
        }

        if (min.HasValue && max.HasValue && min.Value > max.Value)
        {
            Report("ERA222", DiagnosticSeverity.Error,
                $"素質 '{cfg.Key}' 的范围非法：min ({min.Value}) 不能大于 max ({max.Value})。",
                cfg.Span);
        }

        if (explicitKind == "enum" && !hasValues)
        {
            Report("ERA222", DiagnosticSeverity.Error,
                $"枚举型素質 '{cfg.Key}'（kind: \"enum\"）必须提供非空的 values 字符串数组。",
                valuesSpan ?? cfg.Span);
        }
    }

    private bool HasTalentDefinitions()
    {
        Reads?.UsesTalents = true;
        return _catalog.TalentKeys.Count > 0 || _localTalents.Count > 0;
    }

    private void ValidateTalentAssignmentEntries(IReadOnlyList<ConfigEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Key is not ("talents" or "add_talents" or "remove_talents")) continue;
            if (!HasTalentDefinitions()) return;

            if (entry.Value is ArrayLiteralExpr arr)
            {
                foreach (var el in arr.Elements)
                {
                    if (el.IsSpread || el.Expression is not StringLiteralExpr sv) continue;
                    if (!TryResolveTalent(sv.Value, out var def))
                    {
                        Report("ERA207", DiagnosticSeverity.Error,
                            $"未知素質 '{sv.Value}'（未在 TalentKey 白名单中注册）。",
                            sv.Span);
                        continue;
                    }

                    if (entry.Key != "remove_talents" && def.Kind != EraTalentKind.Bool)
                    {
                        string sampleVal = def.Kind == EraTalentKind.Graded
                            ? (def.Min ?? 1).ToString()
                            : $"\"{def.AllowedValues?.FirstOrDefault() ?? "value"}\"";
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"素質 '{sv.Value}' 为 {def.Kind} 型，不能以无值布尔列表形式赋值；请改用 set_talent(\"{sv.Value}\", {sampleVal})。",
                            sv.Span);
                    }
                }
            }
            else if (entry.Value is ObjectLiteralExpr obj && entry.Key != "remove_talents")
            {
                foreach (var item in obj.Entries)
                {
                    if (item.IsSpread || string.IsNullOrWhiteSpace(item.Key)) continue;
                    if (!TryResolveTalent(item.Key, out var def))
                    {
                        Report("ERA207", DiagnosticSeverity.Error,
                            $"未知素質 '{item.Key}'（未在 TalentKey 白名单中注册）。",
                            item.Span);
                        continue;
                    }

                    ValidateSingleTalentValue(def, item.Value, item.Span);
                }
            }
        }
    }

    private void ValidateSingleTalentValue(EraTalentDefinition def, EraExpr valueExpr, SourceSpan span)
    {
        switch (def.Kind)
        {
            case EraTalentKind.Bool:
            {
                if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.Bool && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"布尔素質 '{def.Key}' 期望 bool 值，实际为 '{t}'。",
                        span);
                }

                break;
            }
            case EraTalentKind.Graded:
            {
                if (HostTypeCatalog.TryReadConstInt(valueExpr, out int iv))
                {
                    if ((def.Min.HasValue && iv < def.Min.Value) || (def.Max.HasValue && iv > def.Max.Value))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"分级素質 '{def.Key}' 的值 {iv} 超出允许范围 [{def.Min?.ToString() ?? "-∞"}..{def.Max?.ToString() ?? "+∞"}]。",
                            span);
                    }
                }
                else if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.Int && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"分级素質 '{def.Key}' 期望 int 值，实际为 '{t}'。",
                        span);
                }

                break;
            }
            case EraTalentKind.Enum:
            {
                if (valueExpr is StringLiteralExpr sv)
                {
                    if (def.AllowedValues is { Count: > 0 } && !def.AllowedValues.Contains(sv.Value, StringComparer.Ordinal))
                    {
                        Report("ERA222", DiagnosticSeverity.Error,
                            $"枚举素質 '{def.Key}' 的值 \"{sv.Value}\" 不在允许列表 [{string.Join(", ", def.AllowedValues)}] 中。",
                            span);
                    }
                }
                else if (_exprTypes.TryGetValue(valueExpr, out var t) && t != EraType.String && t != EraType.Any)
                {
                    Report("ERA222", DiagnosticSeverity.Error,
                        $"枚举素質 '{def.Key}' 期望 string 枚举值，实际为 '{t}'。",
                        span);
                }

                break;
            }
        }
    }

}
