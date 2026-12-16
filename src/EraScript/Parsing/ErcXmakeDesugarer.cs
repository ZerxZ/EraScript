using EraScript.Ast;
using EraScript.Config;
using EraScript.Diagnostics;

namespace EraScript.Parsing;

/// <summary>
/// 单一职责的表驱动 <c>.erc</c> Xmake 风格声明式 DSL 去糖器：
/// 所有实体块类型、符号化字段、列表字段、复合动词（如 <c>set_range</c>）与单项映射动词（如 <c>set_talent</c> / <c>set_relation</c>）
/// 均由 <c>[EraConfig]</c> Roslyn 增量源生成器产出的 <see cref="EraConfigDesugarCatalog"/> 单点真源驱动，零硬编码规则副本。
/// </summary>
internal static class ErcXmakeDesugarer
{
    internal static CallExpr? DirectCall(EraDecl declaration) => declaration is TopLevelStmtDecl
    {
        IsExport: false,
        Statement: ExprStmt
        {
            Expression: CallExpr
            {
                IsOptional: false, IsColonCall: false, TypeArguments: null, Callee: IdentExpr
            } call
        }
    } ? call : null;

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
        EraConfigDesugarCatalog? desugarCatalog,
        IReadOnlySet<string>? customConfigKinds,
        IReadOnlyDictionary<string, string>? kindAliases,
        List<EraDiagnostic> diagnostics)
    {
        var rules = desugarCatalog ?? EraBuiltInConfigs.DefaultDesugarCatalog;

        bool IsConfigKindName(string name) =>
            rules.IsConfigKind(name) || (customConfigKinds?.Contains(name) ?? false);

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
        IReadOnlyList<string>? eventTags = null;
        string? openKey = null;
        SourceSpan? openKeySpan = null;
        SourceSpan? openStartSpan = null;
        SourceSpan? openEndSpan = null;
        List<ConfigEntry>? openEntries = null;

        string? pendingMapTarget = null;
        List<ObjectEntry>? pendingMapPairs = null;
        SourceSpan? pendingMapStartSpan = null;
        SourceSpan? pendingMapEndSpan = null;

        string? EffectiveFieldScope() => openKind == "__defaults__" ? openKey : openKind;

        void FlushPendingMapPairs()
        {
            if (pendingMapTarget is null || pendingMapPairs is null || pendingMapPairs.Count == 0) return;
            var span = pendingMapStartSpan!.Value.Merge(pendingMapEndSpan!.Value);
            var objExpr = new ObjectLiteralExpr(pendingMapPairs.ToArray(), span);
            var entry = new ConfigEntry(pendingMapTarget, objExpr, span);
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

            pendingMapTarget = null;
            pendingMapPairs = null;
            pendingMapStartSpan = null;
            pendingMapEndSpan = null;
        }

        void FlushRootDefaults()
        {
            FlushPendingMapPairs();
            if (rootDefaultEntries.Count == 0) return;
            var span = rootDefaultStartSpan!.Value.Merge(rootDefaultEndSpan!.Value);
            output.Add(new DefaultsDecl(rootDefaultEntries.ToArray(), span));
            rootDefaultEntries.Clear();
            rootDefaultStartSpan = null;
            rootDefaultEndSpan = null;
        }

        void FlushOpenEntity()
        {
            FlushPendingMapPairs();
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
                output.Add(new ConfigDecl(openKind, openKey, openEntries.ToArray(), [], span)
                    { KeySpan = openKeySpan, EventTags = eventTags ?? [], DeclaredEventTags = eventTags ?? [] });
            }

            openKind = null;
            eventTags = null;
            openKey = null;
            openKeySpan = null;
            openStartSpan = null;
            openEndSpan = null;
            openEntries = null;
        }

        void AppendEntry(ConfigEntry entry)
        {
            FlushPendingMapPairs();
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
            if (DirectCall(decl) is { Callee: IdentExpr callee } call)
            {
                string name = callee.Name;
                if (name == ConfigTagVerbs.File.Name)
                {
                    diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                        "set_file_tags 只能在文件开头声明一次。", call.Span));
                    continue;
                }
                if (name == ConfigTagVerbs.Entity.Name)
                {
                    if (openKind is null or "__defaults__" || eventTags != null)
                        diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                            "set_event_tags 只能在每个实体块中声明一次。", call.Span));
                    else
                    {
                        eventTags = ContentTagSyntax.ReadConfigTags(call, diagnostics);
                        openEndSpan = call.Span;
                    }
                    continue;
                }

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

                // 2. no_auto_defaults() -> 阻断祖先目录 _defaults.erc 自动继承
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

                // 3. defaults("chara") / defaults() -> 开启默认属性作用域
                if (name == "defaults")
                {
                    FlushOpenEntity();
                    FlushRootDefaults();

                    string? targetKind = null;
                    if (call.Arguments.Count == 1 && call.Arguments[0].Name is null)
                    {
                        targetKind = call.Arguments[0].Value switch
                        {
                            // 裸标识符已由词法分析器归一化。只在 defaults 的类型位置解析字符串别名。
                            StringLiteralExpr s => kindAliases?.GetValueOrDefault(s.Value) ?? s.Value,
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

                // 4. <kind>_end() / defaults_end() -> 显式闭合当前作用域
                if (name.EndsWith("_end", StringComparison.Ordinal) && name.Length > 4 && call.Arguments.Count == 0)
                {
                    string kindPrefix = name[..^4];
                    if (kindPrefix == "defaults" || IsConfigKindName(kindPrefix))
                    {
                        FlushOpenEntity();
                        continue;
                    }
                }

                // 5. <kind>("key") / <kind>() -> 开启配置块作用域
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

                    if (rules.TryGetDescriptor(name, out var schema) && !schema.KeyOptional && string.IsNullOrWhiteSpace(key))
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"{name} 需要非空的实体键。", call.Span));
                    openKind = name;
                    openKey = key;
                    openKeySpan = key is null ? null : call.Arguments[0].Span;
                    openStartSpan = call.Span;
                    openEndSpan = call.Span;
                    openEntries = [];
                    continue;
                }

                // 6. extends("base_key") / inherit("base_key") -> 实体继承
                if (name is "extends" or "inherit")
                {
                    if (rules.TryGetDescriptor(EffectiveFieldScope(), out var schema) && !schema.AllowExtends)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"配置块 '{schema.Kind}' 不允许继承。", call.Span));
                        continue;
                    }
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

                string? activeScope = EffectiveFieldScope();

                // 7. 源生成器驱动的复合多参数动词（如 [EraConfigCompositeVerb("set_range", "min", "max")]）
                if (rules.TryGetCompositeVerb(activeScope, name, out var composite))
                {
                    int expected = composite.TargetFields.Count;
                    if (call.Arguments.Count == expected && call.Arguments.All(a => a.Name is null))
                    {
                        for (int i = 0; i < expected; i++)
                        {
                            var arg = call.Arguments[i];
                            EraExpr argVal = composite.SymbolicArgs
                                ? NormalizeSymbolicConfigExpr(arg.Value, declaredConsts)
                                : arg.Value;
                            AppendEntry(new ConfigEntry(composite.TargetFields[i], argVal, arg.Span));
                        }
                    }
                    else
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}({string.Join(", ", composite.TargetFields)}) 需要正好传入 {expected} 个边界参数。", call.Span));
                    }

                    continue;
                }

                // 8. 源生成器驱动的单项键值映射动词（如 [EraConfigMapVerb("set_talent" / "set_relation" / "set_skill" / "set_schedule_slot")]）
                if (rules.TryGetMapEntryVerb(activeScope, name, out var mapVerb))
                {
                    bool validCount = mapVerb.OptionalBoolDefault
                        ? call.Arguments.Count is 1 or 2
                        : call.Arguments.Count == 2;
                    string? mapKey = validCount && call.Arguments[0].Name is null
                        ? call.Arguments[0].Value switch
                        {
                            StringLiteralExpr s => s.Value,
                            IdentExpr id when !declaredConsts.Contains(id.Name) => id.Name,
                            _ => null,
                        }
                        : null;

                    if (mapKey is not null && (call.Arguments.Count == 1 || call.Arguments[1].Name is null))
                    {
                        EraExpr valExpr = call.Arguments.Count == 2
                            ? (mapVerb.SymbolicValue
                                ? NormalizeSymbolicConfigExpr(call.Arguments[1].Value, declaredConsts)
                                : call.Arguments[1].Value)
                            : new BoolLiteralExpr(true, call.Span);

                        if (pendingMapTarget is not null && pendingMapTarget != mapVerb.TargetCollection)
                        {
                            FlushPendingMapPairs();
                        }

                        pendingMapTarget = mapVerb.TargetCollection;
                        pendingMapPairs ??= [];
                        pendingMapStartSpan ??= call.Span;
                        pendingMapEndSpan = call.Span;
                        pendingMapPairs.Add(new ObjectEntry(false, mapKey, valExpr, call.Span) { KeySpan = call.Arguments[0].Value.Span });
                    }
                    else
                    {
                        string usage = mapVerb.OptionalBoolDefault
                            ? $"{name}({mapVerb.KeyParam}, {mapVerb.ValueParam}?)"
                            : $"{name}({mapVerb.KeyParam}, {mapVerb.ValueParam})";
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{usage} 参数非法（首个参数必须是键标识符或字符串）。", call.Span));
                    }

                    continue;
                }

                // 9. 通用正交动词代数：set_<key>(v, ...) / add_<key>(a, ...) / remove_<key>(a, ...)
                var operation = EraConfigVerbs.FieldOperation(name);
                if (operation == "set")
                {
                    string fieldKey = rules.ResolveFieldName(activeScope, name[4..]);
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    bool isSymbolic = rules.IsSymbolicField(activeScope, fieldKey, out bool recurseObj);
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr;
                    if (call.Arguments.Count == 1)
                    {
                        var single = Wrap(call.Arguments[0].Value);
                        valExpr = rules.IsArrayField(activeScope, fieldKey) && single is not ArrayLiteralExpr and not ObjectLiteralExpr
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

                if (operation == "add")
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = rules.ResolveFieldName(activeScope, name[4..]);
                    bool isSymbolic = rules.IsSymbolicField(activeScope, fieldKey, out bool recurseObj);
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts, recurseObj) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr or ObjectLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry("add_" + fieldKey, valExpr, call.Span));
                    continue;
                }

                if (operation == "remove")
                {
                    if (call.Arguments.Count == 0)
                    {
                        diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                            $"{name}() 至少需要 1 个参数。", call.Span));
                        continue;
                    }

                    string fieldKey = rules.ResolveFieldName(activeScope, name[7..]);
                    bool isSymbolic = rules.IsSymbolicField(activeScope, fieldKey, out _);
                    EraExpr Wrap(EraExpr e) => isSymbolic ? NormalizeSymbolicConfigExpr(e, declaredConsts) : e;

                    EraExpr valExpr = call.Arguments.Count == 1 && call.Arguments[0].Value is ArrayLiteralExpr
                        ? Wrap(call.Arguments[0].Value)
                        : new ArrayLiteralExpr(
                            call.Arguments.Select(a => new ArrayElement(false, Wrap(a.Value))).ToArray(),
                            call.Span);
                    AppendEntry(new ConfigEntry("remove_" + fieldKey, valExpr, call.Span));
                    continue;
                }
            }

            // 非 Xmake 配置调用（const / enum / #assert 或待由类型检查器报告 ERA217 的非法运行期语句）
            FlushOpenEntity();
            FlushRootDefaults();
            output.Add(decl);
        }

        FlushOpenEntity();
        FlushRootDefaults();
        return output;
    }
}
