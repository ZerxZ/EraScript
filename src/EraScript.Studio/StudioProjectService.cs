using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Semantics;
using EraScript.Visual;
using EraScript.Workspace;

namespace EraScript.Studio;

public sealed class StudioFileNode
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string FileKind { get; set; } = "Script";
    public string Group { get; set; } = "scripts";
}

public sealed class StudioProjectPayload
{
    public string RootPath { get; set; } = "";
    public List<StudioFileNode> Files { get; set; } = [];
    public StudioProjectMetadata Metadata { get; set; } = new();
}

public sealed class StudioFilePayload
{
    public string Path { get; set; } = "";
    public string FileKind { get; set; } = "Script";
    public string Source { get; set; } = "";
    public ErkVisualDocument? ErkDoc { get; set; }
    public ErcVisualDocument? ErcDoc { get; set; }
    public ErkStageSnapshot? StageSnapshot { get; set; }
    public string CompiledLua { get; set; } = "";
    public List<VisualDiagnosticDto> Diagnostics { get; set; } = [];
}

/// <summary>
/// 引擎无关的 EraScript Studio 项目服务：管理工作区目录、实时同步 <c>.erc</c> 元数据到编译器白名单，
/// 并提供 <c>.erk</c>/<c>.erc</c> 双向解析、序列化、流程图与舞台快照能力。
/// </summary>
public sealed class StudioProjectService
{
    public string ContentRoot { get; }

    public StudioProjectService(string contentRoot)
    {
        ContentRoot = Path.GetFullPath(contentRoot);
    }

    public StudioProjectPayload LoadProjectOverview()
    {
        var (_, metadata) = BuildLiveCatalogAndMetadata();
        var files = new List<StudioFileNode>();

        if (Directory.Exists(ContentRoot))
        {
            foreach (string fullPath in Directory.EnumerateFiles(ContentRoot, "*.*", SearchOption.AllDirectories)
                         .Where(EraFileKindExtensions.IsSupportedExtension)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(ContentRoot, fullPath).Replace('\\', '/');
                if (rel.StartsWith("lua_interop/", StringComparison.OrdinalIgnoreCase)) continue;

                var kind = EraFileKindExtensions.FromFilePath(rel);
                string group = kind switch
                {
                    EraFileKind.Config => "data",
                    EraFileKind.Kojo => "kojo",
                    _ => "scripts",
                };
                files.Add(new StudioFileNode
                {
                    Path = rel,
                    Name = Path.GetFileName(rel),
                    FileKind = kind.ToString(),
                    Group = group,
                });
            }
        }

        return new StudioProjectPayload
        {
            RootPath = ContentRoot,
            Files = files,
            Metadata = metadata,
        };
    }

    public StudioFilePayload OpenFile(string relativePath, string? activeBlockId = null)
    {
        string full = ResolveSafePath(relativePath);
        string source = File.ReadAllText(full);
        return AnalyzeSource(relativePath, source, activeBlockId);
    }

    public StudioFilePayload AnalyzeSource(string relativePath, string source, string? activeBlockId = null)
    {
        string normalized = relativePath.Replace('\\', '/');
        var kind = EraFileKindExtensions.FromFilePath(normalized);
        var (catalog, metadata) = BuildLiveCatalogAndMetadata();
        var charaNames = metadata.Characters.ToDictionary(
            c => c.Key,
            c => !string.IsNullOrWhiteSpace(c.CallName) ? c.CallName : c.Name,
            StringComparer.OrdinalIgnoreCase);

        var compiler = new EraCompiler(catalog);
        var compiled = compiler.Compile(source, normalized, useCache: false, emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua54, emitLuaAnnotations: true));
        var diags = compiled.Diagnostics.Select(d => new VisualDiagnosticDto
        {
            Code = d.Code,
            Severity = d.Severity.ToString(),
            Message = d.Message,
            Line = d.Span.Line,
            Column = d.Span.Column,
        }).ToList();

        var payload = new StudioFilePayload
        {
            Path = normalized,
            FileKind = kind.ToString(),
            Source = source,
            CompiledLua = compiled.LuaCode,
            Diagnostics = diags,
        };

