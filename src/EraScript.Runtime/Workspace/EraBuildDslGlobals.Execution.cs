using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.LuaInterop;
using EraScript.Semantics;
using EraScript.Workspace;
using Lua;

namespace EraScript.Runtime.Workspace;

public sealed partial class EraBuildDslGlobals
{
    public async ValueTask<LuaTable> BuildTargetAsync(string name, CancellationToken ct)
    {
        if (!_targetsByName.TryGetValue(name, out var target))
        {
            throw new KeyNotFoundException($"找不到构建目标 target(\"{name}\")。");
        }

        return await ExecuteTargetAsync(target, ct);
    }

    public async ValueTask<LuaTable> BuildAllAsync(CancellationToken ct)
    {
        var targetsToBuild = _targets.Count > 0
            ? _targets
            : [CreateImplicitDefaultTarget()];

        if (targetsToBuild.Count == 1)
        {
            var single = await ExecuteTargetAsync(targetsToBuild[0], ct);
            single["project"] = _projectName;
            single["version"] = _projectVersion;
            var targetsMap = new LuaTable { [targetsToBuild[0].Name] = single };
            single["targets"] = targetsMap;
            return single;
        }

        bool allSuccess = true;
        int totalFiles = 0, totalConfigs = 0, totalScripts = 0, totalKojos = 0;
        int totalParsed = 0, totalGenerated = 0, totalErrors = 0, totalWarnings = 0, totalParaTranz = 0;
        var mergedLua = new LuaTable();
        var mergedDiags = new LuaTable();
        var mergedGenFiles = new LuaTable();
        int diagIdx = 1, genIdx = 1;
        var targetsTable = new LuaTable();

        foreach (var target in targetsToBuild)
        {
            var rep = await ExecuteTargetAsync(target, ct);
            targetsTable[target.Name] = rep;

            if (!rep["success"].Read<bool>()) allSuccess = false;
            totalFiles += (int)rep["file_count"].Read<double>();
            totalConfigs += (int)rep["config_count"].Read<double>();
            totalScripts += (int)rep["script_count"].Read<double>();
            totalKojos += (int)rep["kojo_count"].Read<double>();
            totalParsed += (int)rep["parsed_count"].Read<double>();
            totalGenerated += (int)rep["generated_count"].Read<double>();
            totalErrors += (int)rep["error_count"].Read<double>();
            totalWarnings += (int)rep["warning_count"].Read<double>();
            totalParaTranz += (int)rep["paratranz_count"].Read<double>();

            if (rep["lua_by_file"].TryRead<LuaTable>(out var lbf))
            {
                foreach (var kv in lbf) mergedLua[kv.Key] = kv.Value;
            }

            if (rep["diagnostics"].TryRead<LuaTable>(out var dt))
            {
                for (int i = 1; i <= dt.ArrayLength; i++) mergedDiags[diagIdx++] = dt[i];
            }

            if (rep["generated_files"].TryRead<LuaTable>(out var gf))
            {
                for (int i = 1; i <= gf.ArrayLength; i++) mergedGenFiles[genIdx++] = gf[i];
            }
        }

        return new LuaTable
        {
            ["workspace"] = _projectName,
            ["project"] = _projectName,
            ["version"] = _projectVersion,
            ["success"] = allSuccess,
            ["file_count"] = totalFiles,
            ["config_count"] = totalConfigs,
            ["script_count"] = totalScripts,
            ["kojo_count"] = totalKojos,
            ["parsed_count"] = totalParsed,
            ["generated_count"] = totalGenerated,
            ["generated_files"] = mergedGenFiles,
            ["error_count"] = totalErrors,
            ["warning_count"] = totalWarnings,
            ["diagnostics"] = mergedDiags,
            ["paratranz_count"] = totalParaTranz,
            ["lua_by_file"] = mergedLua,
            ["targets"] = targetsTable,
        };
    }

    private TargetDef CreateImplicitDefaultTarget() => new(_projectName);

