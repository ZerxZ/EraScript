using EraScript.Visual;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private const string StageManifestName = "stage-resources.json";
    private readonly Dictionary<string, ErkResourceManifest?> _stageManifests = new(StringComparer.OrdinalIgnoreCase);

    internal ErkResourceManifest? StageResources(AnalyzedDocument doc)
    {
        lock (_sync)
            return ProjectFiles(doc.FilePath).NearestManifest(StageManifestName, _stageManifests, ErkResourceManifest.Parse);
    }
}
