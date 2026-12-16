using EraScript.Lsp.Services;
using Xunit;

namespace EraScript.Tests;

public sealed class LspIndexingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EraIndex-");
    private readonly EraLspWorkspace _workspace = new();
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public void Dispose() => _root.Delete(recursive: true);

    private string Project(string name)
    {
        string directory = _root.CreateSubdirectory(name).FullName;
        File.WriteAllText(Path.Combine(directory, "item.erc"), $"item(\"{name}\")\n    set_name(\"{name}\")");
        return directory;
    }

    // 用宿主注册回调停在扫描中途，不依赖文件数量或执行速度。
    private sealed class ScanGate : IDisposable
    {
        private readonly ManualResetEventSlim _resume = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        public int Calls { get; private set; }

        internal ScanGate(EraLspWorkspace workspace)
        {
            workspace.ConfigureCatalog = _ =>
            {
                Calls++;
                if (Interlocked.Exchange(ref _armed, 0) == 0) return;
                _entered.TrySetResult();
                if (!_resume.Wait(Timeout)) throw new TimeoutException("Index build was never released.");
            };
            Calls = 0;
            _armed = 1;
        }

        internal Task Entered => _entered.Task.WaitAsync(Timeout);
        internal void Release() => _resume.Set();
        public void Dispose() => _resume.Dispose();
    }

    [Fact]
    public async Task CancellingAReplacementKeepsThePublishedProjectAndAnalysis()
    {
        string old = Project("old");
        _workspace.SetWorkspaceRoots([old]);
        using var gate = new ScanGate(_workspace);
        using var cancellation = new CancellationTokenSource();
        var path = Path.Combine(old, "item.erc");
        var scan = _workspace.SetWorkspaceRootsAsync([Project("next")], cancellation.Token);
        await gate.Entered;
        AnalyzedDocument? doc;
        try
        {
            Assert.Equal([old], _workspace.GetWorkspaceRoots());
            doc = _workspace.AnalyzeDocument(path);
            Assert.NotNull(doc);
            Assert.Equal("old", Assert.Single(_workspace.Items).Key);
            cancellation.Cancel();
        }
        finally
        {
            gate.Release();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(Timeout));
        Assert.Same(doc, _workspace.AnalyzeDocument(path));
        Assert.Equal([old], _workspace.GetWorkspaceRoots());
        Assert.Equal("old", Assert.Single(_workspace.Items).Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LatestRootsWinEvenIfAnEarlierBuildFinishesLast(bool asynchronous)
    {
        using var gate = new ScanGate(_workspace);
        var slow = _workspace.SetWorkspaceRootsAsync([Project("slow")]);
        await gate.Entered;
        string newest = Project("newest");
        try
        {
            if (asynchronous)
                Assert.True(await _workspace.SetWorkspaceRootsAsync([newest]).WaitAsync(Timeout));
            else
                _workspace.SetWorkspaceRoots([newest]);
        }
        finally
        {
            gate.Release();
        }
        Assert.False(await slow.WaitAsync(Timeout));
        Assert.Equal([newest], _workspace.GetWorkspaceRoots());
        Assert.Equal("newest", Assert.Single(_workspace.Items).Key);
    }

    [Fact]
    public async Task EditsDuringScanRebaseTheNewProjectOnTheLatestUnsavedText()
    {
        string directory = Project("base");
        string item = Path.Combine(directory, "item.erc");
        _workspace.SetWorkspaceRoots([directory]);
        _workspace.OpenDocument(item, "item(\"tea\")\n    set_name(\"initial\")");
        using var gate = new ScanGate(_workspace);
        var scan = _workspace.SetWorkspaceRootsAsync([directory, Project("extra")]);
        await gate.Entered;
        try
        {
            for (int i = 0; i < 128; i++)
                _workspace.UpdateDocument(item, $"item(\"tea\")\n    set_name(\"version{i}\")");
            Assert.Equal("version127", _workspace.Items["tea"].DisplayName);
            Assert.False(_workspace.Items.ContainsKey("extra"));
        }
        finally
        {
            gate.Release();
        }
        Assert.True(await scan.WaitAsync(Timeout));
        Assert.Equal("version127", _workspace.Items["tea"].DisplayName);
        Assert.True(_workspace.Items.ContainsKey("extra"));
        Assert.DoesNotContain("base", _workspace.Items.Keys);
    }

    [Fact]
    public async Task StoryEditsDoNotRestartAnUnrelatedProjectScan()
    {
        var directory = Project("initial");
        _workspace.SetWorkspaceRoots([directory]);
        using var gate = new ScanGate(_workspace);
        var scan = _workspace.SetWorkspaceRootsAsync([directory, Project("extra")]);
        await gate.Entered;
        string path = Path.Combine(directory, "story.erk");
        try
        {
            for (int i = 0; i < 128; i++) _workspace.UpdateDocument(path, $"@KOJO visit\n    > {i}");
        }
        finally
        {
            gate.Release();
        }
        Assert.True(await scan.WaitAsync(Timeout));
        Assert.Equal(1, gate.Calls);
        Assert.Equal("@KOJO visit\n    > 127", _workspace.AnalyzeDocument(path)!.Text);
    }

    [Fact]
    public async Task FailedHostRegistrationDoesNotPublishAPartialIndex()
    {
        var directory = Project("initial");
        bool fail = false;
        _workspace.ConfigureCatalog = _ =>
        {
            if (fail) throw new InvalidOperationException("Bad host descriptor.");
        };
        _workspace.SetWorkspaceRoots([directory]);
        fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.SetWorkspaceRootsAsync([Project("invalid")]));
        Assert.Equal([directory], _workspace.GetWorkspaceRoots());
        Assert.Equal("initial", Assert.Single(_workspace.Items).Key);
        fail = false;
        Assert.True(await _workspace.SetWorkspaceRootsAsync([Project("recovered")]));
        Assert.Equal("recovered", Assert.Single(_workspace.Items).Key);
    }
}
