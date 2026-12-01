namespace EraScript.Semantics;

public sealed partial class HostTypeCatalog
{
    /// 从 <c>.erc</c> 配置块 AST 自动推导并注册强类型 Schema 符号（<c>Flags</c> / <c>Items</c> / <c>Locations</c> /
    /// <c>Charas</c> / <c>Talents</c> / <c>Game</c>），合并继承的 <c>defaults</c>、实体 <c>extends</c> 与文件级 <c>const</c>，
    /// 并将 <c>flag</c> 同步至 <c>FlagBag</c>、将角色专属 <c>expressions</c> 同步至该角色表情白名单。
    /// </summary>
    public HostTypeCatalog RegisterConfigSchema(
        Ast.ConfigDecl cfg,
        IReadOnlyList<Ast.ConfigEntry>? inheritedDefaults = null,
        IReadOnlyDictionary<string, EraType>? constTypes = null)
    {
        var mergedEntries = new List<Ast.ConfigEntry>();
        if (inheritedDefaults is not null)
        {
            foreach (var d in inheritedDefaults)
            {
                if (d.TargetKind is null || string.Equals(d.TargetKind, cfg.Kind, StringComparison.OrdinalIgnoreCase))
                {
                    mergedEntries.Add(d);
                }
            }
        }

        mergedEntries.AddRange(cfg.Entries);

        var entryShape = InferConfigBlockShape(mergedEntries, cfg.Methods, constTypes);
        string kindLower = cfg.Kind.ToLowerInvariant();

        // game 块无论是否带键名（如 game("starlight_cafe") 或 game { ... }）均统一注册到全局 Game
        if (kindLower == "game")
        {
            if (!_configRegistryMembers.TryGetValue("Game", out var gameMembers))
            {
                gameMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                _configRegistryMembers["Game"] = gameMembers;
            }

            if (!string.IsNullOrWhiteSpace(cfg.Key))
            {
                gameMembers["id"] = EraType.String;
            }

            foreach (var (k, v) in entryShape.Fields)
            {
                gameMembers[k] = v;
            }

            _globals["Game"] = new HostObjectType("Game", new Dictionary<string, EraType>(gameMembers, StringComparer.Ordinal));
            Interlocked.Increment(ref _version);
            return this;
        }

        if (string.IsNullOrWhiteSpace(cfg.Key)) return this;

        if (!_configKeysByKind.TryGetValue(kindLower, out var keySet))
        {
            keySet = new HashSet<string>(StringComparer.Ordinal);
            _configKeysByKind[kindLower] = keySet;
        }

        keySet.Add(cfg.Key);

        if (kindLower == "talent")
        {
            RegisterTalent(ParseTalentDefinitionFromConfig(cfg));
        }
        else if (kindLower == "flag")
        {
            var flagDef = ParseFlagDefinitionFromConfig(cfg);
            _flagDefinitions[cfg.Key] = flagDef;
            Interlocked.Increment(ref _version);
        }
        else if (kindLower == "chara" && _namedTypes.TryGetValue("Chara", out var charaType))
        {
            _globals[cfg.Key] = BuildCharacterTypeWithExpressions(cfg.Key, charaType, mergedEntries);
        }

        string? registryName = MapConfigKindToRegistryName(kindLower);
        if (registryName is not null)
        {
            if (!_configRegistryMembers.TryGetValue(registryName, out var regMembers))
            {
                regMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                _configRegistryMembers[registryName] = regMembers;
            }

            regMembers[cfg.Key] = entryShape;
            _globals[registryName] = new HostObjectType(registryName, new Dictionary<string, EraType>(regMembers, StringComparer.Ordinal));
            Interlocked.Increment(ref _version);
        }

        return this;
    }

    private EraType BuildCharacterTypeWithExpressions(string charaKey, EraType baseCharaType, IReadOnlyList<Ast.ConfigEntry> entries)
    {
        if (baseCharaType is not HostObjectType baseHost) return baseCharaType;
        bool hasExprOverride = entries.Any(e => e.Key is "expressions" or "add_expressions" or "remove_expressions");
        if (!hasExprOverride) return baseCharaType;

        var exprs = new HashSet<string>(baseHost.AllowedExpressions ?? _defaultExpressions, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Key == "expressions" && entry.Value is Ast.ArrayLiteralExpr setArr)
            {
                exprs.Clear();
                foreach (var el in setArr.Elements)
                {
                    if (!el.IsSpread && el.Expression is Ast.StringLiteralExpr s) exprs.Add(s.Value);
                }
            }
            else if (entry.Key == "add_expressions" && entry.Value is Ast.ArrayLiteralExpr addArr)
            {
                foreach (var el in addArr.Elements)
                {
                    if (!el.IsSpread && el.Expression is Ast.StringLiteralExpr s) exprs.Add(s.Value);
                }
            }
            else if (entry.Key == "remove_expressions" && entry.Value is Ast.ArrayLiteralExpr remArr)
            {
                foreach (var el in remArr.Elements)
                {
                    if (!el.IsSpread && el.Expression is Ast.StringLiteralExpr s) exprs.Remove(s.Value);
                }
            }
        }

