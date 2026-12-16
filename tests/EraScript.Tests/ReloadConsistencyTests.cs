using EraScript.CodeGen;
using EraScript.Semantics;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class ReloadConsistencyTests
{
    private const string Items = "data/items.erc";
    private const string Script = "scripts/prices.ers";
    private const string Consumer = "app.ers";
    private const string Other = "other.ers";
    private const string Coffee = "item(\"coffee\")\n    set_price(30)";
    private const string Tea = "item(\"tea\")\n    set_price(40)";

    private static EraHotReloadManager Project(string items, string? cache = null) =>
        new EraHotReloadManager(diskCacheDirectory: cache)
            .SetFile(Items, items)
            .SetFile(Script, "export const price = Items.coffee.price")
            .SetFile(Consumer, "import { price } from \"./scripts/prices\"\nexport const total = price")
            .SetFile(Other, "return 7");

    private static async Task AssertMatchesClean(EraHotReloadManager actual, EraHotReloadManager clean)
    {
        await clean.BuildInitialAsync();
        Assert.Equal(clean.TrackedPaths.Order(), actual.TrackedPaths.Order());
        foreach (string path in clean.TrackedPaths)
        {
            var expected = Assert.IsType<EraCompileResult>(clean.GetUnit(path));
            var current = Assert.IsType<EraCompileResult>(actual.GetUnit(path));
            Assert.Equal(expected.Success, current.Success);
            Assert.Equal(expected.Diagnostics.ToArray(), current.Diagnostics.ToArray());
            Assert.Equal(expected.LuaCode, current.LuaCode);
            Assert.Equal(expected.SourceMap.FilePath, current.SourceMap.FilePath);
            Assert.Equal(expected.SourceMap.LineMappings.ToArray(), current.SourceMap.LineMappings.ToArray());
            Assert.Equal(expected.SourceMap.IdentifierMappings.ToArray(), current.SourceMap.IdentifierMappings.ToArray());
            Assert.Equal(expected.TypeInfo?.Exports.Values.OrderBy(kv => kv.Key),
                current.TypeInfo?.Exports.Values.OrderBy(kv => kv.Key));
        }
    }

    [Fact]
    public async Task ScalarEditsReuseSchemasAndStillValidateValuesAndNotifyReaders()
    {
        const string start = Coffee + "\n    set_max_stack(2)";
        var reload = Project(start);
        Assert.True((await reload.BuildInitialAsync()).Success);
        var catalog = reload.Compiler.Catalog;
        var initial = catalog.Globals["Items"];
        long version = catalog.Version;

        const string updated = "item(\"coffee\")\n    set_price(135)\n    set_max_stack(3)";
        var result = await reload.ApplyChangeAsync(Items, updated);
        Assert.True(result.Success);
        Assert.Equal([Items, Script, Consumer], result.RecompiledFiles);
        Assert.Same(initial, catalog.Globals["Items"]);
        Assert.Equal(version, catalog.Version);
        await AssertMatchesClean(reload, Project(updated));

        const string invalid = Coffee + "\n    set_max_stack(0)";
        Assert.False((await reload.ApplyChangeAsync(Items, invalid)).Success);
        await AssertMatchesClean(reload, Project(invalid));
        Assert.True((await reload.ApplyChangeAsync(Items, updated)).Success);
        Assert.Same(initial, catalog.Globals["Items"]);

        const string wrongType = "item(\"coffee\")\n    set_price(\"abc\")\n    set_max_stack(3)";
        await reload.ApplyChangeAsync(Items, wrongType);
        Assert.NotSame(initial, catalog.Globals["Items"]);
        await AssertMatchesClean(reload, Project(wrongType));
    }

    [Fact]
    public async Task EditingABaseValueRefreshesDescendantsAndKeepsEarlierRegistrySnapshots()
    {
        const string parent = "base.erc";
        const string child = "item(\"coffee\")\n    extends(\"base\")";
        const string first = "item(\"base\")\n    set_price(17)";
        const string next = "item(\"base\")\n    set_price(26)";
        var reload = Project(child).SetFile(parent, first);
        Assert.True((await reload.BuildInitialAsync()).Success);
        var catalog = reload.Compiler.Catalog;
        var previous = Assert.IsType<HostObjectType>(catalog.Globals["Items"]);
        var update = await reload.ApplyChangeAsync(parent, next);
        Assert.Contains(Items, update.RecompiledFiles);
        Assert.Contains("26", reload.GetUnit(Items)!.LuaCode);
        await AssertMatchesClean(reload, Project(child).SetFile(parent, next));

        var (host, _) = Parsing.EraParser.Parse(Tea, "extra.erc", catalog);
        var beforeHostChange = Assert.IsType<HostObjectType>(catalog.Globals["Items"]);
        catalog.RegisterConfigSchema(Assert.Single(host!.Declarations.OfType<Ast.ConfigDecl>()));
        Assert.Contains("tea", Assert.IsType<HostObjectType>(catalog.Globals["Items"]).Members.Keys);
        Assert.DoesNotContain("tea", beforeHostChange.Members.Keys);
        Assert.DoesNotContain("tea", previous.Members.Keys);
    }

    [Fact]
    public async Task ChangingAnIdRechecksOtherFilesAndRecoveryClearsTheDuplicate()
    {
        var compiler = new EraCompiler();
        compiler.Catalog.RegisterConfigKind("badge");
        const string second = "badge(\"silver\")\n    set_id(2)";
        var reload = new EraHotReloadManager(compiler)
            .SetFile("a.erc", "badge(\"gold\")\n    set_id(1)")
            .SetFile("b.erc", second);
        var initial = await reload.BuildInitialAsync();
        Assert.True(initial.Success, string.Join("\n", initial.Diagnostics));
        var duplicate = await reload.ApplyChangeAsync("b.erc", "badge(\"silver\")\n    set_id(1)");
        Assert.Contains(duplicate.Diagnostics, d => d.Code == "ERA228" && d.Span.FilePath == "b.erc");
        Assert.True((await reload.ApplyChangeAsync("b.erc", second)).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchPublicationHonorsTheLastDeclarationOfASharedGlobal(bool characterLast)
    {
        const string character = "chara(\"Items\")";
        var reload = new EraHotReloadManager()
            .SetFile("a.erc", characterLast ? Coffee : character)
            .SetFile("b.erc", characterLast ? character : Coffee);
        var result = await reload.BuildInitialAsync();
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var global = Assert.IsType<HostObjectType>(reload.Compiler.Catalog.Globals["Items"]);
        Assert.Equal(characterLast, global.IsCharacter);
        Assert.Equal(!characterLast, global.Members.ContainsKey("coffee"));
    }

    [Fact]
    public async Task ChangingAReferencedKeyRechecksTheCrossFileConstraint()
    {
        var compiler = new EraCompiler();
        DepotConfig.RegisterToCatalog(compiler.Catalog);
        ShipmentConfig.RegisterToCatalog(compiler.Catalog);
        var reload = new EraHotReloadManager(compiler)
            .SetFile("depot.erc", "depot(north)")
            .SetFile("orders.erc", "shipment(box)\n    set_origin(north)");
        Assert.True((await reload.BuildInitialAsync()).Success);
        var invalid = await reload.ApplyChangeAsync("orders.erc", "shipment(box)\n    set_origin(south)");
        Assert.Contains(invalid.Diagnostics, d => d.Code == "ERA229");
        Assert.True((await reload.ApplyChangeAsync("orders.erc", "shipment(box)\n    set_origin(north)")).Success);
    }

    [Fact]
    public async Task EditingWithDifferentCasingKeepsThePublishedPathUntilAnExplicitRename()
    {
        const string edited = "export const price = 3";
        var reload = Project(Coffee);
        await reload.BuildInitialAsync();
        string alias = Script.ToUpperInvariant();
        var update = await reload.ApplyChangeAsync(alias, edited);
        Assert.Equal([Script, Consumer], update.RecompiledFiles);
        await AssertMatchesClean(reload, Project(Coffee).SetFile(Script, edited));

        var moved = await reload.RenameFile(Script, alias).ApplyChangesAsync();
        Assert.Equal([Script], moved.RemovedFiles);
        Assert.Equal(alias, reload.GetUnit(alias)!.SourceMap.FilePath);
        await AssertMatchesClean(reload, Project(Coffee).SetFile(Script, edited).RenameFile(Script, alias));
    }

    [Theory]
    [InlineData(LuaTarget.Lua51)]
    [InlineData(LuaTarget.LuaJIT)]
    [InlineData(LuaTarget.Lua52)]
    [InlineData(LuaTarget.Lua53)]
    [InlineData(LuaTarget.Lua54)]
    [InlineData(LuaTarget.Luau)]
    public async Task ReparsedImportsUseCurrentNamesAndStopFollowingPreviousModules(LuaTarget target)
    {
        const string original = "export const first = 1\nexport const second = 2";
        const string shifted = "\nimport { second } from \"./a\"\nexport const value = second + 3";
        const string redirected = "import { second } from \"./b\"\nexport const value = second + 3";
        EraHotReloadManager Create(string middle, string a = original) =>
            new EraHotReloadManager(target: target)
                .SetFile("a.ers", a)
                .SetFile("b.ers", "export const second = 5")
                .SetFile("middle.ers", middle)
                .SetFile("entry.ers", "import { value } from \"./middle\"\nexport const result = value");

        var reload = Create("import { first } from \"./a\"\nexport const value = first");
        Assert.True((await reload.BuildInitialAsync()).Success);
        var update = await reload.ApplyChangeAsync("middle.ers", shifted);
        Assert.True(update.Success, string.Join("\n", update.Diagnostics));
        Assert.Equal(["middle.ers", "entry.ers"], update.RecompiledFiles);
        await AssertMatchesClean(reload, Create(shifted));

        Assert.True((await reload.ApplyChangeAsync("middle.ers", redirected)).Success);
        const string changed = "export const first = 7";
        var unrelated = await reload.ApplyChangeAsync("a.ers", changed);
        Assert.Equal(["a.ers"], unrelated.RecompiledFiles);
        await AssertMatchesClean(reload, Create(redirected, changed));
    }

    [Fact]
    public async Task ChangingStoryStateRechecksUneditedChaptersAndClearsObsoleteErrors()
    {
        var reload = new EraHotReloadManager()
            .SetFile("first.erk", KojoStoryStateTests.First)
            .SetFile("later.erk", KojoStoryStateTests.Later);
        Assert.True((await reload.BuildInitialAsync()).Success);
        var conflict = await reload.ApplyChangeAsync("first.erk", KojoStoryStateTests.First.Replace("visits = 0", "visits = 5"));
        Assert.Contains(conflict.Diagnostics, d => d.Code == "ERA243" && d.Span.FilePath == "later.erk");
        var fixedState = await reload.ApplyChangeAsync("first.erk", KojoStoryStateTests.First);
        Assert.True(fixedState.Success, string.Join("\n", fixedState.Diagnostics));
        Assert.Contains("later.erk", fixedState.RecompiledFiles);
    }

    [Fact]
    public async Task ReplacingAConfigKeyInvalidatesRegistryReadersAndTheirImporters()
    {
        var reload = Project(Coffee);
        Assert.True((await reload.BuildInitialAsync()).Success);
        var independent = reload.GetUnit(Other);
        var change = await reload.ApplyChangeAsync(Items, Tea);
        Assert.Equal(["tea"], reload.Compiler.Catalog.GetConfigKeys("item"));
        Assert.Equal([Items, Script, Consumer], change.RecompiledFiles);
        Assert.Same(independent, reload.GetUnit(Other));
        Assert.False(change.Success);
        await AssertMatchesClean(reload, Project(Tea));

        var recovered = await reload.ApplyChangeAsync(Items, Coffee);
        Assert.True(recovered.Success);
        await AssertMatchesClean(reload, Project(Coffee));
    }

    [Fact]
    public async Task LastDeclarationDisappearsWhenAFileIsEmptiedOrInvalid()
    {
        var reload = Project(Coffee);
        await reload.BuildInitialAsync();
        var catalog = reload.Compiler.Catalog;
        var broken = await reload.ApplyChangeAsync(Items, "item(");
        Assert.False(broken.Success);
        Assert.Empty(catalog.GetConfigKeys("item"));
        Assert.DoesNotContain("Items", catalog.Globals.Keys);
        Assert.False((await reload.ApplyChangeAsync(Items, "item(")).Success);

        await reload.ApplyChangeAsync(Items, "");
        await AssertMatchesClean(reload, Project(""));
        Assert.True((await reload.ApplyChangeAsync(Items, Coffee)).Success);
    }

    [Fact]
    public async Task HostBindingsSurviveConfigChangesAndShadowedValuesReappear()
    {
        var compiler = new EraCompiler();
        var catalog = compiler.Catalog;
        catalog.RegisterGlobal("guest", EraType.Int);
        var reload = new EraHotReloadManager(compiler)
            .SetFile("people.erc", "chara(\"guest\")\ntalent(\"barista\")\nflag(\"night\")")
            .SetFile(Script, "export const value = guest");
        Assert.True((await reload.BuildInitialAsync()).Success);
        Assert.NotEqual(EraType.Int, catalog.Globals["guest"]);
        catalog.RegisterGlobal("guest", EraType.String).RegisterGlobal("late", EraType.Bool);
        catalog.AddTalents("second");
        await reload.ApplyChangeAsync("people.erc", "");
        Assert.Equal(EraType.String, catalog.Globals["guest"]);
        Assert.Equal(EraType.Bool, catalog.Globals["late"]);
        Assert.Contains("second", catalog.TalentKeys);
        Assert.DoesNotContain("barista", catalog.TalentKeys);
        Assert.DoesNotContain("night", catalog.FlagDefinitions.Keys);
        Assert.Equal(EraType.String, reload.GetUnit(Script)!.TypeInfo!.Exports.Values["value"]);
    }

    [Fact]
    public async Task RemovingAndRestoringTheLastProviderAlsoRefreshesPreviouslyUnresolvedReads()
    {
        var reload = Project(Coffee);
        await reload.BuildInitialAsync();
        reload.RemoveFile("./data/items.erc").RemoveFile(Items);
        var removed = await reload.ApplyChangesAsync();
        Assert.Equal([Items], removed.RemovedFiles);
        Assert.Equal([Script, Consumer], removed.RecompiledFiles);
        Assert.Null(reload.GetUnit(Items));
        Assert.Empty(reload.Compiler.Catalog.GetConfigKeys("item"));
        await AssertMatchesClean(reload, Project(Coffee).RemoveFile(Items));

        var idle = await reload.ApplyChangesAsync();
        Assert.Empty(idle.RemovedFiles);
        Assert.Empty(idle.UpdatedUnits);
        var restored = await reload.ApplyChangeAsync(Items, Coffee);
        Assert.Equal([Items, Script, Consumer], restored.RecompiledFiles);
        await AssertMatchesClean(reload, Project(Coffee));
    }

    [Fact]
    public async Task RenameCanChangeInheritedDefaultsWithoutEditingTheContent()
    {
        const string defaults = "data/_defaults.erc";
        const string moved = "other/cup.erc";
        const string source = "item(\"coffee\")";
        const string price = "defaults(\"item\")\n    set_price(17)";
        var reload = Project(source).SetFile(defaults, price);
        Assert.True((await reload.BuildInitialAsync()).Success);
        string previous = reload.GetUnit(Items)!.LuaCode;

        var change = await reload.RenameFile(Items, moved).ApplyChangesAsync();
        Assert.Equal([Items], change.RemovedFiles);
        Assert.Equal([moved, Script, Consumer], change.RecompiledFiles);
        Assert.NotEqual(previous, reload.GetUnit(moved)!.LuaCode);
        await AssertMatchesClean(reload, Project(source).SetFile(defaults, price).RenameFile(Items, moved));
        var unrelated = await reload.ApplyChangeAsync(defaults, "defaults(\"item\")\n    set_price(21)");
        Assert.Equal([defaults], unrelated.RecompiledFiles);
    }

    [Fact]
    public async Task BatchRenameUnloadsBeforePublishingAndRejectsCollisionsWithoutLosingData()
    {
        var reload = Project(Coffee);
        await reload.BuildInitialAsync();
        var original = reload.GetUnit(Script);
        Assert.Throws<InvalidOperationException>(() => reload.RenameFile(Script, Consumer));
        Assert.Throws<FileNotFoundException>(() => reload.RenameFile("missing.ers", Script));
        Assert.Same(original, reload.GetUnit(Script));
        Assert.Empty((await reload.ApplyChangesAsync()).UpdatedUnits);

        var calls = new List<string>();
        reload.OnUnitRemovedAsync = (path, _) =>
        {
            calls.Add("-" + path);
            return ValueTask.CompletedTask;
        };
        reload.OnUnitReloadedAsync = (path, _, _) =>
        {
            calls.Add("+" + path);
            return ValueTask.CompletedTask;
        };
        var change = await reload.RenameFile(Script, "cost.ers")
            .SetFile(Consumer, "import { price } from \"./cost\"\nexport const total = price")
            .ApplyChangesAsync();
        Assert.True(change.Success, string.Join("\n", change.Diagnostics));
        Assert.Equal(["-" + Script, "+cost.ers", "+" + Consumer], calls);

        var broken = await reload.RemoveFile("cost.ers").ApplyChangesAsync();
        Assert.False(broken.Success);
        Assert.Contains(broken.Diagnostics, d => d.Code == "ERA221" && d.Span.FilePath == Consumer);
        Assert.False((await reload.ApplyChangesAsync()).Success);
        Assert.True((await reload.ApplyChangeAsync("cost.ers", "export const price = 3")).Success);
    }

    [Fact]
    public async Task FailedUnloadIsRetriedEvenAfterTheLastSourceIsRemoved()
    {
        var reload = new EraHotReloadManager().SetFile(Items, Coffee);
        await reload.BuildInitialAsync();
        reload.RemoveFile(Items);
        int attempts = 0;
        reload.OnUnitRemovedAsync = (_, _) =>
        {
            if (++attempts == 1) throw new InvalidOperationException("host unavailable");
            return ValueTask.CompletedTask;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => reload.ApplyChangesAsync().AsTask());
        Assert.Equal([Items], (await reload.ApplyChangesAsync()).RemovedFiles);
        Assert.Empty((await reload.ApplyChangesAsync()).RemovedFiles);
        Assert.Equal(2, attempts);
        Assert.Empty(reload.TrackedPaths);
        Assert.Empty(reload.Compiler.Catalog.GetConfigKeys("item"));
    }

    [Fact]
    public async Task HostChangesRecheckAllFilesWithoutASyntheticSourceEdit()
    {
        var reload = new EraHotReloadManager().SetFile(Script, "export const value = rate");
        reload.Compiler.Catalog.RegisterGlobal("rate", EraType.Int);
        await reload.BuildInitialAsync();
        Assert.Equal(EraType.Int, reload.GetUnit(Script)!.TypeInfo!.Exports.Values["value"]);

        reload.Compiler.Catalog.RegisterGlobal("rate", EraType.Bool);
        var changed = await reload.ApplyChangesAsync();
        Assert.Equal(EraType.Bool, changed.UpdatedUnits[Script].TypeInfo!.Exports.Values["value"]);
        Assert.Empty((await reload.ApplyChangesAsync()).UpdatedUnits);
    }

    [Fact]
    public async Task DiskCacheDependsOnImplicitRegistryReadsTransitively()
    {
        var directory = Directory.CreateTempSubdirectory("EraReload-");
        try
        {
            var reload = Project(Coffee, directory.FullName);
            await reload.BuildInitialAsync();
            var cold = Project(Coffee, directory.FullName);
            Assert.Equal(4, (await cold.BuildInitialAsync()).CacheHitFiles.Count);

            const string newer = "item(\"coffee\")\n    set_price(42)";
            var changed = Project(newer, directory.FullName);
            var result = await changed.BuildInitialAsync();
            Assert.Equal([Other], result.CacheHitFiles);
            Assert.Equal([Items, Script, Consumer], result.RecompiledFiles);
            await AssertMatchesClean(changed, Project(newer));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DeletingATalentRevalidatesCharacterAssignments()
    {
        var reload = new EraHotReloadManager()
            .SetFile("trait.erc", "talent(\"barista\")")
            .SetFile("cast.erc", "chara(\"server\")\n    set_talents(\"barista\")");
        var first = await reload.BuildInitialAsync();
        Assert.True(first.Success, string.Join("\n", first.Diagnostics));
        var deleted = await reload.RemoveFile("trait.erc").ApplyChangesAsync();
        Assert.Contains(deleted.Diagnostics, d => d.Code == "ERA207" && d.Span.FilePath == "cast.erc");
        Assert.True((await reload.ApplyChangeAsync("new.erc", "talent(\"barista\")")).Success);
    }

    [Fact]
    public async Task RemovingDefaultsAndABaseMatchesCleanBuildsAndRecovery()
    {
        const string defaults = "data/_defaults.erc";
        const string parent = "shared/base.erc";
        const string baseText = "item(\"base\")\n    set_price(17)";
        const string childText = "item(\"coffee\")\n    extends(\"base\")";
        const string defaultText = "defaults(\"item\")\n    set_name(\"drink\")";
        var reload = Project(childText).SetFile(defaults, defaultText).SetFile(parent, baseText);
        var first = await reload.BuildInitialAsync();
        Assert.True(first.Success, string.Join("\n", first.Diagnostics));
        var independent = reload.GetUnit(Other);

        var withoutDefaults = await reload.RemoveFile(defaults).ApplyChangesAsync();
        Assert.True(withoutDefaults.Success);
        Assert.DoesNotContain("drink", reload.GetUnit(Items)!.LuaCode);
        await AssertMatchesClean(reload, Project(childText).SetFile(parent, baseText));

        var withoutBase = await reload.RemoveFile(parent).ApplyChangesAsync();
        Assert.Contains(withoutBase.Diagnostics, d => d.Code == "ERA229" && d.Span.FilePath == Items);
        await AssertMatchesClean(reload, Project(childText));
        Assert.False((await reload.ApplyChangesAsync()).Success);
        Assert.True((await reload.ApplyChangeAsync("new/base.erc", baseText)).Success);
        await AssertMatchesClean(reload, Project(childText).SetFile("new/base.erc", baseText));
        Assert.Same(independent, reload.GetUnit(Other));
    }

    [Fact]
    public async Task AddingAndRemovingFlagsUpdatesBagReadsWithoutTouchingOtherScripts()
    {
        const string flag = "flags.erc";
        const string read = "export const active = world.flags.night";
        var reload = new EraHotReloadManager().SetFile(Script, read).SetFile(Other, "return 7");
        await reload.BuildInitialAsync();
        var before = reload.GetUnit(Script)!.TypeInfo!.Exports.Values["active"];
        var added = await reload.ApplyChangeAsync(flag, "flag(\"night\")\n    set_type(bool)");
        Assert.True(added.Success, string.Join("\n", added.Diagnostics));
        Assert.Equal([flag, Script], added.RecompiledFiles);
        Assert.Equal(EraType.Bool, reload.GetUnit(Script)!.TypeInfo!.Exports.Values["active"]);
        var removed = await reload.RemoveFile(flag).ApplyChangesAsync();
        Assert.Equal([Script], removed.RecompiledFiles);
        Assert.Equal(before, reload.GetUnit(Script)!.TypeInfo!.Exports.Values["active"]);
    }

    [Fact]
    public async Task RemovingAScriptReferenceStopsFollowingRegistryChanges()
    {
        var reload = Project(Coffee);
        await reload.BuildInitialAsync();
        await reload.ApplyChangeAsync(Script, "export const price = 3");
        var change = await reload.ApplyChangeAsync(Items, Tea);
        Assert.Equal([Items], change.RecompiledFiles);
        Assert.True(change.Success);
    }

    [Fact]
    public async Task HostConfigAndGameFieldsArePreservedSeparatelyFromReloadedDeclarations()
    {
        var compiler = new EraCompiler();
        var catalog = compiler.Catalog;
        var (host, _) = Parsing.EraParser.Parse("item(\"host\")\n    set_price(8)", "static.erc", catalog);
        catalog.RegisterConfigSchema(Assert.Single(host!.Declarations.OfType<Ast.ConfigDecl>()));
        var reload = new EraHotReloadManager(compiler)
            .SetFile(Items, Coffee)
            .SetFile("game.erc", "game(\"demo\")\n    set_title(\"Test\")");
        Assert.True((await reload.BuildInitialAsync()).Success);
        Assert.Equal(["coffee", "host"], catalog.GetConfigKeys("item").Order());
        Assert.Contains("title", Assert.IsType<HostObjectType>(catalog.Globals["Game"]).Members.Keys);

        await reload.RemoveFile(Items).ApplyChangeAsync("game.erc", "game(\"demo\")");
        Assert.Equal(["host"], catalog.GetConfigKeys("item"));
        Assert.Equal(["host"], Assert.IsType<HostObjectType>(catalog.Globals["Items"]).Members.Keys);
        Assert.DoesNotContain("title", Assert.IsType<HostObjectType>(catalog.Globals["Game"]).Members.Keys);
    }

    [Fact]
    public async Task DiagnosticPolicyChangesRefreshUneditedSources()
    {
        var reload = new EraHotReloadManager().SetFile(Script, "const bag = { hp: 100 }\nexport const typo = bag.hpp");
        Assert.Contains((await reload.BuildInitialAsync()).Diagnostics, d => d.Code == "ERA214");
        reload.Compiler.DiagnosticOptions.SuppressedCodes.Add("ERA214");
        var filtered = await reload.ApplyChangesAsync();
        Assert.Equal([Script], filtered.RecompiledFiles);
        Assert.DoesNotContain(filtered.Diagnostics, d => d.Code == "ERA214");
        Assert.Empty((await reload.ApplyChangesAsync()).UpdatedUnits);
    }

    [Fact]
    public async Task ReaddingAPathInOneBatchReplacesItAndCancellationKeepsTheEditPending()
    {
        var reload = new EraHotReloadManager().SetFile(Items, Coffee);
        await reload.BuildInitialAsync();
        reload.RemoveFile(Items).SetFile(Items, Tea);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reload.ApplyChangesAsync(new CancellationToken(canceled: true)).AsTask());
        var replaced = await reload.ApplyChangesAsync();
        Assert.Empty(replaced.RemovedFiles);
        Assert.Equal([Items], replaced.RecompiledFiles);
        Assert.Equal(["tea"], reload.Compiler.Catalog.GetConfigKeys("item"));

        const string renamed = "data/Items.erc";
        var moved = await reload.RenameFile(Items, renamed).ApplyChangesAsync();
        Assert.Equal([Items], moved.RemovedFiles);
        Assert.Equal([renamed], moved.RecompiledFiles);
        Assert.Equal(renamed, reload.GetUnit(renamed)!.SourceMap.FilePath);
    }
}
