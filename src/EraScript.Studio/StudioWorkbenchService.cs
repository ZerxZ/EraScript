using System.Text;
using System.Text.Json;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Localization;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Workspace;
using Lua;

namespace EraScript.Studio;

public sealed record StudioAssetSummary(
    IReadOnlyList<string> Backgrounds,
    IReadOnlyDictionary<string, IReadOnlyList<string>> CharacterSprites,
    IReadOnlyList<string> BgmTracks,
    IReadOnlyList<string> SoundEffects,
    JsonElement? CustomManifest);

public sealed record StudioDialogueLineDto(string Speaker, string Expression, string Text);

public sealed record StudioChoiceOptionDto(string Id, string Label, bool Locked, string? LockReason);

public sealed record StudioStateDiffDto(string Target, string Field, string Before, string After);

public sealed record StudioPlaytestResult(
    bool Success,
    IReadOnlyList<StudioDialogueLineDto> Dialogues,
    IReadOnlyList<string> Narrations,
    IReadOnlyList<StudioChoiceOptionDto> LastChoices,
    IReadOnlyList<StudioStateDiffDto> StateDiffs,
    IReadOnlyList<string> Errors);

public sealed record StudioI18nPayload(
    string Format,
    int TotalEntries,
    IReadOnlyList<ParaTranzEntry> Entries,
    IReadOnlyList<string> ValidationWarnings);

public sealed record StudioCharaCoverageDto(
    string CharaKey,
    int TalkCount,
    int EventCount,
    int CommandCount,
    int OtherHookCount,
    int TotalSections);

public sealed record StudioSymbolRefDto(string Path, int Line, string Snippet);

/// <summary>
/// EraScript Studio S2–S4 工作台扩展服务（单一职责）：
/// 涵盖静态素材与 <c>studio.manifest.json</c> 挂载、真 <see cref="EraRuntime"/> 沙箱交互试玩与变量 Diff、
/// 多格式双语翻译台（含 <c>ERA302</c>/<c>ERA303</c> 实时校验）以及角色-口上覆盖率矩阵与全局符号反查。
/// </summary>
public sealed class StudioWorkbenchService
{
    public string ContentRoot { get; }

    public StudioWorkbenchService(string contentRoot)
    {
        ContentRoot = Path.GetFullPath(contentRoot);
    }

    // =========================================================================
    // S2 & S4: 素材目录扫描与宿主自定义 studio.manifest.json 协议
    // =========================================================================

    public StudioAssetSummary LoadAssetsAndManifest()
    {
        string assetsDir = Path.Combine(ContentRoot, "assets");
        var bgs = ScanRelativeFiles(Path.Combine(assetsDir, "bg"), assetsDir);
        var bgm = ScanRelativeFiles(Path.Combine(assetsDir, "bgm"), assetsDir);
        var se = ScanRelativeFiles(Path.Combine(assetsDir, "se"), assetsDir);

        var sprites = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        string charaAssetDir = Path.Combine(assetsDir, "chara");
        if (Directory.Exists(charaAssetDir))
        {
            foreach (string sub in Directory.GetDirectories(charaAssetDir))
            {
                string key = Path.GetFileName(sub);
                sprites[key] = ScanRelativeFiles(sub, assetsDir);
            }
        }

        JsonElement? manifest = null;
        string manifestPath = Path.Combine(ContentRoot, "studio.manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                manifest = doc.RootElement.Clone();
            }
            catch
            {
            }
        }