        return baseHost with { Name = $"Chara<{charaKey}>", AllowedExpressions = exprs };
    }

    public static EraFlagDefinition ParseFlagDefinitionFromConfig(Ast.ConfigDecl cfg)
    {
        string scope = "global";
        EraType valueType = EraType.Any;
        string? displayName = null;
        EraType? defaultInferred = null;

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "scope" when e.Value is Ast.StringLiteralExpr sc:
                    scope = sc.Value.ToLowerInvariant();
                    break;
                case "type" when e.Value is Ast.StringLiteralExpr tp:
                    valueType = tp.Value.ToLowerInvariant() switch
                    {
                        "bool" => EraType.Bool,
                        "int" => EraType.Int,
                        "float" => EraType.Float,
                        "string" => EraType.String,
                        _ => EraType.Any,
                    };
                    break;
                case "default":
                    defaultInferred = InferStaticConfigExprType(e.Value, null);
                    break;
                case "name" when e.Value is Ast.StringLiteralExpr nm:
                    displayName = nm.Value;
                    break;
            }
        }

        if (valueType == EraType.Any && defaultInferred is not null)
        {
            valueType = defaultInferred;
        }

        return new EraFlagDefinition(cfg.Key ?? "", scope, valueType, displayName);
    }

    public static string? MapConfigKindToRegistryName(string kind) => kind.ToLowerInvariant() switch
    {
        "flag" => "Flags",
        "item" => "Items",
        "location" => "Locations",
        "chara" => "Charas",
        "talent" => "Talents",
        _ => null,
    };

    private static ObjectShapeType InferConfigBlockShape(
        IReadOnlyList<Ast.ConfigEntry> entries,
        IReadOnlyList<Ast.FunctionDecl> methods,
        IReadOnlyDictionary<string, EraType>? constTypes)
    {
        var fields = new Dictionary<string, EraType>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            string fieldKey = entry.Key;
            if ((fieldKey.StartsWith("add_", StringComparison.Ordinal) || fieldKey.StartsWith("remove_", StringComparison.Ordinal)) &&
                fieldKey.IndexOf('_') is int uIdx && uIdx + 1 < fieldKey.Length)
            {
                fieldKey = fieldKey[(uIdx + 1)..];
            }

            fields[fieldKey] = InferStaticConfigExprType(entry.Value, constTypes);
        }

        foreach (var method in methods)
        {
            var ps = method.Parameters.Select(p => (p.Name, EraType.Any, p.DefaultValue is not null || p.IsParams)).ToArray();
            fields[method.Name] = new FunctionType(ps, EraType.Any);
        }

        return new ObjectShapeType(fields);
    }

    public static EraType InferStaticConfigExprType(Ast.EraExpr expr, IReadOnlyDictionary<string, EraType>? constTypes = null) => expr switch
    {
        Ast.IntLiteralExpr => EraType.Int,
        Ast.FloatLiteralExpr => EraType.Float,
        Ast.BoolLiteralExpr => EraType.Bool,
        Ast.StringLiteralExpr or Ast.TemplateStringExpr => EraType.String,
        Ast.NullLiteralExpr => EraType.Null,
        Ast.IdentExpr id when constTypes is not null && constTypes.TryGetValue(id.Name, out var ct) => ct,
        Ast.UnaryExpr { Operator: "-" or "+", Operand: Ast.IntLiteralExpr } => EraType.Int,
        Ast.UnaryExpr { Operator: "-" or "+", Operand: Ast.FloatLiteralExpr } => EraType.Float,
        Ast.UnaryExpr { Operator: "!" } => EraType.Bool,
        Ast.BinaryExpr { Operator: "+" or "-" or "*" or "/" or "%" } bin =>
            InferStaticConfigExprType(bin.Left, constTypes) == EraType.Float || InferStaticConfigExprType(bin.Right, constTypes) == EraType.Float
                ? EraType.Float
                : (InferStaticConfigExprType(bin.Left, constTypes) == EraType.String ? EraType.String : EraType.Int),
        Ast.ArrayLiteralExpr arr when arr.Elements.Count > 0 =>
            new ArrayType(InferStaticConfigExprType(arr.Elements[0].Expression, constTypes)),
        Ast.ArrayLiteralExpr => new ArrayType(EraType.Any),
        Ast.ObjectLiteralExpr obj => new ObjectShapeType(
            obj.Entries
                .Where(e => !e.IsSpread && e.Key is not null)
                .ToDictionary(e => e.Key!, e => InferStaticConfigExprType(e.Value, constTypes), StringComparer.Ordinal)),
        _ => EraType.Any,
    };

    public HostTypeCatalog RegisterTalent(EraTalentDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Key)) return this;
        _talentKeys.Add(definition.Key);
        _talentDefinitions[definition.Key] = definition;
        Interlocked.Increment(ref _version);
        return this;
    }

    public bool TryGetTalentDefinition(string key, out EraTalentDefinition definition) =>
        _talentDefinitions.TryGetValue(key, out definition!);

    /// <summary>
    /// 从 <c>.erc</c> 的 <c>talent</c> 配置块 AST 解析结构化 <see cref="EraTalentDefinition"/>（单点真源）。
    /// </summary>
    public static EraTalentDefinition ParseTalentDefinitionFromConfig(Ast.ConfigDecl cfg)
    {
        string key = cfg.Key ?? "";
        EraTalentKind kind = EraTalentKind.Bool;
        int? min = null;
        int? max = null;
        object? defaultVal = null;
        List<string>? values = null;
        string? displayName = null;
        string? category = null;
        Dictionary<string, string>? labels = null;
        bool hidden = false;

        static bool TryReadStringOrIdent(Ast.EraExpr expr, out string text)
        {
            if (expr is Ast.StringLiteralExpr s) { text = s.Value; return true; }
            if (expr is Ast.IdentExpr id) { text = id.Name; return true; }
            text = "";
            return false;
        }

        foreach (var e in cfg.Entries)
        {
            switch (e.Key)
            {
                case "kind" when TryReadStringOrIdent(e.Value, out string kindStr):
                    kind = kindStr.ToLowerInvariant() switch
                    {
                        "graded" or "int" => EraTalentKind.Graded,
                        "enum" => EraTalentKind.Enum,
                        _ => EraTalentKind.Bool,
                    };
                    break;
                case "range" when e.Value is Ast.ArrayLiteralExpr rangeArr && rangeArr.Elements.Count >= 2:
                    if (TryReadConstInt(rangeArr.Elements[0].Expression, out int rMin)) min = rMin;
                    if (TryReadConstInt(rangeArr.Elements[1].Expression, out int rMax)) max = rMax;
                    break;
                case "min" when TryReadConstInt(e.Value, out int minVal):
                    min = minVal;
                    break;
                case "max" when TryReadConstInt(e.Value, out int maxVal):
                    max = maxVal;
                    break;
                case "default":
                    if (e.Value is Ast.BoolLiteralExpr bv) defaultVal = bv.Value;
                    else if (TryReadConstInt(e.Value, out int iv)) defaultVal = iv;
                    else if (TryReadStringOrIdent(e.Value, out string sv)) defaultVal = sv;
                    break;
                case "values" when e.Value is Ast.ArrayLiteralExpr arr:
                    values = arr.Elements
                        .Select(el => TryReadStringOrIdent(el.Expression, out string sv) ? sv : null)
                        .Where(v => !string.IsNullOrEmpty(v))
                        .Cast<string>()
                        .ToList();
                    break;
                case "name" when TryReadStringOrIdent(e.Value, out string ns):
                    displayName = ns;
                    break;
                case "category" when TryReadStringOrIdent(e.Value, out string cs):
                    category = cs;
                    break;
                case "hidden" when e.Value is Ast.BoolLiteralExpr hb:
                    hidden = hb.Value;
                    break;
                case "labels" when e.Value is Ast.ObjectLiteralExpr obj:
                    labels = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var le in obj.Entries)
                    {
                        if (!le.IsSpread && le.Key is not null && le.Value is Ast.StringLiteralExpr lsv)
                        {
                            labels[le.Key] = lsv.Value;
                        }
                    }

                    break;
            }
        }

        // 若未显式写 kind 但声明了 values，自动视为 enum；若声明了 min/max，自动视为 graded
        if (kind == EraTalentKind.Bool)
        {
            if (values is { Count: > 0 }) kind = EraTalentKind.Enum;
            else if (min.HasValue || max.HasValue) kind = EraTalentKind.Graded;
        }

        return new EraTalentDefinition(key, kind, min, max, defaultVal, values, displayName, category, labels, hidden);
    }

    internal static bool TryReadConstInt(Ast.EraExpr expr, out int value)
    {
        if (expr is Ast.IntLiteralExpr il)
        {
            value = (int)il.Value;
            return true;
        }

        if (expr is Ast.UnaryExpr { Operator: "-", Operand: Ast.IntLiteralExpr neg })
        {
            value = (int)-neg.Value;
            return true;
        }

        if (expr is Ast.UnaryExpr { Operator: "+", Operand: Ast.IntLiteralExpr pos })
        {
            value = (int)pos.Value;
            return true;
        }

        value = 0;
        return false;
    }

}