    private async ValueTask<LuaTable> ExecuteTargetAsync(TargetDef target, CancellationToken ct)
    {
        var opts = new EraWorkspaceOptions
        {
            BaseDirectory = _rootBaseDir,
            TargetLua = target.TargetLua ?? _rootDefaults.TargetLua ?? LuaTarget.Lua52,
            OutputDirectory = target.OutputDir ?? _rootDefaults.OutputDir,
            EmitLuaFiles = target.EmitLuaFiles ?? _rootDefaults.EmitLuaFiles ?? false,
        };

        // 如果设置了 OutputDirectory 但未显式指定 EmitLuaFiles，默认落盘
        if (opts.OutputDirectory is not null && target.EmitLuaFiles is null && _rootDefaults.EmitLuaFiles is null)
        {
            opts.EmitLuaFiles = true;
        }

        // 收集所有规则（Root -> Target，支持自定义 rule 递归展开）
        var resolvedRules = new List<string>();
        var visitedRules = new HashSet<string>(StringComparer.Ordinal);
        void CollectRules(IEnumerable<string> names)
        {
            foreach (string r in names)
            {
                if (!visitedRules.Add(r)) continue;
                resolvedRules.Add(r);
                if (_customRules.TryGetValue(r, out var custom))
                {
                    CollectRules(custom.SubRules);
                }
            }
        }

        CollectRules(_rootDefaults.Rules);
        CollectRules(target.Rules);

        var onMessageHooks = new List<LuaFunction>();
        var onFileParsedHooks = new List<LuaFunction>();
        var onDiagnosticHooks = new List<LuaFunction>();
        var beforeBuildHooks = new List<LuaFunction>();
        var afterBuildHooks = new List<LuaFunction>();
        var resolvedGenerators = new List<string>();
        var seenGenerators = new HashSet<string>(StringComparer.Ordinal);
        void AddGenUnique(IEnumerable<string> names)
        {
            foreach (string g in names)
            {
                if (seenGenerators.Add(g)) resolvedGenerators.Add(g);
            }
        }

        // 先应用规则（内置 + 自定义规则）
        foreach (string ruleName in resolvedRules)
        {
            ApplyBuiltInRule(ruleName, opts);
            if (_customRules.TryGetValue(ruleName, out var custom))
            {
                foreach (var (dk, dv) in custom.Defines) opts.ComptimeDefines[dk] = dv;
                AddGenUnique(custom.Generators);
                onMessageHooks.AddRange(custom.OnMessageHooks);
                onFileParsedHooks.AddRange(custom.OnFileParsedHooks);
                onDiagnosticHooks.AddRange(custom.OnDiagnosticHooks);
                beforeBuildHooks.AddRange(custom.BeforeBuildHooks);
                afterBuildHooks.AddRange(custom.AfterBuildHooks);
            }
        }

        AddGenUnique(_rootDefaults.Generators);
        AddGenUnique(target.Generators);

        // 应用 defines（Root -> Target）
        foreach (var (k, v) in _rootDefaults.Defines) opts.ComptimeDefines[k] = v;
        foreach (var (k, v) in target.Defines) opts.ComptimeDefines[k] = v;

        // 应用 i18n（Root + Target）
        foreach (var fmt in _rootDefaults.I18nFormats) opts.ExportLocalizationFormats.Add(fmt);
        foreach (var fmt in target.I18nFormats) opts.ExportLocalizationFormats.Add(fmt);

        // 应用诊断抑制（Root + Target）
        foreach (string c in _rootDefaults.SuppressedDiagnostics) opts.Diagnostics.SuppressedCodes.Add(c);
        foreach (string c in target.SuppressedDiagnostics) opts.Diagnostics.SuppressedCodes.Add(c);

        // 汇总钩子（Rule -> Root -> Target）
        onMessageHooks.AddRange(_rootDefaults.OnMessageHooks);
        onMessageHooks.AddRange(target.OnMessageHooks);
        onFileParsedHooks.AddRange(_rootDefaults.OnFileParsedHooks);
        onFileParsedHooks.AddRange(target.OnFileParsedHooks);
        onDiagnosticHooks.AddRange(_rootDefaults.OnDiagnosticHooks);
        onDiagnosticHooks.AddRange(target.OnDiagnosticHooks);
        beforeBuildHooks.AddRange(_rootDefaults.BeforeBuildHooks);
        beforeBuildHooks.AddRange(target.BeforeBuildHooks);
        afterBuildHooks.AddRange(_rootDefaults.AfterBuildHooks);
        afterBuildHooks.AddRange(target.AfterBuildHooks);

        var ws = EraWorkspace.Create(target.Name, opts);

        // 注册源代码生成器（自定义 build.ers generator(...) 与内置 era.* 生成器）
        foreach (string genName in resolvedGenerators)
        {
            if (_customGenerators.TryGetValue(genName, out var customGen))
            {
                var captured = customGen;
                ws.AddAsyncGenerator(captured.Name, async (genCtx, token) =>
                {
                    var luaCtx = BuildGeneratorContextTable(genCtx);
                    foreach (var cb in captured.Callbacks)
                    {
                        await _state.CallAsync(cb, [luaCtx], token);
                    }
                });
            }
            else if (EraBuiltInGenerators.TryCreate(genName, out var builtIn) && builtIn is not null)
            {
                ws.AddGenerator(builtIn);
            }
            else
            {
                throw new ArgumentException($"找不到源代码生成器 '{genName}'（请先通过 generator(\"{genName}\") 定义或使用内置 era.auto_summary / era.erc_catalog）。");
            }
        }

        // 加载 .luarc.json 与外部 Lua 库
        foreach (string rc in _rootDefaults.LuaRcPaths.Concat(target.LuaRcPaths))
        {
            ws.UseLuaRc(rc);
        }

        foreach (string lib in _rootDefaults.LuaLibs.Concat(target.LuaLibs))
        {
            ws.AddLuaLibrary(lib);
        }

        // 解析文件通配符（Root 操作 -> Target 操作，按声明顺序求值 add_files / remove_files）
        var combinedOps = _rootDefaults.FileOps.Concat(target.FileOps);
        foreach (var (fullPath, virtualPath) in EraGlobMatcher.ResolveFiles(_rootBaseDir, combinedOps))
        {
            ws.AddBuildFile(fullPath, virtualPath);
        }

        foreach (var (vpath, src) in _rootDefaults.InlineStrings.Concat(target.InlineStrings))
        {
            ws.AddBuildString(vpath, src);
        }

        // 绑定编译消息拦截器
        if (onMessageHooks.Count > 0 || onFileParsedHooks.Count > 0 || onDiagnosticHooks.Count > 0)
        {
            ws.OnMessageAsync(async (msg, token) =>
            {
                LuaTable? tbl = null;
                LuaTable GetTbl() => tbl ??= EraWorkspaceModule.ToMessageTable(msg);

                foreach (var fn in onMessageHooks)
                {
                    await _state.CallAsync(fn, [GetTbl()], token);
                }

                if (msg.Kind == EraWorkspaceMessageKind.FileParsed && onFileParsedHooks.Count > 0)
                {
                    foreach (var fn in onFileParsedHooks)
                    {
                        await _state.CallAsync(fn, [GetTbl()], token);
                    }
                }

                if (msg.Kind == EraWorkspaceMessageKind.Diagnostic && onDiagnosticHooks.Count > 0)
                {
                    foreach (var fn in onDiagnosticHooks)
                    {
                        await _state.CallAsync(fn, [GetTbl()], token);
                    }
                }
            });
        }

        var prevActive = _activeBuildWorkspace;
        _activeBuildWorkspace = ws;
        try
        {
            if (beforeBuildHooks.Count > 0)
            {
                var ctxTbl = new LuaTable
                {
                    ["target"] = target.Name,
                    ["project"] = _projectName,
                    ["version"] = _projectVersion,
                };
                foreach (var fn in beforeBuildHooks)
                {
                    await _state.CallAsync(fn, [ctxTbl], ct);
                }
            }

            var result = await ws.BuildAsync(ct);
            var report = EraWorkspaceModule.ToReportTable(result);

            if (afterBuildHooks.Count > 0)
            {
                foreach (var fn in afterBuildHooks)
                {
                    await _state.CallAsync(fn, [report], ct);
                }
            }

            return report;
        }
        finally
        {
            _activeBuildWorkspace = prevActive;
        }
    }

