namespace EraScript.Semantics;

public sealed partial class HostTypeCatalog
{
    /// <summary>
    /// 从 <c>.erc</c> 配置块 AST 自动推导并注册强类型 Schema 符号（<c>Flags</c> / <c>Items</c> / <c>Locations</c> /
    /// <c>Charas</c> / <c>Talents</c> / <c>Game</c>），合并继承的 <c>defaults</c>、实体 <c>extends</c> 与文件级 <c>const</c>，
    /// 并将 <c>flag</c> 同步至 <c>FlagBag</c>、将角色专属 <c>expressions</c> 同步至该角色表情白名单。
    /// </summary>
    public HostTypeCatalog RegisterConfigSchema(
        Ast.ConfigDecl cfg,
        IReadOnlyList<Ast.ConfigEntry>? inheritedDefaults = null,
        IReadOnlyDictionary<string, EraType>? constTypes = null)
    {
        RegisterSchema(_host, cfg, inheritedDefaults, constTypes);
        if (_project is not null) RegisterSchema(_project, cfg, inheritedDefaults, constTypes);
        Interlocked.Increment(ref _version);
        return this;
    }

    private string? RegisterSchema(CatalogSymbols symbols, Ast.ConfigDecl cfg,
        IReadOnlyList<Ast.ConfigEntry>? inheritedDefaults, IReadOnlyDictionary<string, EraType>? constTypes)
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

        string kindLower = cfg.Kind.ToLowerInvariant();
        _configDesugarCatalog.TryGetDescriptor(kindLower, out var descriptor);
        var entryShape = InferConfigBlockShape(mergedEntries, cfg.Methods, constTypes, descriptor);

        // game 块无论是否带键名（如 game("starlight_cafe") 或 game { ... }）均统一注册到全局 Game
        if (kindLower == "game")
        {
            if (!symbols.Registries.TryGetValue("Game", out var gameMembers))
            {
                gameMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                symbols.Registries["Game"] = gameMembers;
            }

            if (!string.IsNullOrWhiteSpace(cfg.Key))
            {
                gameMembers["id"] = EraType.String;
            }

            foreach (var (k, v) in entryShape.Fields)
            {
                gameMembers[k] = v;
            }

            symbols.Globals["Game"] = new HostObjectType("Game", new Dictionary<string, EraType>(gameMembers, StringComparer.Ordinal));
            return "Game";
        }

        if (string.IsNullOrWhiteSpace(cfg.Key)) return null;

        if (!symbols.KeysByKind.TryGetValue(kindLower, out var keySet))
        {
            keySet = new HashSet<string>(StringComparer.Ordinal);
            symbols.KeysByKind[kindLower] = keySet;
        }

        keySet.Add(cfg.Key);

        if (kindLower == "talent")
        {
            symbols.RegisterTalent(ParseTalentDefinitionFromConfig(cfg));
        }
        else if (kindLower == "flag")
        {
            var flagDef = ParseFlagDefinitionFromConfig(cfg);
            symbols.Flags[cfg.Key] = flagDef;
        }
        else if (kindLower == "chara" && _namedTypes.TryGetValue("Chara", out var charaType))
        {
            symbols.Globals[cfg.Key] = BuildCharacterTypeWithExpressions(cfg.Key, charaType, mergedEntries);
        }

        string? registryName = !string.IsNullOrEmpty(descriptor?.RegistryName)
            ? descriptor.RegistryName
            : MapConfigKindToRegistryName(kindLower);
        if (registryName is not null)
        {
            if (!symbols.Registries.TryGetValue(registryName, out var regMembers))
            {
                regMembers = new Dictionary<string, EraType>(StringComparer.Ordinal);
                symbols.Registries[registryName] = regMembers;
            }

            regMembers[cfg.Key] = entryShape;
            symbols.Globals[registryName] = new HostObjectType(registryName, new Dictionary<string, EraType>(regMembers, StringComparer.Ordinal));
        }

        return registryName;
    }

    internal EraType BuildCharacterTypeWithExpressions(string charaKey, EraType baseCharaType, IReadOnlyList<Ast.ConfigEntry> entries)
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

    /// <summary>
    /// 从 <c>.erc</c> 的 <c>flag</c> 配置块 AST 解析结构化 <see cref="EraFlagDefinition"/>（由 <c>[EraConfig]</c> 源生成水合驱动）。
    /// </summary>
    public static EraFlagDefinition ParseFlagDefinitionFromConfig(Ast.ConfigDecl cfg) =>
        Config.EraFlagConfig.FromConfigDecl(cfg).ToFlagDefinition(cfg);

    public static string? MapConfigKindToRegistryName(string kind)
    {
        string lower = kind.ToLowerInvariant();
        if (lower == "game") return null;
        return Config.EraBuiltInConfigs.DefaultDesugarCatalog.TryGetDescriptor(lower, out var desc)
            ? desc.RegistryName
            : null;
    }

    private static ObjectShapeType InferConfigBlockShape(
        IReadOnlyList<Ast.ConfigEntry> entries,
        IReadOnlyList<Ast.FunctionDecl> methods,
        IReadOnlyDictionary<string, EraType>? constTypes,
        Config.EraConfigKindDescriptor? descriptor)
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

            // 空数组没有首项可供推断，浮点列表的第一项也可能恰好写成整数。
            fields[fieldKey] = descriptor is not null && descriptor.Fields.TryGetValue(fieldKey, out var field)
                && field.IsArray && !field.IsMap && field.ValueType != EraType.Any
                ? new ArrayType(field.ValueType)
                : InferStaticConfigExprType(entry.Value, constTypes);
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
        _host.RegisterTalent(definition);
        _project?.RegisterTalent(definition);
        Interlocked.Increment(ref _version);
        return this;
    }

    public bool TryGetTalentDefinition(string key, out EraTalentDefinition definition) =>
        Symbols.Talents.TryGetValue(key, out definition!);

    /// <summary>
    /// 从 <c>.erc</c> 的 <c>talent</c> 配置块 AST 解析结构化 <see cref="EraTalentDefinition"/>（由 <c>[EraConfig]</c> 源生成水合驱动）。
    /// </summary>
    public static EraTalentDefinition ParseTalentDefinitionFromConfig(Ast.ConfigDecl cfg) =>
        Config.EraTalentConfig.FromConfigDecl(cfg).ToTalentDefinition();

    internal static bool TryReadConstInt(Ast.EraExpr expr, out int value) =>
        Config.EraConfigAstReader.TryReadInt(expr, out value);
}
