using EraScript.Ast;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Modding;
using EraScript.Packaging;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Visual;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class ContentFilterTests
{
    private const string Script = """
        @TAGS("日常", "NTR")
        @Event("visit", once: true)
        function visit() {
            return true
        }
        @TAGS("NTR")
        function optional() {
            return true
        }
        return optional() || tags_enabled("日常", "NTR")
        """;

    private const string Data = """
        set_file_tags("日常")
        item("letter")
            set_event_tags("NTR", "日常")
            set_name("来信")
        item("tea")
            set_name("茶")
        """;

    [Fact]
    public async Task ScriptChecksDirectCallsAndHookRegistrationOnEveryBackend()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.EventFilter.SetEnabled("ntr", false);
            var (script, results) = await vm.ExecuteAsync(Script, "visit.ers");
            Assert.Equal(["NTR", "日常"], script.EventTags);
            Assert.Equal(false, Assert.Single(results));
            Assert.Empty(vm.GetHooks("TAGS"));
            Assert.Equal(0, await vm.InvokeEventAsync("visit"));
            vm.EventFilter.SetEnabled("NTR", true);
            Assert.Equal(1, await vm.InvokeEventAsync("visit"));
            Assert.Equal(0, await vm.InvokeEventAsync("visit"));
            var (_, current) = await vm.ExecuteAsync("return tags_enabled(\"日常\", \"NTR\")", "check.ers");
            Assert.Equal(true, Assert.Single(current));
        }
    }

    [Fact]
    public async Task ScriptHeaderSuppressesAllInitializationIncludingImports()
    {
        const string gated = """
            // optional module
            @FILE_TAGS("NTR")
            import { external } from "not-loaded.ers"
            @Event("visit")
            function visit() { return true }
            external()
            """;
        using var vm = new EraRuntime();
        vm.EventFilter.SetEnabled("NTR", false);
        var (result, _) = await vm.ExecuteAsync(gated, "optional.ers");
        Assert.Equal(["NTR"], result.FileTags);
        Assert.Empty(vm.Hooks.GetHooks("Event"));
        Assert.Empty(vm.Hooks.GetHooks("FILE_TAGS"));
        vm.EventFilter.Reset();
        await vm.ExecuteAsync("@FILE_TAGS(\"NTR\")\n@Event(\"visit\")\nfunction visit() { return true }", "ok.ers");
        Assert.Equal(1, await vm.InvokeEventAsync("visit"));
        vm.EventFilter.SetEnabled("NTR", false);
        Assert.Equal(0, await vm.InvokeEventAsync("visit"));
    }

    [Fact]
    public async Task FileAndBlockTagsFilterConfigRegistrationAndStaticReaders()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using var vm = new EraEngine(backend);
            vm.EventFilter.SetEnabled("ntr", false);
            var (result, _) = await vm.ExecuteAsync(Data, "items.erc");
            Assert.Equal(["日常"], result.FileTags);
            Assert.Equal(["NTR", "日常"], result.EventTags);
            Assert.Equal("tea", Assert.Single(result.GetVisibleConfigs(vm.EventFilter)).Key);
            Assert.Equal("tea", Assert.Single(vm.Configs).Key);
            Assert.Null(vm.FindConfig("item", "letter"));
            Assert.Equal(["日常", "NTR"], result.Ast!.Declarations.OfType<ConfigDecl>().First().EventTags);
            Assert.DoesNotContain(result.Ast.Declarations.OfType<ConfigDecl>().SelectMany(c => c.Entries),
                e => e.Key == "event_tags");
        }
        using var rt = new EraRuntime();
        rt.EventFilter.SetEnabled("日常", false);
        await rt.ExecuteAsync(Data, "items.erc");
        Assert.Empty(rt.Configs.All);
        rt.EventFilter.Reset();
        await rt.ExecuteAsync(Data, "items.erc");
        Assert.Equal(2, rt.Configs.All.Count);
    }

    [Fact]
    public async Task DerivedConfigsAndScopedDefaultsCannotExposeFilteredData()
    {
        const string template = "set_file_tags(\"日常\")\ndefaults(\"item\")\n    set_name(\"茶\")";
        var build = await EraWorkspace.Create("inheritance")
            .AddBuildString("parent.erc", "item(\"letter\")\n    set_event_tags(\"NTR\")\n    set_name(\"来信\")")
            .AddBuildString("child.erc", "item(\"copy\")\n    extends(\"letter\")")
            .AddBuildString("template.erc", template)
            .AddBuildString("shop.erc", "includes(\"template.erc\")\nitem(\"tea\")\nchara(\"aria\")\n    set_name(\"艾\")")
            .BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        using var vm = new EraRuntime().UseModuleResolver(path => path == "template.erc" ? template : null);
        vm.EventFilter.SetEnabled("NTR", false);
        vm.EventFilter.SetEnabled("日常", false);
        var visible = build.Units.SelectMany(u => u.CompileResult.GetVisibleConfigs(vm.EventFilter));
        Assert.Equal("aria", Assert.Single(visible).Key);
        await vm.LoadBundleAsync(EraBundle.FromBuildResult(build));
        Assert.Equal("aria", Assert.Single(vm.Configs.All).Key);
    }

    [Fact]
    public void ConfigRoundTripPreservesFileAndBlockTagsSeparately()
    {
        var doc = ErcVisualCodec.FromSource(Data, "shop.erc");
        var copy = ErcVisualCodec.FromSource(ErcVisualCodec.ToSource(doc), "shop.erc");
        Assert.Equal(["日常"], copy.FileTags);
        Assert.Equal(["NTR", "日常"], copy.Blocks[0].EventTags);
        Assert.Empty(copy.Blocks[1].EventTags);
    }

    [Fact]
    public async Task BundleUsesPlaybackPreferencesForScriptsAndData()
    {
        var build = await EraWorkspace.Create("tags")
            .AddBuildString("items.erc", Data)
            .AddBuildString("init.ers", "@FILE_TAGS(\"NTR\")\n@Event(\"visit\")\nfunction visit() { return true }")
            .BuildAsync();
        Assert.True(build.Success, string.Join("\n", build.Diagnostics));
        var bundle = EraBundle.FromBytes(EraBundle.FromBuildResult(build).ToBytes());
        Assert.Equal(["NTR"], bundle.Entries.Single(e => e.FileKind == EraFileKind.Script).FileTags);
        using var vm = new EraRuntime();
        vm.EventFilter.SetEnabled("NTR", false);
        await vm.LoadBundleAsync(bundle);
        Assert.Equal("tea", Assert.Single(vm.Configs.All).Key);
        Assert.Empty(vm.Hooks.GetHooks("Event"));
    }

    [Theory]
    [InlineData("bad.erc", "set_event_tags(\"a\")")]
    [InlineData("bad.erc", "item(\"a\")\nset_file_tags(\"a\")")]
    [InlineData("bad.erc", "item(\"a\")\nset_event_tags(\"a\")\nset_event_tags(\"b\")")]
    [InlineData("bad.erc", "item(\"a\")\nset_event_tags([flag])")]
    [InlineData("bad.erc", "set_file_tags()")]
    [InlineData("bad.ers", "@FILE_TAGS(1)\nfunction test() {}")]
    [InlineData("bad.ers", "@TAGS(\" \")\nfunction test() {}")]
    [InlineData("bad.ers", "@TAGS(\"NTR\")\nclass Letter {}")]
    [InlineData("bad.ers", "@TAGS(\"NTR\")\nenum Letter { A, B }")]
    [InlineData("bad.ers", "function a() {}\n@FILE_TAGS(\"NTR\")\nfunction b() {}")]
    public void RejectsMisplacedOrInvalidTags(string path, string source)
    {
        var (_, errors) = EraParser.Parse(source, path);
        Assert.Contains(errors, d => d.Code == "ERA100");
    }

    [Fact]
    public void ModManifestsKeepSearchCategoriesSeparateFromPreferences()
    {
        var erc = EraModManifest.FromErc("""
            mod("letters")
                set_tags(story)
                set_event_tags("日常", "NTR")
            """);
        var json = EraModManifest.FromJson("""{"id":"letters","tags":["story"],"eventTags":["日常"," NTR ","ntr"]}""");
        Assert.Equal(["story"], erc.Tags);
        Assert.Equal(["日常", "NTR"], erc.EventTags);
        Assert.Equal(erc.EventTags, json.EventTags);
        Assert.Throws<InvalidDataException>(() => EraModManifest.FromJson("""{"id":"bad","eventTags":[" "]}"""));
    }

    [Fact]
    public void FilterModsBeforeOverridesAndPropagateOnlyThroughRequiredDependencies()
    {
        var filter = new EraEventFilter();
        filter.SetEnabled("NTR", false);
        var baseFs = new EraMemoryFileSystem().AddFile("title.erk", "@TEXT title: 本体");
        var package = new EraModPackage(EraModManifest.FromErc("""
            mod("letters")
                set_allow_override_base(true)
                set_event_tags("NTR")
            """), new EraMemoryFileSystem().AddFile("title.erk", "@TEXT title: 来信").AddFile("extra.ers", "return 1"));
        static EraModPackage Dep(string id, string dep, bool optional = false) =>
            new(new EraModManifest { Id = id, Dependencies = [new(dep, Optional: optional)] }, new EraMemoryFileSystem());
        EraModPackage[] mods = [package, Dep("required", "LETTERS"), Dep("child", "required"), Dep("soft", "letters", true)];
        var options = new EraModLoadOptions { EventFilter = filter };
        var (_, resolution, files) = EraModManager.CreateWorkspaceWithMods("game", baseFs, mods, options);
        Assert.True(resolution.Success);
        Assert.Equal("soft", Assert.Single(resolution.OrderedMods).Manifest.Id);
        Assert.Equal(3, resolution.FilteredMods.Count);
        Assert.Equal("@TEXT title: 本体", files.ReadAllText("title.erk"));
        Assert.Throws<EraSecurityException>(() => files.FileExists("@letters/extra.ers"));
        var missing = EraModLoadOrderResolver.Resolve([Dep("broken", "missing")], eventFilter: filter);
        Assert.Contains(missing.Diagnostics, d => d.Code == "ERA230");
        filter.Reset();
        var (_, active, mounted) = EraModManager.CreateWorkspaceWithMods("game", baseFs, mods, options);
        Assert.Empty(active.FilteredMods);
        Assert.Equal(4, active.OrderedMods.Count);
        Assert.Equal("@TEXT title: 来信", mounted.ReadAllText("title.erk"));
    }
}
