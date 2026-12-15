using System.Text.Json;
using EraScript.Config;
using EraScript.Visual;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private const string StageManifestName = "stage-resources.json";
    private readonly Dictionary<string, ErkResourceManifest?> _stageManifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<EraConfigKindDescriptor>?> _configSchemas = new(StringComparer.OrdinalIgnoreCase);

    internal ErkResourceManifest? StageResources(AnalyzedDocument doc) =>
        NearestManifest(doc.FilePath, StageManifestName, _stageManifests, ErkResourceManifest.Parse);

    // 嵌入式宿主已经声明完整契约，不用工作区中的文本覆盖它。
    private IReadOnlyList<EraConfigKindDescriptor>? ConfigSchema(string path) =>
        ConfigureCatalog is null ? NearestManifest(path, EraConfigSchema.FileName, _configSchemas, EraConfigSchema.Parse) : null;

    // 资源和配置目录遵循同一条 VFS 边界，最近的同名清单优先。
    private T? NearestManifest<T>(string filePath, string name, Dictionary<string, T?> cache,
        Func<string, T> parse) where T : class
    {
        lock (_sync)
        {
            var files = ProjectFiles(filePath);
            string directory = Path.GetDirectoryName(files.Entry.Virtual)?.Replace('\\', '/') ?? "";
            while (true)
            {
                string candidate = directory.Length == 0 ? name : $"{directory}/{name}";
                string? path = files.FileSystem.TryResolvePhysicalPath(candidate);
                if (path == null) return null;
                if (cache.TryGetValue(path, out var cached)) return cached;
                try
                {
                    if (_openDocuments.ContainsKey(path) || files.FileSystem.FileExists(candidate))
                    {
                        string? json = files.Read(new(path, candidate));
                        return cache[path] = json == null ? null : parse(json);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                    UnauthorizedAccessException)
                {
                    // 正在编辑的清单可能暂时无效；不能回退到另一个项目的同名键。
                    return cache[path] = null;
                }
                if (directory.Length == 0) return null;
                int slash = directory.LastIndexOf('/');
                directory = slash < 0 ? "" : directory[..slash];
            }
        }
    }
}
