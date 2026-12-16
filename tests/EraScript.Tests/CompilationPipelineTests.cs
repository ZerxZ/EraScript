using EraScript.CodeGen;
using EraScript.Localization;
using EraScript.Semantics;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class CompilationPipelineTests
{
    [Fact]
    public void CacheKeysPreserveExactEditorTextIncludingIncompleteSurrogatePairs()
    {
        var compiler = new EraCompiler();
        const string fragment = "return \"店长\uD83D\"";
        const string replacement = "return \"店长\uFFFD\"";
        var partial = compiler.Compile(fragment);
        Assert.True(partial.Success);
        var other = compiler.Compile(replacement);
        Assert.NotSame(partial, other);
        AssertEquivalent(compiler.Compile(replacement, useCache: false), other);
        Assert.Same(partial, compiler.Compile(new string(fragment.AsSpan())));
        Assert.NotSame(partial, compiler.Compile(fragment, "other.ers"));
        Assert.NotSame(partial, compiler.Compile(fragment, emitOptions: new(EmitLuaAnnotations: true)));
        compiler.ClearCache();
        Assert.NotSame(partial, compiler.Compile(fragment));
    }

    private static void AssertEquivalent(EraCompileResult expected, EraCompileResult actual)
    {
        Assert.Equal(expected.Success, actual.Success);
        Assert.Equal(expected.FileKind, actual.FileKind);
        Assert.Equal(expected.Diagnostics.ToArray(), actual.Diagnostics.ToArray());
        Assert.Equal(expected.ParaTranzEntries.ToArray(), actual.ParaTranzEntries.ToArray());
        Assert.Equal(expected.LuaCode, actual.LuaCode);
        Assert.Equal(expected.SourceMap.FilePath, actual.SourceMap.FilePath);
        Assert.Equal(expected.SourceMap.LineMappings.ToArray(), actual.SourceMap.LineMappings.ToArray());
        Assert.Equal(expected.SourceMap.IdentifierMappings.ToArray(), actual.SourceMap.IdentifierMappings.ToArray());
        Assert.NotNull(actual.Ast);
        Assert.NotNull(actual.TypeInfo);
    }

    [Theory]
    [InlineData("calc.ers", "export function 价格(): int { return 42 }")]
    [InlineData("items.erc", "item(\"coffee\")\n    set_name(\"拿铁\")\n    set_price(30)")]
    [InlineData("talk.erk", "@TALK(PRIORITY: 100)\n@KOJO opening\n    aria: 欢迎光临！[WAIT 0.25]")]
    public async Task IsolatedSourceHasTheSameOutputAcrossEntrypoints(string path, string source)
    {
        foreach (var target in Enum.GetValues<LuaTarget>())
        {
            var expected = new EraCompiler().Compile(source, path, emitOptions: EraEmitOptions.ForTarget(target, true));
            Assert.True(expected.Success, string.Join("\n", expected.Diagnostics));
            var workspace = EraWorkspace.Create("parity", new EraWorkspaceOptions
            {
                TargetLua = target, EmitLuaAnnotations = true,
            });
            var build = await workspace.AddBuildString(path, source).BuildAsync();
            AssertEquivalent(expected, Assert.Single(build.Units).CompileResult);
            var reload = new EraHotReloadManager(target: target, emitAnnotations: true);
            var initial = await reload.SetFile(path, source).BuildInitialAsync();
            AssertEquivalent(expected, initial.UpdatedUnits[path]);
        }
    }

    [Fact]
    public async Task CheckDoesNotMutateOptionsDuringCallbacksOrWriteGeneratedFiles()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var options = new EraWorkspaceOptions
        {
            OutputDirectory = path, EmitLuaFiles = true, EmitGeneratedSources = true,
            EmitMetaLuaFile = true, EmitLuaRcJson = true, ExportLocalizationFormats = { LocalizationFormat.Csv },
        };
        var workspace = EraWorkspace.Create("check", options);
        var emitted = new List<string>();
        workspace.AddGenerator("test", ctx => ctx.AddSource("extra.g.ers", "const value = 3"));
        workspace.OnMessage(msg =>
        {
            Assert.True(options.EmitLuaFiles && options.EmitGeneratedSources && options.EmitMetaLuaFile && options.EmitLuaRcJson);
            Assert.Contains(LocalizationFormat.Csv, options.ExportLocalizationFormats);
            if (msg.Kind == EraWorkspaceMessageKind.CodeEmitted) emitted.Add(msg.FilePath!);
        });
        workspace.AddBuildString("intro.erk", "@TALK\n@KOJO opening\n    aria: 欢迎光临！[WAIT 0.25]");
        var report = await workspace.CheckAsync();
        Assert.True(report.Success, report.FormatSummary());
        Assert.Equal(["generated/extra.g.ers", "intro.erk"], emitted);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task WorkspaceFiltersBeforeEscalatingAndKeepsExportsOnWarning()
    {
        const string source = "const bag = { hp: 100 }\nexport const typo = bag.hpp";
        foreach (bool suppress in new[] { false, true })
        {
            var options = new EraWorkspaceOptions { TreatWarningsAsErrors = true };
            if (suppress) options.Diagnostics.SuppressedCodes.Add("ERA214");
            var workspace = EraWorkspace.Create("warning", options).AddBuildString("warning.ers", source);
            var build = await workspace.BuildAsync();
            var result = Assert.Single(build.Units).CompileResult;
            Assert.Equal(suppress, build.Success);
            Assert.Equal(suppress, result.Success);
            Assert.Equal(suppress, result.LuaCode.Length > 0);
            Assert.True(result.TypeInfo!.Exports.Values.ContainsKey("typo"));
            Assert.Equal(suppress, build.Messages.Any(m => m.Kind == EraWorkspaceMessageKind.CodeEmitted));
            Assert.Equal(!suppress, result.Diagnostics.Any(d => d.Code == "ERA214"));
        }
    }

    [Fact]
    public async Task InvalidConfigCannotBePublishedOrReportedAsSuccessfulOnRetry()
    {
        const string path = "values.erc";
        const string source = "variant(\"demo\")\n    set_items(1,2,3,4)";
        static HostTypeCatalog Catalog()
        {
            var catalog = HostTypeCatalog.CreateStandalone();
            VariantConfig.RegisterToCatalog(catalog);
            return catalog;
        }

        var expected = new EraCompiler(Catalog()).Compile(source, path);
        Assert.Contains(expected.Diagnostics, d => d.Code == "ERA222");
        var workspace = EraWorkspace.Create("constraints", new EraWorkspaceOptions { Catalog = Catalog() });
        var build = await workspace.AddBuildString(path, source).BuildAsync();
        AssertEquivalent(expected, Assert.Single(build.Units).CompileResult);

        var reload = new EraHotReloadManager(new EraCompiler(Catalog()));
        var published = new List<string>();
        reload.OnUnitReloadedAsync = (file, _, _) => { published.Add(file); return ValueTask.CompletedTask; };
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var result = await reload.ApplyChangeAsync(path, source);
            Assert.False(result.Success);
            AssertEquivalent(expected, result.UpdatedUnits[path]);
        }
        Assert.Empty(published);
        var fixedResult = await reload.ApplyChangeAsync(path, "variant(\"demo\")\n    set_items(1,2)");
        Assert.True(fixedResult.Success);
        Assert.Equal([path], published);
    }

    [Fact]
    public async Task ReloadTracksDirectoryDefaultsAndCrossFileBases()
    {
        const string baseFile = "data/base.erc", childFile = "data/child.erc", defaults = "data/_defaults.erc";
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        VariantConfig.RegisterToCatalog(compiler.Catalog);
        var reload = new EraHotReloadManager(compiler)
            .SetFile(childFile, "variant(\"child\")\n    extends(\"parent\")\n    add_items(3)")
            .SetFile(baseFile, "variant(\"parent\")\n    add_items(2)")
            .SetFile(defaults, "defaults(\"variant\")\n    set_items(1)")
            .SetFile("other.ers", "return 7");
        var first = await reload.BuildInitialAsync();
        Assert.True(first.Success, string.Join("\n", first.Diagnostics));
        var originalLua = reload.GetUnit(childFile)!.LuaCode;

        var overflow = await reload.ApplyChangeAsync(defaults, "defaults(\"variant\")\n    set_items(1,4)");
        Assert.False(overflow.Success);
        Assert.Equal(childFile, Assert.Single(overflow.Diagnostics, d => d.Code == "ERA222").Span.FilePath);
        Assert.Equal(["other.ers"], overflow.UnchangedFiles);
        Assert.Empty(reload.GetUnit(childFile)!.LuaCode);

        var fixedResult = await reload.ApplyChangeAsync(defaults, "defaults(\"variant\")\n    set_items(1)");
        Assert.True(fixedResult.Success);
        Assert.Equal(originalLua, reload.GetUnit(childFile)!.LuaCode);
        var changed = await reload.ApplyChangeAsync(baseFile, "variant(\"parent\")\n    add_items(8)");
        Assert.True(changed.Success);
        Assert.Equal([baseFile, childFile], changed.RecompiledFiles);
        Assert.NotEqual(originalLua, reload.GetUnit(childFile)!.LuaCode);
    }

    [Fact]
    public async Task HotReloadPreservesSourceMapsAndInvalidatesMergedDeclarationsOnDisk()
    {
        string directory = Path.Combine(Path.GetTempPath(), "era-emit-" + Guid.NewGuid().ToString("N"));
        const string main = "main.ers", part = "part.ers", other = "unrelated.ers";
        EraHotReloadManager Project(int hp) => new EraHotReloadManager(diskCacheDirectory: directory)
            .SetFile(main, "partial class Hero(public name: string) {}")
            .SetFile(part, $"partial class Hero {{\n    public hp: int = {hp}\n}}")
            .SetFile(other, "export const test = 1");
        try
        {
            var first = await Project(3).BuildInitialAsync();
            Assert.True(first.Success, string.Join("\n", first.Diagnostics));
            var cached = await Project(3).BuildInitialAsync();
            Assert.Equal(3, cached.CacheHitFiles.Count);
            AssertEquivalent(first.UpdatedUnits[main], cached.UpdatedUnits[main]);

            var reload = Project(8);
            var changed = await reload.BuildInitialAsync();
            Assert.Equal([other], changed.CacheHitFiles);
            Assert.NotEqual(first.UpdatedUnits[main].LuaCode, changed.UpdatedUnits[main].LuaCode);
            var removed = await reload.ApplyChangeAsync(part, "export const extra = 42");
            Assert.Equal([main, part], removed.RecompiledFiles);
            Assert.DoesNotContain("hp", removed.UpdatedUnits[main].LuaCode);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReloadIncludesErrorsReportedOnAnUneditedFile()
    {
        const string first = "a.erc", second = "b.erc";
        const string original = "item(\"coffee\")\n    set_price(12)";
        const string conflict = "item(\"tea\")\n    set_price(8)";
        var reload = new EraHotReloadManager().SetFile(first, original).SetFile(second, conflict);
        Assert.True((await reload.BuildInitialAsync()).Success);
        var broken = await reload.ApplyChangeAsync(first, conflict);
        Assert.False(broken.Success);
        Assert.Contains(broken.Diagnostics, d => d.Code == "ERA228" && d.Span.FilePath == second);
        var restored = await reload.ApplyChangeAsync(first, original);
        Assert.True(restored.Success);
        Assert.True(restored.UpdatedUnits[second].Success);
    }

    [Fact]
    public async Task ScriptOnlyChangesDoNotRegisterUnchangedConfigsAgain()
    {
        var reload = new EraHotReloadManager()
            .SetFile("items.erc", "item(\"coffee\")\n    set_price(30)")
            .SetFile("price.ers", "return Items.coffee.price");
        Assert.True((await reload.BuildInitialAsync()).Success);
        long version = reload.Compiler.Catalog.Version;
        var change = await reload.ApplyChangeAsync("price.ers", "return Items.coffee.price + 1");
        Assert.True(change.Success);
        Assert.Equal(["price.ers"], change.RecompiledFiles);
        Assert.Equal(version, reload.Compiler.Catalog.Version);
    }
}