        return new StudioAssetSummary(bgs, sprites, bgm, se, manifest);
    }

    // =========================================================================
    // S3: 真 EraRuntime + EraSandboxLimits 交互试玩与变量 Diff
    // =========================================================================

    public async Task<StudioPlaytestResult> RunPlaytestAsync(
        string? kojoRelativePath = null,
        string hookName = "Talk",
        IReadOnlyList<string>? choicePicks = null,
        IReadOnlyDictionary<string, double>? favorOverrides = null,
        IReadOnlyDictionary<string, bool>? flagOverrides = null,
        CancellationToken ct = default)
    {
        var dialogues = new List<StudioDialogueLineDto>();
        var narrations = new List<string>();
        var lastChoices = new List<StudioChoiceOptionDto>();
        var errors = new List<string>();

        using var rt = new EraRuntime()
            .UseCoreStd(rngSeed: 2026)
            .UseSandboxLimits(new EraSandboxLimits(MaxSteps: 50_000, ExecutionTimeout: TimeSpan.FromSeconds(3)));

        // 注册通用演出与选项回调（零引擎耦合）
        rt.UseSayHandler((req, _) =>
        {
            string speaker = req.Speaker.TryRead<LuaTable>(out var tbl) && tbl["call_name"].TryRead<string>(out var cn)
                ? cn
                : (tbl is not null && tbl["name"].TryRead<string>(out var n) ? n : "???");
            dialogues.Add(new StudioDialogueLineDto(speaker, req.Expression, req.Text));
            return ValueTask.CompletedTask;
        });

        rt.RegisterFunction("nar", (ctx, _) =>
        {
            narrations.Add(ctx.GetArgument<string>(0));
            return ValueTask.FromResult(0);
        });
        rt.RegisterFunction("trans", (_, _) => ValueTask.FromResult(0));
        rt.RegisterFunction("bgm", (_, _) => ValueTask.FromResult(0));
        rt.RegisterFunction("se", (_, _) => ValueTask.FromResult(0));
        rt.RegisterFunction("camera_zoom", (_, _) => ValueTask.FromResult(0));

        int pickCursor = 0;
        rt.RegisterFunction("ask", (ctx, _) =>
        {
            lastChoices.Clear();
            var opts = ctx.GetArgument<LuaTable>(0);
            int len = opts.ArrayLength;
            string? fallbackId = null;

            for (int i = 1; i <= len; i++)
            {
                if (!opts[i].TryRead<LuaTable>(out var item)) continue;
                string id = item["id"].TryRead<string>(out var sId) ? sId : i.ToString();
                string label = item["label"].TryRead<string>(out var sLbl) ? sLbl : id;
                bool locked = item["locked"].TryRead<bool>(out var bLock) && bLock;
                string? reason = item["reason"].TryRead<string>(out var sRsn) ? sRsn : null;
                lastChoices.Add(new StudioChoiceOptionDto(id, label, locked, reason));
                if (!locked && fallbackId is null) fallbackId = id;
            }

            string chosen = (choicePicks is not null && pickCursor < choicePicks.Count)
                ? choicePicks[pickCursor++]
                : (fallbackId ?? (lastChoices.Count > 0 ? lastChoices[0].Id : ""));
            ctx.Return(chosen);
            return ValueTask.FromResult(1);
        });

        var ws = CreateContentWorkspace(rt.Compiler.Catalog);
        if (!string.IsNullOrWhiteSpace(kojoRelativePath))
        {
            string fullKojo = ResolveSafePath(kojoRelativePath);
            ws.AddBuildFile(fullKojo, kojoRelativePath);
        }
        else if (Directory.Exists(Path.Combine(ContentRoot, "kojo")))
        {
            ws.AddKojoDirectory(Path.Combine(ContentRoot, "kojo"));
        }

        var build = await ws.BuildAsync(ct);
        if (!build.Success)
        {
            foreach (var d in build.Diagnostics) errors.Add(d.ToString());
            return new StudioPlaytestResult(false, dialogues, narrations, lastChoices, [], errors);
        }

        foreach (var cfg in build.Units.Where(u => u.FileKind == EraFileKind.Config))
        {
            await rt.State.DoStringAsync(cfg.CompileResult.LuaCode, cfg.VirtualPath, ct);
        }

        // 水合角色与 world 状态并拍摄初始快照
        var beforeFavor = new Dictionary<string, double>(StringComparer.Ordinal);
        var charaTables = new Dictionary<string, LuaTable>(StringComparer.Ordinal);
        foreach (var charaRec in rt.Configs.GetByKind("chara"))
        {
            if (string.IsNullOrWhiteSpace(charaRec.Key)) continue;
            var tbl = CloneCharacterData(charaRec.Data);
            if (favorOverrides is not null && favorOverrides.TryGetValue(charaRec.Key, out double ov))
            {
                tbl["favor"] = ov;
            }

            double initFav = tbl["favor"].TryRead<double>(out var f) ? f : 0;
            beforeFavor[charaRec.Key] = initFav;
            charaTables[charaRec.Key] = tbl;
            rt.SetCharacter(charaRec.Key, tbl);
        }

        if (charaTables.Count > 0)
        {
            rt.SetCharacter("self", charaTables.Values.First());
        }

        var flagsTbl = new LuaTable();
        if (flagOverrides is not null)
        {
            foreach (var (fk, fv) in flagOverrides) flagsTbl[fk] = fv;
        }

        var world = new LuaTable
        {
            ["day"] = 1,
            ["dp"] = 200,
            ["slot"] = "morning",
            ["flags"] = flagsTbl,
        };
        rt.SetGlobal("world", world);

        foreach (var kojo in build.Units.Where(u => u.FileKind == EraFileKind.Kojo))
        {
            await rt.State.DoStringAsync(kojo.CompileResult.LuaCode, kojo.VirtualPath, ct);
        }

        try
        {
            await rt.Hooks.InvokeAsync(rt.State, hookName, [], stopOnHandled: false, ct: ct);
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            return new StudioPlaytestResult(false, dialogues, narrations, lastChoices, [], errors);
        }

        var diffs = new List<StudioStateDiffDto>();
        foreach (var (key, tbl) in charaTables)
        {
            double afterFav = tbl["favor"].TryRead<double>(out var af) ? af : 0;
            if (Math.Abs(afterFav - beforeFavor[key]) > 1e-6)
            {
                diffs.Add(new StudioStateDiffDto(key, "favor", beforeFavor[key].ToString("G"), afterFav.ToString("G")));
            }
        }

        double afterDp = world["dp"].TryRead<double>(out var dpVal) ? dpVal : 200;
        if (Math.Abs(afterDp - 200) > 1e-6)
        {
            diffs.Add(new StudioStateDiffDto("world", "dp", "200", afterDp.ToString("G")));
        }

        return new StudioPlaytestResult(true, dialogues, narrations, lastChoices, diffs, errors);
    }

    // =========================================================================
    // S3: 双语翻译工作台（加载 / 合并 / 校验 / 保存）
    // =========================================================================

    public async Task<StudioI18nPayload> LoadTranslationsAsync(string? translationFile = null, CancellationToken ct = default)
    {
        var ws = CreateFullProjectWorkspace();
        var build = await ws.BuildAsync(ct);
        var entries = build.ParaTranzEntries.ToList();
        var format = LocalizationFormat.ParaTranzJson;

        if (!string.IsNullOrWhiteSpace(translationFile))
        {
            string full = ResolveSafePath(translationFile);
            format = DetectFormat(full);
            if (File.Exists(full))
            {
                var loaded = LocalizationCodec.Deserialize(await File.ReadAllTextAsync(full, Encoding.UTF8, ct), format);
                var byKey = loaded.ToDictionary(e => e.Key, e => e.Translation, StringComparer.Ordinal);
                entries = entries
                    .Select(e => byKey.TryGetValue(e.Key, out var tr) ? e with { Translation = tr } : e)
                    .ToList();
            }
        }

        var warnings = LocalizationCodec.ValidateTranslations(entries).Select(d => d.ToString()).ToArray();
        return new StudioI18nPayload(format.ToString(), entries.Count, entries, warnings);
    }

    public async Task<StudioI18nPayload> SaveTranslationsAsync(
        string relativeFile,
        IReadOnlyList<ParaTranzEntry> entries,
        CancellationToken ct = default)
    {
        string full = ResolveSafePath(relativeFile);
        var format = DetectFormat(full);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string content = LocalizationCodec.Serialize(entries, format);
        await File.WriteAllTextAsync(full, content, new UTF8Encoding(false), ct);

        var warnings = LocalizationCodec.ValidateTranslations(entries).Select(d => d.ToString()).ToArray();
        return new StudioI18nPayload(format.ToString(), entries.Count, entries, warnings);
    }

    // =========================================================================
    // S3: 角色-口上覆盖率矩阵 & 全局素質/标志引用反查
    // =========================================================================

    public async Task<IReadOnlyList<StudioCharaCoverageDto>> BuildCoverageMatrixAsync(CancellationToken ct = default)
    {
        var ws = CreateFullProjectWorkspace();
        var build = await ws.BuildAsync(ct);

        var charaKeys = new HashSet<string>(ws.Compiler.Catalog.GetConfigKeys("chara"), StringComparer.Ordinal);
        var stats = charaKeys.ToDictionary(
            k => k,
            _ => (Talk: 0, Event: 0, Command: 0, Other: 0, Sections: 0),
            StringComparer.Ordinal);

        foreach (var unit in build.Units.Where(u => u.FileKind == EraFileKind.Kojo && u.CompileResult.Ast is not null))
        {
            string? owner = InferCharaOwnerFromKojoPath(unit.VirtualPath, charaKeys);
            if (owner is null) continue;

            var cur = stats[owner];
            foreach (var decl in unit.CompileResult.Ast!.Declarations.OfType<FunctionDecl>())
            {
                cur.Sections++;
                foreach (var attr in decl.Attributes)
                {
                    switch (attr.Name.ToLowerInvariant())
                    {
                        case "talk": cur.Talk++; break;
                        case "event": cur.Event++; break;
                        case "command": cur.Command++; break;
                        default: cur.Other++; break;
                    }
                }
            }

            stats[owner] = cur;
        }

        return stats
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new StudioCharaCoverageDto(
                kv.Key,
                kv.Value.Talk,
                kv.Value.Event,
                kv.Value.Command,
                kv.Value.Other,
                kv.Value.Sections))
            .ToArray();
    }

    public IReadOnlyList<StudioSymbolRefDto> FindReferences(string symbolKey)
    {
        if (string.IsNullOrWhiteSpace(symbolKey) || !Directory.Exists(ContentRoot)) return [];

        var hits = new List<StudioSymbolRefDto>();
        foreach (string file in Directory.EnumerateFiles(ContentRoot, "*.*", SearchOption.AllDirectories)
                     .Where(EraFileKindExtensions.IsSupportedExtension)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(ContentRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (ContainsWordOrQuoted(line, symbolKey))
                {
                    hits.Add(new StudioSymbolRefDto(rel, i + 1, line.Trim()));
                }
            }
        }

        return hits;
    }

    private static bool ContainsWordOrQuoted(string line, string symbol)
    {
        int idx = 0;
        while ((idx = line.IndexOf(symbol, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !(line[idx - 1] == '_' || char.IsLetterOrDigit(line[idx - 1]));
            int end = idx + symbol.Length;
            bool rightOk = end >= line.Length || !(line[end] == '_' || char.IsLetterOrDigit(line[end]));
            if (leftOk && rightOk) return true;
            idx = end;
        }

        return false;
    }

    private static string? InferCharaOwnerFromKojoPath(string virtualPath, HashSet<string> charaKeys)
    {
        string[] segs = virtualPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segs)
        {
            if (charaKeys.Contains(seg)) return seg;
        }

        return null;
    }

    private EraWorkspace CreateContentWorkspace(Semantics.HostTypeCatalog catalog)
    {
        var ws = EraWorkspace.Create("studio_playtest", new EraWorkspaceOptions
        {
            BaseDirectory = ContentRoot,
            Catalog = catalog,
            TargetLua = LuaTarget.Lua52,
            EmitLuaFiles = false,
            EmitGeneratedSources = false,
        });

        string dataDir = Path.Combine(ContentRoot, "data");
        if (Directory.Exists(dataDir)) ws.AddDataDirectory(dataDir);
        return ws;
    }

    private EraWorkspace CreateFullProjectWorkspace()
    {
        var ws = EraWorkspace.Create("studio_project", new EraWorkspaceOptions
        {
            BaseDirectory = ContentRoot,
            EmitLuaFiles = false,
            EmitGeneratedSources = false,
        });
        if (Directory.Exists(Path.Combine(ContentRoot, "data"))) ws.AddDataDirectory(Path.Combine(ContentRoot, "data"));
        if (Directory.Exists(Path.Combine(ContentRoot, "kojo"))) ws.AddKojoDirectory(Path.Combine(ContentRoot, "kojo"));
        return ws;
    }

    private static LuaTable CloneCharacterData(LuaTable src)
    {
        var dst = new LuaTable();
        foreach (var kv in src) dst[kv.Key] = kv.Value;

        var traitsSet = new LuaTable();
        if (src["talents"].TryRead<LuaTable>(out var talentsArr))
        {
            int len = talentsArr.ArrayLength;
            if (len > 0)
            {
                for (int i = 1; i <= len; i++)
                {
                    if (talentsArr[i].TryRead<string>(out var tName)) traitsSet[tName] = true;
                }
            }
            else
            {
                foreach (var kv in talentsArr) traitsSet[kv.Key] = kv.Value;
            }
        }

        dst["talents"] = traitsSet;
        dst["traits"] = traitsSet;
        return dst;
    }

    private static IReadOnlyList<string> ScanRelativeFiles(string dir, string baseDir)
    {
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(baseDir, f).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static LocalizationFormat DetectFormat(string path)
    {
        string lower = path.ToLowerInvariant();
        if (lower.EndsWith(".godot.csv", StringComparison.Ordinal)) return LocalizationFormat.GodotCsv;
        if (lower.EndsWith(".po", StringComparison.Ordinal)) return LocalizationFormat.GettextPo;
        if (lower.EndsWith(".tsv", StringComparison.Ordinal)) return LocalizationFormat.Tsv;
        if (lower.EndsWith(".csv", StringComparison.Ordinal)) return LocalizationFormat.Csv;
        return LocalizationFormat.ParaTranzJson;
    }

    private string ResolveSafePath(string relativePath)
    {
        string full = Path.GetFullPath(Path.Combine(ContentRoot, relativePath));
        string rootPrefix = ContentRoot.EndsWith(Path.DirectorySeparatorChar)
            ? ContentRoot
            : ContentRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, ContentRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("路径越界：禁止访问项目根目录之外的文件。");
        }

        return full;
    }
}