        if (kind == EraFileKind.Kojo)
        {
            var erkDoc = ErkVisualCodec.FromSource(source, normalized, catalog);
            payload.ErkDoc = erkDoc;
            payload.StageSnapshot = ErkVisualCodec.BuildStageSnapshot(erkDoc, activeBlockId, charaNames);
            payload.Diagnostics = erkDoc.Diagnostics;
        }
        else if (kind == EraFileKind.Config)
        {
            var ercDoc = ErcVisualCodec.FromSource(source, normalized, catalog);
            payload.ErcDoc = ercDoc;
            payload.Diagnostics = ercDoc.Diagnostics;
        }

        return payload;
    }

    public StudioFilePayload SerializeErk(string relativePath, ErkVisualDocument doc, string? activeBlockId = null)
    {
        string source = ErkVisualCodec.ToSource(doc);
        return AnalyzeSource(relativePath, source, activeBlockId);
    }

    public StudioFilePayload SerializeErc(string relativePath, ErcVisualDocument doc)
    {
        string source = ErcVisualCodec.ToSource(doc);
        return AnalyzeSource(relativePath, source);
    }

    public StudioFilePayload SaveFile(string relativePath, string source, string? activeBlockId = null)
    {
        string full = ResolveSafePath(relativePath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(full, source);
        return AnalyzeSource(relativePath, source, activeBlockId);
    }

    public StudioFilePayload CreateFile(string relativePath, string kind)
    {
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string full = ResolveSafePath(normalized);
        if (File.Exists(full))
        {
            return OpenFile(normalized);
        }

        string stem = Path.GetFileNameWithoutExtension(normalized);
        string safeIdent = SanitizeIdent(stem);
        string template = kind.Equals("Kojo", StringComparison.OrdinalIgnoreCase) || normalized.EndsWith(".erk", StringComparison.OrdinalIgnoreCase)
            ? $$"""
              // {{normalized}}

              @TALK(PRIORITY: 150)
              @KOJO {{safeIdent}}
                  轻柔的微风吹过窗边。
                  (smile): 你好，{player}！今天也请多指教。

                  @CHOICE "greet" 微笑回应
                      (happy): 很高兴见到你！
                      @DO self.favor += 5
                  @CHOICE "later" 稍后再聊
                      (normal): 好的，有需要随时叫我。

                  @RETURN true
              """
            : $$"""
              // {{normalized}}

              include "../base_defaults.erc"

              chara {{safeIdent}} {
                  id: 1099,
                  name: "{{stem}}",
                  call_name: "{{stem}}",
                  bio: "新建角色档案。",
                  add_talents: ["gentle"],
                  favor: 10,
              }
              """;

        return SaveFile(normalized, template);
    }

    private (HostTypeCatalog Catalog, StudioProjectMetadata Metadata) BuildLiveCatalogAndMetadata()
    {
        var catalog = HostTypeCatalog.CreateDefault();
        // 同步 CoreStd 与常见演出函数，避免 .erk 内 DO bgm(...) / Math.floor(...) 误报
        catalog.RegisterGlobal("bgm", new FunctionType([("track", EraType.String, false)], EraType.Void));
        catalog.RegisterGlobal("sfx", new FunctionType([("clip", EraType.String, false)], EraType.Void));
        catalog.RegisterGlobal("camera_zoom", new FunctionType([("scale", EraType.Float, false)], EraType.Void));
        catalog.RegisterGlobal("Math", new HostObjectType("Math", new Dictionary<string, EraType>(StringComparer.Ordinal)
        {
            ["floor"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["ceil"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["round"] = new FunctionType([("v", EraType.Float, false)], EraType.Int),
            ["clamp"] = new FunctionType([("v", EraType.Float, false), ("min", EraType.Float, false), ("max", EraType.Float, false)], EraType.Float),
            ["abs"] = new FunctionType([("v", EraType.Float, false)], EraType.Float),
            ["min"] = new FunctionType([("a", EraType.Float, false), ("b", EraType.Float, false)], EraType.Float),
            ["max"] = new FunctionType([("a", EraType.Float, false), ("b", EraType.Float, false)], EraType.Float),
        }));

        var metadata = new StudioProjectMetadata();
        if (Directory.Exists(ContentRoot))
        {
            var ercFiles = Directory.EnumerateFiles(ContentRoot, "*.erc", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

            foreach (string file in ercFiles)
            {
                string rel = Path.GetRelativePath(ContentRoot, file).Replace('\\', '/');
                if (rel.StartsWith("lua_interop/", StringComparison.OrdinalIgnoreCase)) continue;
                string src = File.ReadAllText(file);
                var doc = ErcVisualCodec.FromSource(src, rel, catalog);

                foreach (var blk in doc.Blocks)
                {
                    if (blk.Kind.Equals("talent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.Key))
                    {
                        var (parsedFile, _) = Parsing.EraParser.Parse(src, rel, catalog);
                        var talentAst = parsedFile?.Declarations.OfType<ConfigDecl>()
                            .FirstOrDefault(c => c.Kind == "talent" && c.Key == blk.Key);
                        var def = talentAst is not null
                            ? HostTypeCatalog.ParseTalentDefinitionFromConfig(talentAst)
                            : new EraTalentDefinition(blk.Key);
                        catalog.RegisterTalent(def);
                        metadata.Talents.Add(new StudioNamedEntry
                        {
                            Key = blk.Key,
                            Name = def.DisplayName ?? GetStr(blk, "name") ?? blk.Key,
                            Desc = GetStr(blk, "desc") ?? "",
                            Kind = def.Kind.ToString().ToLowerInvariant(),
                            Min = def.Min,
                            Max = def.Max,
                            Values = def.AllowedValues?.ToList(),
                            Labels = def.Labels?.ToDictionary(kv => kv.Key, kv => kv.Value),
                        });
                    }
                    else if (blk.Kind.Equals("chara", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.Key))
                    {
                        if (catalog.NamedTypes.TryGetValue("Chara", out var charaType))
                        {
                            catalog.RegisterGlobal(blk.Key, charaType);
                        }

                        var talents = new List<string>();
                        var tField = blk.Fields.FirstOrDefault(f => f.Key is "talents" or "add_talents");
                        if (tField?.ArrayValues is not null) talents.AddRange(tField.ArrayValues);

                        metadata.Characters.Add(new StudioCharacterSummary
                        {
                            Key = blk.Key,
                            Name = GetStr(blk, "name") ?? blk.Key,
                            CallName = GetStr(blk, "call_name") ?? GetStr(blk, "name") ?? blk.Key,
                            Bio = GetStr(blk, "bio") ?? "",
                            Favor = blk.Fields.FirstOrDefault(f => f.Key == "favor")?.NumberValue ?? 0,
                            Talents = talents,
                            FilePath = rel,
                        });
                    }
                    else if (blk.Kind.Equals("location", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.Key))
                    {
                        metadata.Locations.Add(new StudioNamedEntry
                        {
                            Key = blk.Key,
                            Name = GetStr(blk, "name") ?? blk.Key,
                            Desc = GetStr(blk, "desc") ?? "",
                        });
                    }
                    else if (blk.Kind.Equals("item", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.Key))
                    {
                        metadata.Items.Add(new StudioNamedEntry
                        {
                            Key = blk.Key,
                            Name = GetStr(blk, "name") ?? blk.Key,
                            Desc = GetStr(blk, "desc") ?? "",
                        });
                    }
                    else if (blk.Kind.Equals("flag", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(blk.Key))
                    {
                        metadata.Flags.Add(new StudioNamedEntry
                        {
                            Key = blk.Key,
                            Name = GetStr(blk, "name") ?? blk.Key,
                            Desc = GetStr(blk, "desc") ?? "",
                        });
                    }
                }
            }
        }

        // 补充默认白名单素質与表情
        var seenTalents = new HashSet<string>(metadata.Talents.Select(t => t.Key), StringComparer.Ordinal);
        foreach (string t in catalog.TalentKeys.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (seenTalents.Add(t))
            {
                metadata.Talents.Add(new StudioNamedEntry { Key = t, Name = t, Desc = "内置白名单素質", Kind = "bool" });
            }
        }

        metadata.Expressions = catalog.DefaultExpressions.OrderBy(e => e, StringComparer.Ordinal).ToList();
        return (catalog, metadata);
    }

    private static string? GetStr(ErcDataBlock blk, string key) =>
        blk.Fields.FirstOrDefault(f => f.Key == key)?.StringValue;

    private string ResolveSafePath(string relativePath)
    {
        string clean = relativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(ContentRoot, clean));
        if (!full.StartsWith(ContentRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"非法路径（超出内容根目录）: {relativePath}");
        }

        return full;
    }

    private static string SanitizeIdent(string raw)
    {
        var chars = raw.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray();
        return chars.Length > 0 ? new string(chars) : "new_entry";
    }
}