    private LuaTable BuildGeneratorContextTable(EraGeneratorContext genCtx)
    {
        var tbl = new LuaTable
        {
            ["workspace"] = genCtx.WorkspaceName,
            ["project"] = _projectName,
            ["version"] = _projectVersion,
        };

        tbl["add_source"] = new LuaFunction((ctx, _) =>
        {
            string hint = ctx.GetArgument<string>(0);
            string src = ctx.GetArgument<string>(1);
            genCtx.AddSource(hint, src);
            return new(ctx.Return());
        });

        tbl["report_error"] = new LuaFunction((ctx, _) =>
        {
            string code = ctx.GetArgument<string>(0);
            string msg = ctx.GetArgument<string>(1);
            genCtx.ReportDiagnostic(code, DiagnosticSeverity.Error, msg);
            return new(ctx.Return());
        });

        tbl["report_warning"] = new LuaFunction((ctx, _) =>
        {
            string code = ctx.GetArgument<string>(0);
            string msg = ctx.GetArgument<string>(1);
            genCtx.ReportDiagnostic(code, DiagnosticSeverity.Warning, msg);
            return new(ctx.Return());
        });

        tbl["configs"] = new LuaFunction((ctx, _) =>
        {
            string? kind = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var k) ? k : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, cfg) in genCtx.GetConfigs(kind))
            {
                var fieldsTbl = new LuaTable();
                foreach (var entry in cfg.Entries)
                {
                    fieldsTbl[entry.Key] = AstExprToLuaValue(entry.Value);
                }

                arr[idx++] = new LuaTable
                {
                    ["kind"] = cfg.Kind,
                    ["key"] = cfg.Key ?? "",
                    ["file"] = file,
                    ["fields"] = fieldsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["classes"] = new LuaFunction((ctx, _) =>
        {
            string? attr = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var a) ? a : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, cls) in genCtx.GetClasses(attr))
            {
                var attrsTbl = new LuaTable();
                for (int i = 0; i < cls.Attributes.Count; i++) attrsTbl[i + 1] = cls.Attributes[i].Name;

                var fieldsTbl = new LuaTable();
                int fIdx = 1;
                foreach (var cp in cls.PrimaryCtorParams)
                {
                    if (cp.AccessModifier is not null) fieldsTbl[fIdx++] = cp.Name;
                }

                var methodsTbl = new LuaTable();
                int mIdx = 1;
                foreach (var m in cls.Members)
                {
                    switch (m)
                    {
                        case ClassFieldMember f: fieldsTbl[fIdx++] = f.Name; break;
                        case ClassPropertyMember p: fieldsTbl[fIdx++] = p.Name; break;
                        case ClassMethodMember mm: methodsTbl[mIdx++] = mm.Name; break;
                    }
                }

                arr[idx++] = new LuaTable
                {
                    ["name"] = cls.Name,
                    ["is_partial"] = cls.IsPartial,
                    ["is_export"] = cls.IsExport,
                    ["file"] = file,
                    ["attributes"] = attrsTbl,
                    ["fields"] = fieldsTbl,
                    ["methods"] = methodsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["enums"] = new LuaFunction((ctx, _) =>
        {
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, en) in genCtx.GetEnums())
            {
                var membersTbl = new LuaTable();
                for (int i = 0; i < en.Members.Count; i++) membersTbl[i + 1] = en.Members[i].Name;
                arr[idx++] = new LuaTable
                {
                    ["name"] = en.Name,
                    ["is_partial"] = en.IsPartial,
                    ["is_export"] = en.IsExport,
                    ["file"] = file,
                    ["members"] = membersTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        tbl["functions"] = new LuaFunction((ctx, _) =>
        {
            string? attr = ctx.HasArgument(0) && ctx.GetArgument(0).TryRead<string>(out var a) ? a : null;
            var arr = new LuaTable();
            int idx = 1;
            foreach (var (file, fn) in genCtx.GetFunctions(attr))
            {
                var attrsTbl = new LuaTable();
                for (int i = 0; i < fn.Attributes.Count; i++) attrsTbl[i + 1] = fn.Attributes[i].Name;
                arr[idx++] = new LuaTable
                {
                    ["name"] = fn.Name,
                    ["is_export"] = fn.IsExport,
                    ["file"] = file,
                    ["attributes"] = attrsTbl,
                };
            }

            return new(ctx.Return(arr));
        });

        return tbl;
    }

    private static LuaValue AstExprToLuaValue(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => s.Value,
        IntLiteralExpr i => (double)i.Value,
        FloatLiteralExpr f => f.Value,
        BoolLiteralExpr b => b.Value,
        UnaryExpr { Operator: "-", Operand: IntLiteralExpr i } => -(double)i.Value,
        UnaryExpr { Operator: "-", Operand: FloatLiteralExpr f } => -f.Value,
        ArrayLiteralExpr arr => BuildArrayTable(arr),
        ObjectLiteralExpr obj => BuildObjectTable(obj),
        _ => LuaValue.Nil,
    };

    private static LuaTable BuildArrayTable(ArrayLiteralExpr arr)
    {
        var t = new LuaTable();
        int idx = 1;
        foreach (var el in arr.Elements)
        {
            if (!el.IsSpread) t[idx++] = AstExprToLuaValue(el.Expression);
        }

        return t;
    }

    private static LuaTable BuildObjectTable(ObjectLiteralExpr obj)
    {
        var t = new LuaTable();
        foreach (var e in obj.Entries)
        {
            if (!e.IsSpread && e.Key is not null) t[e.Key] = AstExprToLuaValue(e.Value);
        }

        return t;
    }

    private static void ApplyBuiltInRule(string ruleName, EraWorkspaceOptions opts)
    {
        switch (ruleName.Trim().ToLowerInvariant())
        {
            case "era.strict_roles":
                opts.StrictFileSeparation = true;
                break;
            case "era.strict_warnings":
                opts.TreatWarningsAsErrors = true;
                break;
            case "era.emit_annotations":
                opts.EmitLuaAnnotations = true;
                break;
            case "era.emit_meta":
                opts.EmitMetaLuaFile = true;
                opts.EmitLuaRcJson = true;
                break;
            case "era.emit_lua":
                opts.EmitLuaFiles = true;
                break;
            case "era.no_emit_lua":
                opts.EmitLuaFiles = false;
                break;
            case "era.no_emit_generated":
                opts.EmitGeneratedSources = false;
                break;
            case "era.no_hints":
                opts.Diagnostics.EnableInfoHints = false;
                opts.Diagnostics.EnableLuaCompatHints = false;
                opts.Diagnostics.EnableUnknownFieldWarnings = false;
                opts.Diagnostics.EnableLocalizationWarnings = false;
                break;
            case "mode.debug":
                opts.ComptimeDefines["DEBUG"] = true;
                opts.ComptimeDefines["RELEASE"] = false;
                break;
            case "mode.release":
                opts.ComptimeDefines["DEBUG"] = false;
                opts.ComptimeDefines["RELEASE"] = true;
                opts.Diagnostics.EnableInfoHints = false;
                break;
        }
    }

    private object? ResolveConfigValue(string name)
    {
        if (_optionOverrides.TryGetValue(name, out var overridden))
        {
            return overridden;
        }

        if (_options.TryGetValue(name, out var opt))
        {
            return opt.DefaultValue;
        }

        return null;
    }

    /// <summary>
    /// <c>build.ers</c> 强类型构建常量枚举单点真源表（零手写字符串、编译期拼写检查 + IDE 自动补全）：
    /// <c>LuaTarget.*</c>、<c>EraRule.*</c>、<c>I18n.*</c>、<c>EraGenerator.*</c>、<c>ConfigKind.*</c>。
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuiltInConstantGroups { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["LuaTarget"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Lua51"] = "lua51",
                ["LuaJIT"] = "luajit",
                ["Lua52"] = "lua52",
                ["Lua53"] = "lua53",
                ["Lua54"] = "lua54",
                ["Luau"] = "luau",
            },
            ["EraRule"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["StrictRoles"] = "era.strict_roles",
                ["StrictWarnings"] = "era.strict_warnings",
                ["EmitAnnotations"] = "era.emit_annotations",
                ["EmitMeta"] = "era.emit_meta",
                ["EmitLua"] = "era.emit_lua",
                ["NoEmitLua"] = "era.no_emit_lua",
                ["NoEmitGenerated"] = "era.no_emit_generated",
                ["NoHints"] = "era.no_hints",
                ["Debug"] = "mode.debug",
                ["Release"] = "mode.release",
            },
            ["I18n"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Json"] = "json",
                ["Po"] = "po",
                ["GodotCsv"] = "godot_csv",
                ["Csv"] = "csv",
                ["Tsv"] = "tsv",
            },
            ["EraGenerator"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AutoSummary"] = "era.auto_summary",
                ["ErcCatalog"] = "era.erc_catalog",
            },
            ["ConfigKind"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Game"] = "game",
                ["Chara"] = "chara",
                ["Talent"] = "talent",
                ["Flag"] = "flag",
                ["Item"] = "item",
                ["Location"] = "location",
            },
        };

    /// <summary>向 Lua 沙箱注入强类型构建常量表（<c>LuaTarget</c>/<c>EraRule</c>/<c>I18n</c>/<c>EraGenerator</c>/<c>ConfigKind</c>）。</summary>
    [EraScript.Attributes.EraIgnore]
    public static void InstallConstantsToLua(LuaState state)
    {
        foreach (var (groupName, members) in BuiltInConstantGroups)
        {
            var tbl = new LuaTable();
            foreach (var (k, v) in members)
            {
                tbl[k] = v;
            }

            state.Environment[groupName] = tbl;
        }
    }

    /// <summary>向编译器 <see cref="HostTypeCatalog"/> 注册强类型构建常量表（成员类型均为 <c>string</c>，错写成员直接触发 <c>ERA206</c>）。</summary>
    [EraScript.Attributes.EraIgnore]
    public static void RegisterConstantsToCatalog(HostTypeCatalog catalog)
    {
        foreach (var (groupName, members) in BuiltInConstantGroups)
        {
            var memberTypes = members.ToDictionary(kv => kv.Key, _ => EraType.String, StringComparer.Ordinal);
            var hostObj = new HostObjectType(groupName, memberTypes);
            catalog.RegisterType(groupName, hostObj);
            catalog.RegisterGlobal(groupName, hostObj);
        }
    }
}
