using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class WorkspaceModuleTests
{
    [Fact]
    public async Task OrderRespectsDependenciesAndUsesInputOrderForReadyFiles()
    {
        var workspace = EraWorkspace.Create("ordering")
            .AddBuildString("main.ers", """
                import { value } from "./lib.ers"
                export const result = value
                """)
            .AddBuildString("first.ers", "return 1")
            .AddBuildString("lib.ers", "export const value = 2")
            .AddBuildString("last.ers", "return 3");

        var build = await workspace.BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        Assert.Equal(["first.ers", "lib.ers", "main.ers", "last.ers"], build.Units.Select(u => u.VirtualPath));
    }

    [Fact]
    public async Task CycleReportsTheClosingImportAndLeavesIndependentFilesBuildable()
    {
        var workspace = EraWorkspace.Create("cycle")
            .AddBuildString("a.ers", "import { b } from \"./b.ers\"\nexport const a = 1")
            .AddBuildString("b.ers", "\nimport { a } from \"./a.ers\"\nexport const b = 2")
            .AddBuildString("other.ers", "return 3");

        var build = await workspace.BuildAsync();
        var cycle = Assert.Single(build.Diagnostics, d => d.Code == "ERA220");
        Assert.Equal("b.ers", cycle.Span.FilePath);
        Assert.Equal(2, cycle.Span.Line);
        Assert.Contains("a.ers -> b.ers -> a.ers", cycle.Message);
        Assert.True(build.Units.Single(u => u.VirtualPath == "other.ers").CompileResult.Success);
    }

    [Fact]
    public async Task GeneratedInputsShareDeduplicationAndOrderingWithQueuedFiles()
    {
        var workspace = EraWorkspace.Create("generation")
            .AddBuildString("intro.erk", "@TALK\n@KOJO opening\n    aria: 欢迎光临！[WAIT 0.25]")
            .AddBuildString("generated/main.ers", "export const value = 1")
            .AddGenerator("example", context =>
            {
                context.AddSource("MAIN.ers", "invalid +");
                context.AddSource("extra.ers", "return 2");
                context.AddSource("item.erc", "item(\"coffee\")\n    set_price(10)");
            });
        var build = await workspace.BuildAsync();

        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        Assert.Equal(["generated/main.ers", "generated/extra.ers", "generated/item.erc", "intro.erk"],
            build.Units.Select(u => u.VirtualPath));
        Assert.Equal(3, build.GeneratedSources!.Count);
    }

    [Fact]
    public async Task ConfigErrorsKeepTheirOwnLocationAndDoNotDuplicateMissingBases()
    {
        var workspace = EraWorkspace.Create("config")
            .AddBuildString("first.erc", "chara(\"aria\")\n    set_id(5)")
            .AddBuildString("second.erc", """
                chara("mika")
                    extends("absent")
                    set_id(5)
                """);

        var build = await workspace.BuildAsync();
        var missing = Assert.Single(build.Diagnostics, d => d.Code == "ERA229");
        var duplicate = Assert.Single(build.Diagnostics, d => d.Code == "ERA228");
        Assert.Equal(("second.erc", 2), (missing.Span.FilePath, missing.Span.Line));
        Assert.Equal(("second.erc", 3), (duplicate.Span.FilePath, duplicate.Span.Line));
        Assert.Contains("first.erc", duplicate.Message);
    }

    [Fact]
    public async Task ReloadFollowsTheNewImportAfterRetargetingAModule()
    {
        var reload = new EraHotReloadManager()
            .SetFile("a.ers", "export const value = 1")
            .SetFile("b.ers", "export const value = 2")
            .SetFile("use.ers", "import { value } from \"./a.ers\"\nexport const result = value")
            .SetFile("app.ers", "import { result } from \"./use.ers\"\nreturn result");
        Assert.True((await reload.BuildInitialAsync()).Success);

        var retargeted = await reload.ApplyChangeAsync("use.ers",
            "import { value } from \"./b.ers\"\nexport const result = value");
        Assert.Equal(["use.ers", "app.ers"], retargeted.RecompiledFiles);
        var irrelevant = await reload.ApplyChangeAsync("a.ers", "export const value = 3");
        Assert.Equal(["a.ers"], irrelevant.RecompiledFiles);
        var affected = await reload.ApplyChangeAsync("b.ers", "export const value = 4");
        Assert.True(affected.Success, string.Join("\n", affected.Diagnostics));
        Assert.Equal(["b.ers", "use.ers", "app.ers"], affected.RecompiledFiles);
    }
}
