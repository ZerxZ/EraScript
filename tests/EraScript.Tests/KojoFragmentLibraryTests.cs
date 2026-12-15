using EraScript.FileSystem;
using EraScript.Cli;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class KojoFragmentLibraryTests
{
    private const string Library = """
        @TEXT
            name: 书店
        @ALIAS 店长 = mei.smile
        @FRAGMENT greet(guest: string, drink: string = "茶", count: int = 1)
            店长: {#name} {guest} {drink} × {count}
        """;
    private const string Story = """
        @IMPORT { greet } FROM "shop.erk"
        @TEXT
            name: 车站
        @TALK
        @KOJO opening
            @CALL greet(count: 2, guest: "星")
            mei: {#name}
            @JUMP greet("月")
        """;

    [Fact]
    public async Task LateImportsCaptureTheirBindingAndCompileCacheDoesNotHideSignatureChanges()
    {
        const string scene = """
            @TALK
            @KOJO opening
                @CALL greet(guest: "星")
            @IMPORT { greet } FROM "shop.erk"
            """;
        using var vm = new EraRuntime().UseModuleResolver(_ => Library);
        vm.SetCharacter("mei", new Lua.LuaTable());
        await vm.LoadKojoAsync(scene, "scene.erk");
        await vm.Hooks.InvokeAsync(vm.State, "Talk", []);
        Assert.Equal("书店 星 茶 × 1", Assert.Single(vm.SayHistory).Text);
        var changed = vm.Compiler.Compile(scene, "scene.erk", fragmentResolver: _ => Library.Replace("guest", "visitor"));
        Assert.Contains(changed.Diagnostics, d => d.Message.Contains("guest"));
    }

    [Fact]
    public async Task CliRequiresAnExplicitRootForSiblingLibraries()
    {
        var root = Directory.CreateTempSubdirectory("erk-import-");
        try
        {
            string entry = Path.Combine(root.CreateSubdirectory("scenes").FullName, "main.erk");
            File.WriteAllText(entry, Story.Replace("shop.erk", "../shop.erk"));
            File.WriteAllText(Path.Combine(root.FullName, "shop.erk"), Library);
            using var output = new StringWriter();
            using var errors = new StringWriter();
            Assert.Equal(1, await EraCliRunner.RunAsync(["preview", entry], output, errors));
            Assert.DoesNotContain("书店", output.ToString());
            Assert.Equal(0, await EraCliRunner.RunAsync(["preview", entry, "--root", root.FullName], output, errors));
            Assert.Contains("书店 星 茶 × 2", output.ToString());
            Assert.Contains("../shop.erk:", output.ToString());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task BundleUsesTheImportingDirectoryToDisambiguateSameNamedLibraries()
    {
        const string import = "@IMPORT { greet } FROM \"./shop.erk\"";
        var workspace = EraWorkspace.Create("bundled")
            .AddBuildString("mei.erc", "chara(\"mei\")\n    set_expressions(normal)");
        foreach (var district in new[] { "east", "west" })
        {
            workspace.AddBuildString($"{district}/shop.erk", $"@FRAGMENT greet\n    mei: {district}");
            workspace.AddBuildString($"{district}/scene.erk", import + "\n@TALK\n@KOJO open\n    @CALL greet");
        }
        var build = await workspace.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        var bytes = EraBundle.FromBuildResult(build).ToBytes();
        Assert.Equal(3, bytes[4]);
        var bundle = EraBundle.FromBytes(bytes);
        using var runtime = new EraRuntime();
        runtime.SetCharacter("mei", new Lua.LuaTable());
        await runtime.LoadBundleAsync(bundle);
        await runtime.Hooks.InvokeAsync(runtime.State, "Talk", [], stopOnHandled: false);
        Assert.Equal(["east", "west"], runtime.SayHistory.Select(x => x.Text).Order());
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadBundleAsync(bundle);
            Assert.Equal(2, await vm.InvokeHooksAsync("Talk"));
            Assert.Equal(["east", "west"], vm.SayHistory.Select(x => x.Text).Order());
        }
    }

    [Fact]
    public async Task RelativeLibraryUsesTheStoryDirectoryInTheMountedFileSystem()
    {
        var files = new EraMemoryFileSystem(readOnly: true).AddFile("intro/shop.erk", Library);
        using var vm = new EraRuntime().UseFileSystem(files);
        vm.SetCharacter("mei", new Lua.LuaTable());
        await vm.LoadKojoAsync(Story.Replace("shop.erk", "./shop.erk"), "intro/story.erk");
        await vm.Hooks.InvokeAsync(vm.State, "Talk", []);
        Assert.Equal(["书店 星 茶 × 2", "车站", "书店 月 茶 × 1"], vm.SayHistory.Select(x => x.Text));
    }

    [Fact]
    public async Task ShareNamedCallsAndFileLocalTextWithoutInstallingHooks()
    {
        static string? Resolve(string path) => path == "shop.erk" ? Library : null;
        string[] expected = ["书店 星 茶 × 2", "车站", "书店 月 茶 × 1"];
        var doc = ErkVisualCodec.FromSource(Story, "story.erk", fragmentResolver: Resolve);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        var preview = ErkVisualCodec.PreviewRoute(doc);
        Assert.Equal(ErkPreviewStop.End, preview.Stop);
        Assert.Equal(expected, preview.Lines.Select(x => x.Text));
        Assert.Equal(["shop.erk", "story.erk", "shop.erk"], preview.Lines.Select(x => x.FilePath));
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.UseModuleResolver(Resolve);
            vm.SetCharacter("mei", backend.CreateTable());
            await vm.LoadKojoAsync(Story, "story.erk");
            Assert.Equal(1, await vm.InvokeHooksAsync("Talk"));
            Assert.Equal(expected, vm.SayHistory.Select(x => x.Text));
        }
    }

    [Fact]
    public async Task WorkspaceRebindsWithImportedSignatures()
    {
        var result = await EraWorkspace.Create("library")
            .AddBuildString("story.erk", Story).AddBuildString("shop.erk", Library).CheckAsync();
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var compiler = new EraCompiler();
        var bad = compiler.Compile(Story.Replace("count:", "missing:"), "story.erk", fragmentResolver: _ => Library);
        Assert.Contains(bad.Diagnostics, d => d.Message.Contains("missing"));
        Assert.False(compiler.Compile(Story + "\n@FRAGMENT greet\n    > duplicate", "story.erk",
            fragmentResolver: _ => Library).Success);
        Assert.False(compiler.Compile(Story, "story.erk", fragmentResolver: _ => Library + "\n@TALK\n@KOJO other\n    > Hello").Success);
    }
}
