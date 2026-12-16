using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using Xunit;

namespace EraScript.Tests;

public sealed class LspReferenceIndexTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EraReferences-");
    private readonly EraLspWorkspace _workspace = new();
    private readonly EraLspFeatures _features;
    private readonly AnalyzedDocument _entry;
    private static readonly LspPosition Cursor = new(0, 15);

    public LspReferenceIndexTests()
    {
        _workspace.SetWorkspaceRoots([_root.FullName]);
        _features = new(_workspace);
        _entry = Open("base.ers", "export const offset = 1");
    }

    private string FilePath(string name) => Path.Combine(_root.FullName, name);

    private AnalyzedDocument Open(string name, string text)
    {
        string uri = EraLspWorkspace.FilePathToUri(FilePath(name));
        _workspace.OpenDocument(uri, text);
        return _workspace.AnalyzeDocument(uri)!;
    }

    private IReadOnlyList<LspLocation> References() => _features.GetReferences(_entry, Cursor);

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void OpenBuffersShadowDiskThenCloseRestoresTheDiskVersion()
    {
        string path = FilePath("consumer.ers");
        File.WriteAllText(path, "return offset");
        Assert.Equal(2, References().Count);
        _workspace.OpenDocument(path, "return offsetExtra // offset");
        Assert.Single(References());
        _workspace.UpdateDocument(path, "return offset + offset");
        Assert.Equal(3, References().Count);
        File.WriteAllText(path, "return 1");
        _workspace.OnFileChangedOnDisk(path);
        Assert.Equal(3, References().Count);
        _workspace.CloseDocument(path);
        Assert.Single(References());
        File.WriteAllText(path, "return offset");
        _workspace.OnFileChangedOnDisk(path);
        Assert.Equal(2, References().Count);
        File.Delete(path);
        _workspace.OnFileChangedOnDisk(path);
        Assert.Single(References());
    }

    [Fact]
    public void NewFilesAndIgnoredFoldersKeepTheSameScopeAsWorkspaceDiscovery()
    {
        Assert.Single(References());
        string path = FilePath("added.ers");
        File.WriteAllText(path, "return offset");
        _workspace.OnFileChangedOnDisk(path);
        Assert.Equal(2, References().Count);
        string ignored = Path.Combine(_root.CreateSubdirectory("dist").FullName, "copy.ers");
        File.WriteAllText(ignored, "return offset");
        _workspace.OnFileChangedOnDisk(ignored);
        Assert.Equal(2, References().Count);
        _workspace.OpenDocument(ignored, "return offset");
        Assert.Equal(3, References().Count);
        _workspace.CloseDocument(ignored);
        Assert.Equal(2, References().Count);
        _workspace.SetWorkspaceRoots([_root.CreateSubdirectory("another").FullName]);
        Assert.Equal(_entry.Uri, Assert.Single(References()).Uri);
    }

    [Fact]
    public void NamesStayCaseSensitiveAndConfigAndStoryEditsRefreshCandidateFiles()
    {
        var item = Open("item.erc", "item(\"offset\")\n    set_name(\"tea\")");
        var story = Open("day.erk", "@KOJO visit\n    > offset Offset offset_1\n    // offset");
        Open("other.ers", "return \"offset\"");
        Assert.Equal(3, References().Count);
        _workspace.UpdateDocument(item.Uri, "item(\"Offset\")\n    set_name(\"tea\")");
        Assert.Equal(2, References().Count);
        _workspace.UpdateDocument(story.Uri, "@KOJO visit\n    > Offset");
        Assert.Single(References());
        _workspace.UpdateDocument(item.Uri, "item(\"offset\")\n    set_name(\"tea\")");
        Assert.Equal(2, References().Count);
    }

    [Fact]
    public void RenameRechecksReplacementOnlyChaptersAndChangedImports()
    {
        var state = Open("start.erk", "@STATE 计数 = 0\n@KOJO start\n    @SET 计数 = 1");
        var page = Open("end.erk", "@STATE bonus = 0\n@KOJO end");
        Assert.NotNull(_features.RenameSymbol(state, new(0, 8), "积分"));
        _workspace.UpdateDocument(page.Uri, "@STATE 积分 = 0\n@KOJO end");
        Assert.Null(_features.RenameSymbol(state, new(0, 8), "积分"));
        _workspace.CloseDocument(page.Uri);
        Assert.NotNull(_features.RenameSymbol(state, new(0, 8), "积分"));

        var library = Open("one.erk", "@FRAGMENT intro\n    > 欢迎");
        Open("two.erk", library.Text);
        var caller = Open("use.erk", "@IMPORT { intro } FROM \"./one.erk\"\n@KOJO visit\n    @CALL intro");
        Assert.Equal(3, _features.GetReferences(library, new(0, 11)).Count);
        _workspace.UpdateDocument(caller.Uri, caller.Text.Replace("one.erk", "two.erk"));
        Assert.Single(_features.GetReferences(library, new(0, 11)));
    }

    [Fact]
    public void CancelledQueriesLeaveColdAndWarmLookupsUsable()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => _features.GetReferences(_entry, Cursor, true, source.Token));
        Assert.Single(References());
        var other = Open("user.ers", "return offset");
        Assert.ThrowsAny<OperationCanceledException>(() => _features.RenameSymbol(_entry, Cursor, "speed", source.Token));
        var changes = _features.RenameSymbol(_entry, Cursor, "speed")!.Changes;
        Assert.Equal(2, changes.Count);
        Assert.Equal("speed", Assert.Single(changes[other.Uri]).NewText);
    }

    [Fact]
    public void CancellationDuringTheLastCandidateDoesNotReturnPartialLocations()
    {
        using var source = new CancellationTokenSource();
        _workspace.ConfigureCatalog = _ => source.Cancel();
        File.WriteAllText(FilePath("story.erk"), "@KOJO visit\n    > offset");
        Assert.False(source.IsCancellationRequested);
        Assert.ThrowsAny<OperationCanceledException>(() => _features.GetReferences(_entry, Cursor, true, source.Token));
        Assert.Equal(2, References().Count);
    }

    [Fact]
    public void RenameRejectsStalePositionsBeforeAndDuringSearch()
    {
        _workspace.ConfigureCatalog = _ => _workspace.UpdateDocument(_entry.Uri, "export const total = 1");
        File.WriteAllText(FilePath("story.erk"), "@KOJO visit\n    > offset");
        Assert.Null(_features.RenameSymbol(_entry, Cursor, "speed"));
        Assert.Null(_features.RenameSymbol(_entry, Cursor, "speed"));
        Assert.Equal("export const total = 1", _workspace.GetDocumentText(_entry.FilePath));
    }

    [Fact]
    public async Task ParallelReadersConvergeAfterContinuousEdits()
    {
        var consumer = Open("consumer.ers", "return offset");
        Assert.Equal(2, References().Count);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 128; i++)
            {
                var hits = References();
                Assert.InRange(hits.Count, 1, 2);
                Assert.Equal(_entry.Uri, hits[0].Uri);
            }
        })).ToArray();
        for (int i = 0; i < 256; i++)
            _workspace.UpdateDocument(consumer.Uri, i % 2 == 0 ? "return offset" : "return 0");
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(References());
        _workspace.UpdateDocument(consumer.Uri, "return offset");
        Assert.Equal(2, References().Count);
    }
}
