using EraScript.Ast;
using EraScript.Localization;
using EraScript.LuaInterop;
using EraScript.Semantics;

namespace EraScript.Workspace.Build;

/// <summary>工作台所有文件写入的唯一入口。检查会话禁用写入，不修改宿主提供的选项。</summary>
internal sealed class WorkspaceOutput(EraWorkspaceOptions options, bool enabled)
{
    public Dictionary<LocalizationFormat, string> LocalizationPaths { get; } = [];
    public string? MetaPath { get; private set; }
    public string? LuaRcPath { get; private set; }

    private string? OutputDirectory => enabled && !string.IsNullOrWhiteSpace(options.OutputDirectory)
        ? options.OutputDirectory : null;

    public async ValueTask WriteGeneratedAsync(EraGeneratedSource source, CancellationToken ct)
    {
        if (options.EmitGeneratedSources && OutputDirectory is { } root)
            await WriteFileAsync(root, source.VirtualPath, source.Source, ct);
    }

    public async ValueTask<string?> WriteLuaAsync(ParsedSource file, string lua, CancellationToken ct)
    {
        if (!options.EmitLuaFiles || OutputDirectory is not { } root) return null;
        string extension = file.Kind switch
        {
            EraFileKind.Config => ".erc.lua",
            EraFileKind.Kojo => ".erk.lua",
            _ => ".lua",
        };
        return await WriteFileAsync(root, Path.ChangeExtension(file.Path.TrimStart('/'), extension), lua, ct);
    }

    private static async ValueTask<string> WriteFileAsync(string root, string relative, string text, CancellationToken ct)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, text, ct);
        return path;
    }

    public async ValueTask WriteProjectAsync(string name, HostTypeCatalog catalog,
        IReadOnlyList<ParaTranzEntry> entries, CancellationToken ct)
    {
        if (OutputDirectory is not { } root) return;
        if (options.ExportLocalizationFormats.Count > 0 && entries.Count > 0)
        {
            Directory.CreateDirectory(root);
            foreach (var fmt in options.ExportLocalizationFormats)
            {
                string filePath = Path.Combine(root, $"{name}{LocalizationCodec.GetFileExtension(fmt)}");
                string content = LocalizationCodec.Serialize(entries, fmt, options.SourceLocale, options.TargetLocale);
                await File.WriteAllTextAsync(filePath, content, ct);
                LocalizationPaths[fmt] = filePath;
            }
        }

        if (options.EmitMetaLuaFile)
        {
            string metaDir = Path.Combine(root, "meta");
            Directory.CreateDirectory(metaDir);
            MetaPath = Path.Combine(metaDir, $"{name}.meta.lua");
            string metaContent = catalog.ExportMetaLua(name);
            await File.WriteAllTextAsync(MetaPath, metaContent, ct);
        }

        if (options.EmitLuaRcJson)
        {
            Directory.CreateDirectory(root);
            LuaRcPath = Path.Combine(root, ".luarc.json");
            string rcJson = LuaRcConfig.GenerateJson(
                options.TargetLua,
                libraries: ["meta"],
                globals: catalog.Globals.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                disableLuaBuiltins: options.DisableLuaBuiltinsInLuaRc);
            await File.WriteAllTextAsync(LuaRcPath, rcJson, ct);
        }
    }
}
