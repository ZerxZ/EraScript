using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;

namespace EraScript.Parsing;

/// <summary>
/// 单一职责的 <c>.erc</c> Xmake 风格声明式 DSL 去糖器：
/// 将 <c>includes(...)</c>、<c>defaults(...)</c>、<c>no_auto_defaults()</c>、<c>chara(...)</c>、<c>set_*</c>/<c>add_*</c>/<c>remove_*</c>
/// 无损转换为标准 <see cref="IncludeDecl"/> / <see cref="DefaultsDecl"/> / <see cref="ConfigDecl"/> AST。
/// </summary>
internal static class ErcXmakeDesugarer
{
    private static readonly HashSet<string> BuiltInConfigKinds = new(EraLexer.BuiltInConfigKinds, StringComparer.Ordinal);

    /// <summary>
    /// 在 <c>.erc</c> 文件中将 Xmake 风格声明式作用域语句（<c>includes(...)</c>、顶层 <c>set_*</c>/<c>add_*</c>、
    /// <c>chara("aria")</c> / <c>talent("bravery")</c> / <c>set_range(min, max)</c> / <c>set_talent(k, v)</c> /
    /// <c>set_*</c> / <c>add_*</c> / <c>remove_*</c> / <c>*_end()</c>）无损去糖为标准 <see cref="IncludeDecl"/> /
    /// <see cref="DefaultsDecl"/> / <see cref="ConfigDecl"/> AST 节点，与花括号风格无损共存且零运行期开销。
    /// </summary>
    private static readonly HashSet<string> SymbolicConfigFields = new(StringComparer.Ordinal)
    {
        "kind", "scope", "type", "category", "kojo_style", "default",
        "values", "talents", "expressions", "connections", "tags", "schedule",
    };

    private static readonly HashSet<string> ArrayConfigFields = new(StringComparer.Ordinal)
    {
        "values", "talents", "expressions", "connections", "tags",
    };

    private static EraExpr NormalizeSymbolicConfigExpr(EraExpr expr, HashSet<string> declaredConsts, bool recurseObjects = false)
    {
        switch (expr)
        {
            case IdentExpr id when !declaredConsts.Contains(id.Name):
                return new StringLiteralExpr(id.Name, id.Span);

            case MemberExpr { Target: IdentExpr owner, MemberName: var mem }
                when owner.Name is "TalentKind" or "FlagScope" or "FlagType":
                return new StringLiteralExpr(mem.ToLowerInvariant(), expr.Span);

            case ArrayLiteralExpr arr:
                return new ArrayLiteralExpr(
                    arr.Elements.Select(el => el.IsSpread
                        ? el
                        : el with { Expression = NormalizeSymbolicConfigExpr(el.Expression, declaredConsts, recurseObjects) }).ToArray(),
                    arr.Span);

            case ObjectLiteralExpr obj when recurseObjects:
                return new ObjectLiteralExpr(
                    obj.Entries.Select(e => e.IsSpread
                        ? e
                        : e with { Value = NormalizeSymbolicConfigExpr(e.Value, declaredConsts, recurseObjects: false) }).ToArray(),
                    obj.Span);

            default:
                return expr;
        }
    }

