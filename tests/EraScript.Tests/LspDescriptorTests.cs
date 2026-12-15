using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using Xunit;

namespace EraScript.Tests;

public sealed class LspDescriptorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EraLspDescriptors-");
    private readonly EraLspWorkspace _workspace = new();
    private readonly EraLspFeatures _features;

    public LspDescriptorTests()
    {
        _workspace.ConfigureCatalog = catalog =>
        {
            RecipeTestConfig.RegisterToCatalog(catalog);
            DuelTurnTestHook.RegisterToCatalog(catalog);
            DuelKojoTestCommands.RegisterToCatalog(catalog);
            catalog.AddDefaultExpressions("thinking");
        };
        _workspace.SetWorkspaceRoots([_root.FullName]);
        _features = new EraLspFeatures(_workspace);
    }

    private AnalyzedDocument Open(string file, string text)
    {
        string path = EraLspWorkspace.FilePathToUri(Path.Combine(_root.FullName, file));
        _workspace.OpenDocument(path, text);
        return Assert.IsType<AnalyzedDocument>(_workspace.AnalyzeDocument(path));
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void Kojo_ChorusSuggestsSharedExpressionsAndLaterSections()
    {
        Open("cast.erc", "chara(\"mei\")\n    set_expressions(wave, nod)\nchara(\"lin\")\n    set_expressions(nod, grin)");
        var kojo = Open("train.erk", "@KOJO start\n    mei， lin.nod: 好。\n    @CALL later\n@KOJO later\n    mei: 再见。");
        var items = _features.GetCompletions(kojo, new(1, 13)).Items;
        Assert.Equal(["nod"], items.Select(i => i.Label));
        Assert.Equal("later", Completion(kojo, 2, 10, "later").Label);
        var invalid = Open("invalid.erk", "mei,lin.wave: 好。");
        Assert.Contains(invalid.CompileResult.Diagnostics, d => d.Code == "ERA206");
    }

    [Fact]
    public void DialogueOptionsAreOfferedOnlyInTheRightContext()
    {
        var doc = Open("page.erk", "mei: 来了。 [\nmei:\n    来了。 [ID: visit, \n@CHOICE 去看看 [");
        Assert.Contains("ID:", Completion(doc, 0, doc.Lines[0].Length, "ID").InsertText);
        Assert.Contains("AS:", Completion(doc, 0, doc.Lines[0].Length, "AS").InsertText);
        Assert.Contains("LOG:", Completion(doc, 0, doc.Lines[0].Length, "LOG").InsertText);
        Assert.Contains("VOICE:", Completion(doc, 2, doc.Lines[2].Length, "VOICE").InsertText);
        Assert.DoesNotContain(_features.GetCompletions(doc, new(2, doc.Lines[2].Length)).Items, item => item.Label == "ID");
        Assert.DoesNotContain(_features.GetCompletions(doc, new(3, doc.Lines[3].Length)).Items, item => item.Label == "SPEED");
    }

    private LspSignatureHelp Signature(AnalyzedDocument doc, int line) =>
        Assert.IsType<LspSignatureHelp>(_features.GetSignatureHelp(doc, new(line, doc.Lines[line].Length)));

    private LspCompletionItem Completion(AnalyzedDocument doc, int line, int column, string name) =>
        Assert.Single(_features.GetCompletions(doc, new(line, column)).Items, item => item.Label == name);

    [Fact]
    public void Kojo_StageCommandsUseTextAndSpaceSeparatedNames()
    {
        var doc = Open("stage.erk", "@SHOW mei smile \n@CAPTION 第一幕, 旧港");
        Assert.Equal(2, Signature(doc, 0).ActiveParameter);
        Assert.Equal(0, Signature(doc, 1).ActiveParameter);
        Assert.StartsWith("SHOW ", Completion(doc, 0, 1, "@SHOW").InsertText);
        Assert.StartsWith("CAPTION ", Completion(doc, 0, 1, "@CAPTION").InsertText);
    }

    [Fact]
    public void Kojo_ReturnCompletionHasNoBoilerplate()
    {
        var doc = Open("return.erk", "@KOJO visit\n    @RETURN");
        Assert.Equal("RETURN", Completion(doc, 1, 5, "@RETURN").InsertText);
    }

    [Fact]
    public void Kojo_TextKeysCompleteNavigateAndRenameOnlyInTheirFile()
    {
        Open("other.erk", "@TEXT letter.ship: 他处\nmei: {#letter.ship}");
        var doc = Open("reply.erk", """
            @TEXT
                letter.ship: 搭船去接你
                letter.wait: 在店里等你
            @TEXT note: {#letter.ship}
            mei: 你写了「{#letter.ship}」。{#letter.ship}
            mei: \{#letter.ship}。
            """);
        int key = doc.Lines[4].IndexOf("letter.ship", StringComparison.Ordinal);
        var cursor = new LspPosition(4, key + 8);
        var definition = Assert.IsType<LspLocation>(_features.GetDefinition(doc, cursor));
        Assert.Equal(doc.Uri, definition.Uri);
        Assert.Equal(new LspPosition(1, 4), definition.Range.Start);
        Assert.Equal(new LspPosition(1, 15), definition.Range.End);
        Assert.Equal(definition.Range, _features.GetDocumentSymbols(doc).Single(s => s.Name == "letter.ship").SelectionRange);
        Assert.Equal("ship", Completion(doc, 4, key + 11, "letter.ship").InsertText);
        Assert.Contains("搭船去接你", _features.GetHover(doc, cursor)!.Contents.Value);
        Assert.Equal(2, _features.GetReferences(doc, definition.Range.Start, false).Count);
        var edits = Assert.Single(_features.RenameSymbol(doc, cursor, "route.sail")!.Changes);
        Assert.Equal(doc.Uri, edits.Key);
        Assert.Equal(3, edits.Value.Count);
        Assert.All(edits.Value, edit =>
            Assert.Equal("letter.ship", doc.Lines[edit.Range.Start.Line][edit.Range.Start.Character..edit.Range.End.Character]));
        Assert.Null(_features.RenameSymbol(doc, cursor, "letter.wait"));
        Assert.Null(_features.RenameSymbol(doc, cursor, "bad..key"));
    }

    [Fact]
    public void Kojo_TextCompletionUsesPartialDocumentsAndClosesThePlaceholder()
    {
        var doc = Open("letter.erk", "@TEXT return.note: 我回来了。\nmei: {#");
        Assert.Equal("return.note}", Completion(doc, 1, doc.Lines[1].Length, "return.note").InsertText);
        Assert.Equal(new LspPosition(0, 6), Assert.Single(_features.GetDocumentSymbols(doc)).SelectionRange.Start);
    }

    [Fact]
    public void Kojo_TextUsesTheGeneratedTopLevelDirective()
    {
        var doc = Open("lobby.erk", "@TEXT greeting\n    欢迎回来。");
        Assert.StartsWith("TEXT ", Completion(doc, 0, 1, "@TEXT").InsertText);
        var hover = Assert.IsType<LspHover>(_features.GetHover(doc, new(0, 3)));
        Assert.Contains("@TEXT", hover.Contents.Value);
        var symbol = Assert.Single(_features.GetDocumentSymbols(doc));
        Assert.Equal("greeting", symbol.Name);
        Assert.Equal(6, symbol.SelectionRange.Start.Character);
    }

    [Theory]
    [InlineData("recipe")]
    [InlineData("配方")]
    public void Config_UsesScopedDescriptorForAllThreeQueries(string kind)
    {
        var doc = Open("drink.erc", $"{kind}(\"latte\")\n    set_ingredient(\"milk\", ");
        var item = Completion(doc, 1, 4, "set_ingredient");
        Assert.Contains("milk", item.InsertText);
        var hover = _features.GetHover(doc, new(1, 7))!;
        var help = Signature(doc, 1);
        Assert.Equal(1, help.ActiveParameter);
        Assert.Contains("amount: int", help.Signatures[0].Label);
        Assert.Contains("设置单种原料用量", item.Documentation!.Value);
        Assert.Contains(item.Documentation.Value, hover.Contents.Value);
        Assert.Equal(item.Documentation, help.Signatures[0].Documentation);
    }

    [Theory]
    [InlineData("defaults(recipe)")]
    [InlineData("defaults(配方)")]
    [InlineData("defaults(\"recipe\")")]
    [InlineData("defaults()")]
    public void Defaults_OfferRegisteredVerbsAndOnlyTheirOwnTerminator(string header)
    {
        var doc = Open("defaults.erc", $"{header}\n    set_temp_range(60, ");
        var items = _features.GetCompletions(doc, new(1, 4)).Items;
        var verb = Assert.Single(items, item => item.Label == "set_temp_range");
        Assert.Contains(items, item => item.Label == "defaults_end");
        Assert.DoesNotContain(items, item => item.Label == "recipe_end");
        Assert.Equal(verb.Documentation, Signature(doc, 1).Signatures[0].Documentation);
    }

    [Fact]
    public void Config_QuotedAliasMatchesTheCompilerAndTheGeneratedBlockSnippet()
    {
        var doc = Open("alias.erc", "defaults(\"配方\")\n    set_temp_range(60, 80)\n配方(\"tea\")");
        var defaults = Assert.Single(doc.CompileResult.Ast!.Declarations.OfType<Ast.DefaultsDecl>());
        Assert.Equal("recipe", defaults.TargetKind);
        Assert.DoesNotContain(_features.GetDiagnostics(doc), d => d.Severity == LspDiagnosticSeverity.Error);
        var alias = Completion(doc, 2, 1, "配方");
        var primary = Completion(doc, 2, 1, "recipe");
        Assert.Equal(primary.Documentation, alias.Documentation);
        Assert.Equal("配方" + primary.InsertText!["recipe".Length..], alias.InsertText);

        var bad = Open("alias.erc", "配方(\"tea\")\n    set_temp_range(60)");
        Assert.Contains(_features.GetDiagnostics(bad), d => d.Code == "ERA100" && d.Range.Start.Line == 1);
    }

    [Fact]
    public void Config_ChangingBlocksDoesNotInheritAnUnrelatedSignature()
    {
        var doc = Open("drink.erc", "recipe(\"tea\")\nitem(\"cup\")\n    set_temp_range(");
        Assert.Null(_features.GetSignatureHelp(doc, new(2, 19)));
        Assert.DoesNotContain("最佳饮用", _features.GetHover(doc, new(2, 8))!.Contents.Value);
        Assert.DoesNotContain(_features.GetCompletions(doc, new(2, 4)).Items, i => i.Label == "set_temp_range");
    }

    [Theory]
    [InlineData("@CUTIN(\"a,b\", ")]
    [InlineData("@特写(\"a,b\", ")]
    [InlineData("@特写 \"a,b\", ")]
    [InlineData("@特写\t\"a,b\", ")]
    [InlineData("@特写(\"a,b\", \"unfinished,")]
    public void Action_PreservesTypedNameAndDocsWhileEditing(string call)
    {
        var doc = Open("battle.erk", "@\n" + call);
        string name = call.Split('(', ' ', '\t')[0];
        var item = Completion(doc, 0, 1, "@CUTIN");
        Assert.StartsWith("CUTIN", item.InsertText);
        Assert.StartsWith("@CUTIN", Completion(doc, 0, 0, "@CUTIN").InsertText);
        var help = Signature(doc, 1);
        Assert.Equal(1, help.ActiveParameter);
        Assert.StartsWith(name + "(", help.Signatures[0].Label);
        Assert.Equal(item.Documentation, help.Signatures[0].Documentation);
        var hover = _features.GetHover(doc, new(1, 1))!;
        Assert.Contains(name, hover.Contents.Value);
        Assert.Contains(item.Documentation!.Value, hover.Contents.Value);
    }

    [Theory]
    [InlineData("DUEL_TURN")]
    [InlineData("DuelTurn")]
    [InlineData("决斗回合")]
    public void Hook_UsesOwnParameterDocumentationEvenWhenAnotherHookHasTheSameKey(string name)
    {
        string prefix = $"@{name}(\"battle\", ";
        var doc = Open("battle.erk", prefix + "PRIORITY: ");
        var item = Completion(doc, 0, prefix.Length, "PRIORITY");
        Assert.Contains("触发优先级", item.Documentation!.Value);
        var hover = _features.GetHover(doc, new(0, prefix.Length + 2))!;
        Assert.Contains(item.Documentation.Value, hover.Contents.Value);
        var signature = Signature(doc, 0).Signatures[0];
        Assert.StartsWith($"@{name}(", signature.Label);
        Assert.Equal(item.Documentation, signature.Parameters[1].Documentation);
    }

    [Fact]
    public void Kojo_AliasCompletionAndNamedArgumentsUseTheSelectedHook()
    {
        var doc = Open("battle.erk", "@特\n@决斗回合(\"battle\", CRITICAL: ");
        string primary = Completion(doc, 0, 1, "@CUTIN").InsertText!;
        Assert.Equal("特写" + primary["CUTIN".Length..], Completion(doc, 0, 2, "@特写").InsertText);
        var help = Signature(doc, 1);
        Assert.Equal(2, help.ActiveParameter);
        Assert.Contains("决胜", help.Signatures[0].Parameters[help.ActiveParameter].Documentation!.Value);
    }

    [Fact]
    public void Kojo_SpeakerSnippetAndDotCompletionUseTheSameRegisteredExpressions()
    {
        var doc = Open("battle.erk", ".thinking: hello");
        Assert.Contains("thinking", Completion(doc, 0, 0, ".smile: ...").InsertText);
        Assert.Equal("thinking", Completion(doc, 0, 1, "thinking").Label);
        Assert.Contains("thinking", _features.GetHover(doc, new(0, 3))!.Contents.Value);
    }

    [Fact]
    public void OpenConfig_SpeakerExpressionsAndFlagTypesStayConsistentAcrossLanguages()
    {
        var config = Open("cast.erc", """
            chara("mei")
                set_expressions(wave, nod)
            flag("tickets")
                set_type(int)
            """);
        var kojo = Open("mei.erk", "mei.wave: hi");
        var expressions = _features.GetCompletions(kojo, new(0, 4)).Items;
        Assert.Equal(["nod", "wave"], expressions.Select(e => e.Label).ToArray());
        Assert.Contains("wave", _features.GetHover(kojo, new(0, 5))!.Contents.Value);
        Assert.Contains("wave", Completion(kojo, 0, 0, "mei").InsertText);
        Assert.StartsWith("mei:\n    ", Completion(kojo, 0, 0, "mei:").InsertText);
        var group = Open("port.erk", "@KOJO talk\n    mei:\n        @IF true\n            .wave：早。\n        .\n    .");
        Assert.Contains("wave", _features.GetHover(group, new(3, 14))!.Contents.Value);
        Assert.Equal(["nod", "wave"], _features.GetCompletions(group, new(4, 9)).Items.Select(i => i.Label).ToArray());
        Assert.Contains("thinking", Completion(group, 5, 5, "thinking").Label);
        var script = Open("cast.ers", "mei.wave(\"hi\")\nworld.flags.tickets");
        Assert.Contains("text: string", Completion(script, 0, 4, "wave").Detail);
        Assert.Equal("int", Completion(script, 1, 12, "tickets").Detail);
        Assert.Contains("tickets: int", _features.GetHover(script, new(1, 14))!.Contents.Value);
        _workspace.CloseDocument(config.Uri);
        var refreshed = _workspace.AnalyzeDocument(kojo.Uri)!;
        Assert.DoesNotContain(_features.GetCompletions(refreshed, new(0, 4)).Items, item => item.Label == "wave");
    }

    [Fact]
    public void Script_NestedCallKeepsItsOwnSignatureAndMemberDocumentation()
    {
        var doc = Open("render.ers", "const sb = new StringBuilder()\nsb.append_line(Ok(\nsb.append_line(");
        Assert.StartsWith("Ok(", Signature(doc, 1).Signatures[0].Label);
        var member = Completion(doc, 2, 3, "append_line");
        Assert.NotNull(member.Documentation);
        Assert.Equal(member.Documentation, Signature(doc, 2).Signatures[0].Documentation);
    }

    [Fact]
    public void Kojo_EmbeddedCallsKeepScriptSignatureAndDoNotCountNestedCommas()
    {
        var doc = Open("battle.erk", "@CUTIN(Ok(\n@特写 Ok(\"a,b\"), ");
        Assert.StartsWith("Ok(", Signature(doc, 0).Signatures[0].Label);
        Assert.Equal(1, Signature(doc, 1).ActiveParameter);
    }

    [Fact]
    public void Script_ResultAndArrayMembersUseCompilerTypes()
    {
        var doc = Open("types.ers", """
            let result: Result<int, string> = Ok(2)
            result.unwrap_or(0)
            let numbers: int[] = [1, 2]
            numbers.push(3)
            """);
        Assert.DoesNotContain(_features.GetDiagnostics(doc), d => d.Severity == LspDiagnosticSeverity.Error);
        var result = Completion(doc, 1, 7, "unwrap_or");
        Assert.Contains("fallback: int", result.Detail);
        Assert.Contains("fallback: int", _features.GetHover(doc, new(1, 11))!.Contents.Value);
        Assert.Equal("unwrap_or(fallback: int): int", _features.GetSignatureHelp(doc, new(1, 17))!.Signatures[0].Label);
        Assert.Equal("push(item: int): void", _features.GetSignatureHelp(doc, new(3, 13))!.Signatures[0].Label);
    }

    [Theory]
    [InlineData("set_target_lua", "LuaTarget")]
    [InlineData("add_rules", "EraRule")]
    [InlineData("add_generators", "EraGenerator")]
    [InlineData("add_i18n", "I18n")]
    [InlineData("ctx.configs", "ConfigKind")]
    public void BuildArguments_OfferEveryRegisteredConstantAndItsStringValue(string function, string group)
    {
        var doc = Open("build.ers", $"{function}(\n{function}(\"");
        var constants = _features.GetCompletions(doc, new(0, doc.Lines[0].Length)).Items;
        var strings = _features.GetCompletions(doc, new(1, doc.Lines[1].Length)).Items;
        foreach (var (member, value) in Runtime.Workspace.EraBuildDslGlobals.BuiltInConstantGroups[group])
        {
            Assert.Single(constants, i => i.Label == $"{group}.{member}");
            Assert.Single(strings, i => i.Label == value);
        }
        if (group == "ConfigKind") Assert.Contains(strings, i => i.Label == "recipe");
    }

    [Fact]
    public void Script_VariadicSignatureKeepsTheRestParameterActive()
    {
        InventoryRegistry.ConfigureLsp(_workspace);
        var doc = Open("sum.ers", "sum_items(1, 2, ");
        var help = Signature(doc, 0);
        Assert.Equal(0, help.ActiveParameter);
        Assert.Contains("...items", help.Signatures[0].Label);
    }

    [Fact]
    public void Config_CustomKeyReferencesFollowOpenDocumentsAndExcludeOtherKindsAndText()
    {
        var parent = Open("base.erc", "配方(\"latte\")\n    set_name(\"拿铁\")");
        Open("items.erc", "item(\"latte\")");
        var child = Open("cold.erc", "recipe(\"iced\")\n    extends(\"latte\")\n    set_name(\"latte\")");
        var pos = new LspPosition(1, 15);
        Assert.Equal("拿铁", Completion(child, 1, 13, "latte").Detail);
        Assert.Contains("拿铁", _features.GetHover(child, pos)!.Contents.Value);
        var definition = Assert.IsType<LspLocation>(_features.GetDefinition(child, pos));
        Assert.Equal(parent.Uri, definition.Uri);
        Assert.Equal(new LspPosition(0, 4), definition.Range.Start);
        Assert.Equal(child.Uri, Assert.Single(_features.GetReferences(parent, new(0, 6), false)).Uri);
        var edits = _features.RenameSymbol(child, pos, "flat_white")!.Changes;
        Assert.Equal(2, edits.Count);
        Assert.Equal(new LspPosition(0, 4), Assert.Single(edits[parent.Uri]).Range.Start);
        var edit = Assert.Single(edits[child.Uri]);
        Assert.Equal(new LspRange(new(1, 13), new(1, 18)), edit.Range);
        Assert.Equal("flat_white", edit.NewText);

        var script = Open("price.ers", "const latte = 1");
        var rename = _features.RenameSymbol(script, new(0, 7), "price")!;
        Assert.DoesNotContain(parent.Uri, rename.Changes.Keys);
        Assert.DoesNotContain(rename.Changes.GetValueOrDefault(child.Uri) ?? [], e => e.Range.Start.Line == 1);

        _workspace.CloseDocument(parent.Uri);
        var refreshed = _workspace.AnalyzeDocument(child.Uri)!;
        Assert.Null(_features.GetDefinition(refreshed, pos));
        Assert.DoesNotContain(_features.GetCompletions(refreshed, new(1, 13)).Items, item => item.Label == "latte");
    }

    [Fact]
    public void Config_BareKeysAndInheritReplaceOnlyTheOriginalTokens()
    {
        var doc = Open("base.erc", "配方(tea)\nrecipe(cold)\n    inherit(tea)\n    set_category(tea)");
        var edits = _features.RenameSymbol(doc, new(2, 14), "oolong")!.Changes[doc.Uri];
        Assert.Equal([new LspRange(new(2, 12), new(2, 15)), new LspRange(new(0, 3), new(0, 6))],
            edits.Select(e => e.Range).ToArray());
    }

    [Fact]
    public void HostFallback_ResolvesLaterDeclarationsAndNeverOverridesExplicitRegistration()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "A.cs"), "SetHostObject(\"guest\", Guest.HostType)");
        File.WriteAllText(Path.Combine(_root.FullName, "Z.cs"), """
            [EraHostType]
            public partial class Guest
            {
                public int Score { get; set; }
            }
            """);
        _workspace.SetWorkspaceRoots([_root.FullName]);
        var doc = Open("guest.ers", "guest.");
        Assert.Equal("int", Completion(doc, 0, 6, "score").Detail);
        Assert.True(_workspace.TryGetCSharpHostLocation("guest", out var location));
        Assert.Equal("Z.cs", Path.GetFileName(location.FilePath));
        _workspace.ConfigureCatalog = catalog => catalog.RegisterGlobal("guest", Semantics.EraType.String);
        doc = _workspace.AnalyzeDocument(doc.Uri)!;
        Assert.Contains(_features.GetCompletions(doc, new(0, 6)).Items, item => item.Label == "length");
        Assert.DoesNotContain(_features.GetCompletions(doc, new(0, 6)).Items, item => item.Label == "score");
    }
}