    public static IReadOnlyList<EraDecl> Desugar(
        IReadOnlyList<EraDecl> decls,
        IReadOnlySet<string>? customConfigKinds,
        List<EraDiagnostic> diagnostics)
    {
        bool IsConfigKindName(string name) =>
            BuiltInConfigKinds.Contains(name) || (customConfigKinds?.Contains(name) ?? false);

        var declaredConsts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in decls)
        {
            if (d is TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v })
            {
                declaredConsts.Add(v.Name);
            }
        }

        var output = new List<EraDecl>(decls.Count);
        var rootDefaultEntries = new List<ConfigEntry>();
        SourceSpan? rootDefaultStartSpan = null;
        SourceSpan? rootDefaultEndSpan = null;

        string? openKind = null;
        string? openKey = null;
        SourceSpan? openStartSpan = null;
        SourceSpan? openEndSpan = null;
        List<ConfigEntry>? openEntries = null;
        List<ObjectEntry>? pendingTalentPairs = null;
        SourceSpan? pendingTalentStartSpan = null;
        SourceSpan? pendingTalentEndSpan = null;

        void FlushPendingTalentPairs()
        {
            if (pendingTalentPairs is null || pendingTalentPairs.Count == 0) return;
            var span = pendingTalentStartSpan!.Value.Merge(pendingTalentEndSpan!.Value);
            var objExpr = new ObjectLiteralExpr(pendingTalentPairs.ToArray(), span);
            var entry = new ConfigEntry("add_talents", objExpr, span);
            if (openEntries is not null)
            {
                openEntries.Add(entry);
                openEndSpan = span;
            }
            else
            {
                rootDefaultEntries.Add(entry);
                rootDefaultStartSpan ??= span;
                rootDefaultEndSpan = span;
            }

            pendingTalentPairs = null;
            pendingTalentStartSpan = null;
            pendingTalentEndSpan = null;
        }

        void FlushRootDefaults()
        {
            FlushPendingTalentPairs();
            if (rootDefaultEntries.Count == 0) return;
            var span = rootDefaultStartSpan!.Value.Merge(rootDefaultEndSpan!.Value);
            output.Add(new DefaultsDecl(rootDefaultEntries.ToArray(), span));
            rootDefaultEntries.Clear();
            rootDefaultStartSpan = null;
            rootDefaultEndSpan = null;
        }

        void FlushOpenEntity()
        {
            FlushPendingTalentPairs();
            if (openKind is null || openEntries is null) return;
            var span = openStartSpan!.Value.Merge(openEndSpan ?? openStartSpan.Value);
            if (openKind == "__defaults__")
            {
                if (openEntries.Count > 0)
                {
                    output.Add(new DefaultsDecl(openEntries.ToArray(), span, TargetKind: openKey));
                }
            }
            else
            {
                output.Add(new ConfigDecl(openKind, openKey, openEntries.ToArray(), [], span));
            }

            openKind = null;
            openKey = null;
            openStartSpan = null;
            openEndSpan = null;
            openEntries = null;
        }

        void AppendEntry(ConfigEntry entry)
        {
            FlushPendingTalentPairs();
            if (openEntries is not null)
            {
                openEntries.Add(entry);
                openEndSpan = entry.Span;
            }
            else
            {
                rootDefaultEntries.Add(entry);
                rootDefaultStartSpan ??= entry.Span;
                rootDefaultEndSpan = entry.Span;
            }
        }

        foreach (var decl in decls)
        {
            if (decl is TopLevelStmtDecl
                {
                    IsExport: false,
                    Statement: ExprStmt
                    {
                        Expression: CallExpr
                        {
                            IsOptional: false,
                            IsColonCall: false,
                            TypeArguments: null,
                            Callee: IdentExpr callee,
                        } call
                    }
                })
            {
                string name = callee.Name;

                // 1. includes("a.erc", "b.erc") -> IncludeDecl[]
                if (name == "includes")
                {
                    FlushOpenEntity();
                    FlushRootDefaults();
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "includes() 至少需要一个配置文件路径字符串。", call.Span));
                        continue;
                    }

                    foreach (var arg in call.Arguments)
                    {
                        if (arg.Name is null && arg.Value is StringLiteralExpr s)
                        {
                            output.Add(new IncludeDecl(s.Value, arg.Span));
                        }
                        else
                        {
                            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                                "includes() 仅接受字符串路径字面量。", arg.Span));
                        }
                    }

                    continue;
                }

                // 1.5 no_auto_defaults() -> 显式阻断从祖先目录 _defaults.erc / defaults.erc 自动继承默认配置
                if (name == "no_auto_defaults")
                {
                    FlushOpenEntity();
                    FlushRootDefaults();
                    if (call.Arguments.Count > 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "no_auto_defaults() 不接受参数。", call.Span));
                        continue;
                    }

                    output.Add(new DefaultsDecl([], call.Span, ResetInherited: true));
                    continue;
                }

                // 1.6 defaults("chara") / defaults() -> 开启按实体类型限定（或全局）的默认属性块
                if (name == "defaults")
                {
                    FlushOpenEntity();
                    FlushRootDefaults();

                    string? targetKind = null;
                    if (call.Arguments.Count == 1 && call.Arguments[0].Name is null)
                    {
                        targetKind = call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id => id.Name,
                            _ => null,
                        };
                        if (targetKind is null)
                        {
                            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                                "defaults(...) 的实体类型参数必须是字符串字面量或标识符。", call.Arguments[0].Span));
                        }
                    }
                    else if (call.Arguments.Count > 1)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "defaults(...) 最多接受一个实体类型参数（如 defaults(\"chara\")）。", call.Span));
                    }

                    openKind = "__defaults__";
                    openKey = targetKind;
                    openStartSpan = call.Span;
                    openEndSpan = call.Span;
                    openEntries = [];
                    continue;
                }

                // 2. <kind>_end() / defaults_end() -> 显式闭合当前配置块作用域
                if (name.EndsWith("_end", StringComparison.Ordinal) && name.Length > 4 && call.Arguments.Count == 0)
                {
                    string kindPrefix = name[..^4];
                    if (kindPrefix == "defaults" || IsConfigKindName(kindPrefix))
                    {
                        FlushOpenEntity();
                        continue;
                    }
                }

                // 3. <kind>("key") / <kind>() -> 开启新的 Xmake 风格配置块作用域
                if (IsConfigKindName(name))
                {
                    FlushOpenEntity();
                    FlushRootDefaults();

                    string? key = null;
                    if (call.Arguments.Count == 1 && call.Arguments[0].Name is null)
                    {
                        key = call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id => id.Name,
                            _ => null,
                        };
                        if (key is null)
                        {
                            diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                                $"{name}(...) 的键名必须是字符串字面量或标识符。", call.Arguments[0].Span));
                        }
                    }
                    else if (call.Arguments.Count > 1)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}(...) 最多接受一个键名参数。", call.Span));
                    }

                    openKind = name;
                    openKey = key;
                    openStartSpan = call.Span;
                    openEndSpan = call.Span;
                    openEntries = [];
                    continue;
                }

                // 3.5 extends("base_key") / inherit("base_key") -> 实体级继承
                if (name is "extends" or "inherit")
                {
                    string? baseKey = call.Arguments.Count == 1 && call.Arguments[0].Name is null
                        ? call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id when !declaredConsts.Contains(id.Name) => id.Name,
                            _ => null,
                        }
                        : null;
                    if (baseKey is not null)
                    {
                        AppendEntry(new ConfigEntry("extends", new StringLiteralExpr(baseKey, call.Arguments[0].Span), call.Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}(base_key) 需要传入一个基类实体键（字符串或标识符）。", call.Span));
                    }

                    continue;
                }

                // 4. set_range(min, max) -> min + max 两个配置条目
                if (name == "set_range")
                {
                    if (call.Arguments.Count == 2 && call.Arguments[0].Name is null && call.Arguments[1].Name is null)
                    {
                        AppendEntry(new ConfigEntry("min", call.Arguments[0].Value, call.Arguments[0].Span));
                        AppendEntry(new ConfigEntry("max", call.Arguments[1].Value, call.Arguments[1].Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "set_range(min, max) 需要正好传入 2 个边界参数。", call.Span));
                    }

                    continue;
                }

                // 5. set_talent("bravery", 1) / set_talent(bravery, 1) / set_talent(element, light) -> 聚合进 add_talents 对象
                if (name == "set_talent")
                {
                    string? talentKeyName = call.Arguments.Count is 1 or 2 && call.Arguments[0].Name is null
                        ? call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id when !declaredConsts.Contains(id.Name) => id.Name,
                            _ => null,
                        }
                        : null;

                    if (talentKeyName is not null &&
                        (call.Arguments.Count == 1 || call.Arguments[1].Name is null))
                    {
                        EraExpr valExpr = call.Arguments.Count == 2
                            ? NormalizeSymbolicConfigExpr(call.Arguments[1].Value, declaredConsts)
                            : new BoolLiteralExpr(true, call.Span);
                        pendingTalentPairs ??= [];
                        pendingTalentStartSpan ??= call.Span;
                        pendingTalentEndSpan = call.Span;
                        pendingTalentPairs.Add(new ObjectEntry(false, talentKeyName, valExpr, call.Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            "set_talent(key, value?) 的第一个参数必须是素質标识符或字符串。", call.Span));
                    }

                    continue;
                }

                // 5.5 通用单键映射设置动词：set_relation(k, v) / set_skill(k, v) / set_schedule_slot(slot, loc)
                if (name is "set_relation" or "set_skill" or "set_schedule_slot")
                {
                    string targetCollection = name switch
                    {
                        "set_relation" => "add_relations",
                        "set_skill" => "add_skills",
                        _ => "add_schedule",
                    };
                    string? mapKey = call.Arguments.Count == 2 && call.Arguments[0].Name is null && call.Arguments[1].Name is null
                        ? call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id when !declaredConsts.Contains(id.Name) => id.Name,
                            _ => null,
                        }
                        : null;
                    if (mapKey is not null)
                    {
                        EraExpr mapVal = name == "set_schedule_slot"
                            ? NormalizeSymbolicConfigExpr(call.Arguments[1].Value, declaredConsts)
                            : call.Arguments[1].Value;
                        var obj = new ObjectLiteralExpr([new ObjectEntry(false, mapKey, mapVal, call.Span)], call.Span);
                        AppendEntry(new ConfigEntry(targetCollection, obj, call.Span));
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}(key, value) 需要传入 2 个参数（键名与值）。", call.Span));
                    }

                    continue;
                }

                // 6. set_<key>(v) / set_<key>(v1, v2, ...)
                if (name.StartsWith("set_", StringComparison.Ordinal) && name.Length > 4)
                {
                    string fieldKey = name[4..];
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    bool recurseObj = fieldKey is "schedule" or "talents";
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr;
                    if (call.Arguments.Count == 1)
                    {
                        var single = Wrap(call.Arguments[0].Value);
                        valExpr = ArrayConfigFields.Contains(fieldKey) && single is not ArrayLiteralExpr and not ObjectLiteralExpr
                            ? new ArrayLiteralExpr([new ArrayElement(false, single)], call.Span)
                            : single;
                    }
                    else
                    {
                        valExpr = new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    }
                    AppendEntry(new ConfigEntry(fieldKey, valExpr, call.Span));
                    continue;
                }

                // 7. add_<key>(a, b, ...)
                if (name.StartsWith("add_", StringComparison.Ordinal) && name.Length > 4)
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = name[4..];
                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    bool recurseObj = fieldKey is "schedule" or "talents";
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr or ObjectLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry(name, valExpr, call.Span));
                    continue;
                }

                // 8. remove_<key>(a, b, ...)
                if (name.StartsWith("remove_", StringComparison.Ordinal) && name.Length > 7)
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = name[7..];
                    bool isSymbolic = SymbolicConfigFields.Contains(fieldKey);
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry(name, valExpr, call.Span));
                    continue;
                }
            }

            // 非 Xmake 指令（标准花括号 ConfigDecl / DefaultsDecl / IncludeDecl / const / enum / #assert 或非法运行期语句）
            FlushOpenEntity();
            FlushRootDefaults();
            output.Add(decl);
        }

        FlushOpenEntity();
        FlushRootDefaults();
        return output;
    }
}
