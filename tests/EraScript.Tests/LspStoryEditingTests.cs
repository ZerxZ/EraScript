using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using Xunit;

namespace EraScript.Tests;

public sealed class LspStoryEditingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EraStoryEditing-");
    private readonly EraLspWorkspace _workspace = new();
    private readonly EraLspFeatures _features;

    public LspStoryEditingTests()
    {
        _workspace.SetWorkspaceRoots([_root.FullName]);
        _features = new(_workspace);
    }

    private AnalyzedDocument Open(string file, string source)
    {
        string uri = EraLspWorkspace.FilePathToUri(Path.Combine(_root.FullName, file));
        _workspace.OpenDocument(uri, source);
        return _workspace.AnalyzeDocument(uri)!;
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void SectionReferencesAndRenameUseTheImportedLibraryAndExactNameRanges()
    {
        const string library = "@PRESET focus\n    @CLEAR\n@FRAGMENT show\n    @CALL focus";
        var first = Open("one/tools.erk", library);
        Open("two/tools.erk", library);
        const string page = """
            @IMPORT { show, focus } FROM "./one/tools.erk"
            @KOJO opening
                @CALL focus
                mei: focus
                @JUMP focus
            """;
        var caller = Open("page.erk", page);
        Open("other.erk", page.Replace("one/", "two/"));
        var cursor = new LspPosition(2, 12);
        var definition = Assert.IsType<LspLocation>(_features.GetDefinition(caller, cursor));
        Assert.Equal(first.Uri, definition.Uri);
        Assert.Equal(new LspRange(new(0, 8), new(0, 13)), definition.Range);
        Assert.Equal(definition, _features.GetDefinition(caller, new(0, 18)));
        Assert.Contains("@PRESET focus", _features.GetHover(caller, cursor)!.Contents.Value);
        Assert.Equal(4, _features.GetReferences(caller, cursor, false).Count);
        var edit = _features.RenameSymbol(caller, cursor, "zoom")!;
        Assert.Equal(2, edit.Changes.Count);
        Assert.Equal([3, 0], edit.Changes[first.Uri].Select(e => e.Range.Start.Line));
        Assert.Equal([4, 2, 0], edit.Changes[caller.Uri].Select(e => e.Range.Start.Line));
        Assert.Null(_features.RenameSymbol(first, new(0, 10), "opening"));
        Assert.Null(_features.RenameSymbol(caller, cursor, "show"));
        Assert.Equal(definition.Range, _features.GetDocumentSymbols(first)[0].SelectionRange);
    }

    [Fact]
    public void LocalJumpAndPresetCompletionRespectPrivateSectionsAndUnsavedChanges()
    {
        var scene = Open("scene.erk", "@KOJO start\n\t@JUMP again\n@KOJO again\n    > again");
        Open("unrelated.erk", "@KOJO again\n    @JUMP again");
        var refs = _features.GetReferences(scene, new(1, 8));
        Assert.Equal(2, refs.Count);
        Assert.All(refs, r => Assert.Equal(scene.Uri, r.Uri));
        Assert.Equal(7, refs.Single(r => r.Range.Start.Line == 1).Range.Start.Character);
        Open("shots.erk", "@PRESET zoom\n    @CLEAR\n@FRAGMENT talk\n    > hi");
        var doc = Open("stage.erk", "@IMPORT { zoom, talk } FROM \"./shots.erk\"\n@KOJO start\n    @CALL intro\n@PRESET intro\n    @CALL zoom");
        var option = Assert.Single(_features.GetCompletions(doc, new(4, 10)).Items);
        Assert.Equal("zoom", option.Label);
        Assert.Contains("shots.erk", option.Detail);
        Open("shots.erk", "@FRAGMENT zoom\n    > bye\n@FRAGMENT talk\n    > hi");
        Assert.Empty(_features.GetCompletions(_workspace.AnalyzeDocument(doc.Uri)!, new(4, 10)).Items);
    }

    [Fact]
    public void SpeakerAliasNavigatesToItsCharacterAndRenamesOnlyActualSpeakers()
    {
        var cast = Open("cast.erc", "chara(\"hayate\")\n    set_expressions(smile)");
        var story = Open("page.erk", """
            @ALIAS 林飒 = hayate.smile
            @KOJO opening
                林飒: 这是林飒的信。
                mei， 林飒: 林飒
            """);
        Open("other.erk", "@ALIAS 林飒 = hayate\n@KOJO other\n    林飒: bye");
        var cursor = new LspPosition(2, 5);
        var definition = Assert.IsType<LspLocation>(_features.GetDefinition(story, cursor));
        Assert.Equal(story.Uri, definition.Uri);
        Assert.Equal(new LspRange(new(0, 7), new(0, 9)), definition.Range);
        Assert.Equal(cast.Uri, _features.GetDefinition(story, definition.Range.Start)!.Uri);
        Assert.Contains("hayate.smile", _features.GetHover(story, cursor)!.Contents.Value);
        Assert.Null(_features.RenameSymbol(story, cursor, "hayate"));
        var edits = Assert.Single(_features.RenameSymbol(story, cursor, "店长")!.Changes);
        Assert.Equal(story.Uri, edits.Key);
        Assert.Equal([9, 4, 7], edits.Value.Select(e => e.Range.Start.Character));
    }

    [Fact]
    public void AliasRangesUseSourceColumnsWithTabsAndRepeatedNamesInTheDialogue()
    {
        var story = Open("alias.erk", "@ALIAS 店长 = mei.smile\r\n@KOJO begin\r\n\t店长：店长好。\r\n\t> 店长");
        var edits = Assert.Single(_features.RenameSymbol(story, new(2, 1), "店员")!.Changes);
        Assert.Equal([new LspRange(new(2, 1), new(2, 3)), new LspRange(new(0, 7), new(0, 9))],
            edits.Value.Select(edit => edit.Range));
    }

    [Fact]
    public void ProjectActorKindsAreOptInAndPreferBuiltInCharacters()
    {
        var guest = Open("guest.erc", "guest(\"lin\")\n    set_name(\"林飒\")\n    set_portrait(\"lin\")");
        var doc = Open("page.erk", "@ALIAS 店长 = lin\n@KOJO start\n    店长: 你好");
        Assert.DoesNotContain(Suggestions("@SHOW |"), item => item.Label == "lin");
        _workspace.SetActorConfigKinds(["guest"]);
        Assert.Contains("林飒", Assert.Single(Suggestions("@SHOW |"), item => item.Label == "lin").Detail);
        Assert.Equal(guest.Uri, _features.GetDefinition(_workspace.AnalyzeDocument(doc.Uri)!, new(0, 7))!.Uri);
        var main = Open("main.erc", "chara(\"lin\")\n    set_name(\"主角\")");
        Assert.Equal(main.Uri, _features.GetDefinition(_workspace.AnalyzeDocument(doc.Uri)!, new(0, 7))!.Uri);
        _workspace.CloseDocument(main.Uri);
        _workspace.SetActorConfigKinds([]);
        Assert.DoesNotContain(Suggestions("@SHOW |"), item => item.Label == "lin");
    }

    private const string Manifest = """
        {
          "Actor": ["lin", "mei"], "Expression": ["wave", "nod", "grin"],
          "Appearance": ["coat"], "Motion": ["bow"], "Position": ["left", "right"],
          "Anchor": ["door"], "Background": ["pier"], "Transition": ["fade"],
          "Voice": ["port.hello"], "Music": ["harbor"],
          "Locales": { "ja": { "Voice": ["port.hello", "port.goodbye"] } }
        }
        """;

    private IReadOnlyList<LspCompletionItem> Suggestions(string markedLine)
    {
        int col = markedLine.IndexOf('|');
        var doc = Open("stories/page.erk", "@KOJO opening\n    " + markedLine.Remove(col, 1));
        return _features.GetCompletions(doc, new(1, col + 4)).Items;
    }

    [Theory]
    [InlineData("@MOVE |", "lin,mei,zoe")]
    [InlineData("@SHOW mei |", "nod,wave")]
    [InlineData("@SHOW mei wave |", "left,right")]
    [InlineData("@MOVE mei r|", "right")]
    [InlineData("@SCENE |", "pier")]
    [InlineData("@SCENE pier |", "fade")]
    [InlineData("@CAMERA |", "door")]
    [InlineData("@LOOK mei |", "coat")]
    [InlineData("mei: 欢迎 [@ANIMATE mei |]", "bow")]
    [InlineData("mei: 欢迎 [@MOVE mei left & @FACE mei |]", "nod,wave")]
    [InlineData("@VOICE port.|", "port.goodbye,port.hello")]
    [InlineData("mei: 欢迎 [ID: greet, VOICE: port.h|]", "port.hello")]
    [InlineData("@BGM \"h|\"", "harbor")]
    [InlineData("@BG(\"p|\")", "pier")]
    public void ResourceCompletionsUseTheCurrentSlotAndLiveCharacter(string line, string expected)
    {
        File.WriteAllText(Path.Combine(_root.FullName, "stage-resources.json"), Manifest);
        Open("cast.erc", "chara(\"mei\")\n    set_expressions(nod, wave)\nchara(\"zoe\")");
        Assert.Equal(expected.Split(','), Suggestions(line).Select(c => c.Label));
    }

    [Fact]
    public void ManifestLookupObservesLocalOverridesChangesAndDeletion()
    {
        string outer = Path.Combine(_root.FullName, "stage-resources.json");
        File.WriteAllText(outer, Manifest);
        string nearest = Path.Combine(_root.CreateSubdirectory("stories").FullName, "stage-resources.json");
        var item = Assert.Single(Suggestions("@VOICE port.h|i"));
        Assert.Equal("port.hello", item.TextEdit!.NewText);
        Assert.Equal(new LspRange(new(1, 11), new(1, 18)), item.TextEdit.Range);
        Assert.Equal("\"harbor\"", Assert.Single(Suggestions("@BGM |")).TextEdit!.NewText);
        File.WriteAllText(nearest, """{"Voice":["local"]}""");
        _workspace.OnFileChangedOnDisk(nearest);
        Assert.Equal("local", Assert.Single(Suggestions("@VOICE |")).Label);
        _workspace.OpenDocument(EraLspWorkspace.FilePathToUri(nearest), "{");
        Assert.Empty(Suggestions("@VOICE |"));
        _workspace.CloseDocument(EraLspWorkspace.FilePathToUri(nearest));
        File.Delete(nearest);
        _workspace.OnFileChangedOnDisk(nearest);
        Assert.Equal(2, Suggestions("@VOICE |").Count);
        Assert.DoesNotContain(Suggestions("@MOVE mei left |"), item => item.Label == "right");
    }

    private IReadOnlyList<LspCodeAction> Fixes(AnalyzedDocument doc, int line) =>
        _features.GetCodeActions(doc, new(new(line, 0), new(line, doc.Lines[line].Length)));

    private AnalyzedDocument Apply(AnalyzedDocument doc, LspCodeAction action)
    {
        var change = Assert.Single(action.Edit.Changes);
        Assert.Equal(doc.Uri, change.Key);
        var edit = Assert.Single(change.Value);
        Assert.Equal(edit.Range.Start.Line, edit.Range.End.Line);
        var lines = doc.Lines.ToArray();
        int line = edit.Range.Start.Line;
        lines[line] = lines[line][..edit.Range.Start.Character] + edit.NewText + lines[line][edit.Range.End.Character..];
        var updated = Open(Path.GetRelativePath(_root.FullName, doc.FilePath), string.Join("\n", lines));
        Assert.True(updated.CompileResult.Success, string.Join("\n", updated.CompileResult.Diagnostics));
        return updated;
    }

    [Fact]
    public void QuickFixDoesNotImportLibrariesFromAnotherWorkspaceRoot()
    {
        string left = _root.CreateSubdirectory("left").FullName;
        string right = _root.CreateSubdirectory("right").FullName;
        _workspace.SetWorkspaceRoots([left, right]);
        Open("left/stage.erk", "@PRESET zoom\n    @CLEAR");
        var doc = Open("right/page.erk", "@KOJO main\n    @CALL zoom");
        Assert.Empty(Fixes(doc, 1));
    }

    [Fact]
    public void MissingLibraryFixUsesExplicitRelativePathsAndExtendsExistingImports()
    {
        Open("shared/shots.erk", "@PRESET zoom\n    @CLEAR\n@FRAGMENT greet\n    > hello");
        Open("private.erk", "@KOJO zoom\n    > other");
        var doc = Open("stories/page.erk", "@KOJO start\n    @CALL zoom\n    @CALL greet");
        var imported = Apply(doc, Assert.Single(Fixes(doc, 1)));
        Assert.Equal("@IMPORT { zoom } FROM \"../shared/shots.erk\"", imported.Lines[0]);
        Assert.Null(_features.GetDefinition(imported, new(3, 12)));
        Assert.Empty(Fixes(imported, 2));
        var both = Apply(imported, Assert.Single(Fixes(imported, 3)));
        Assert.Equal("@IMPORT { zoom, greet } FROM \"../shared/shots.erk\"", both.Lines[0]);
        Assert.EndsWith("shots.erk", _features.GetDefinition(both, new(3, 11))!.Uri);
    }

    [Fact]
    public void OnlyPresetsAreEligibleForImportsIntoPresetsAndLibrariesStayStandalone()
    {
        Open("library.erk", "@FRAGMENT focus\n    > hi");
        Open("stage.erk", "@PRESET focus\n    @CLEAR");
        var doc = Open("scene.erk", "@KOJO start\n    @CALL enter\n@PRESET enter\n    @CALL focus");
        var fixedScene = Apply(doc, Assert.Single(Fixes(doc, 3)));
        Assert.Contains("stage.erk", fixedScene.Lines[0]);
        Assert.Empty(Fixes(Open("plain.erk", "@FRAGMENT intro\n    @CALL focus"), 1));
    }

    [Theory]
    [InlineData("@KOJO start\n    @SET count = 2", 1, "    @LET count = 2")]
    [InlineData("@KOJO start\n    @LET count = 0\n    @SET cuont = count + 1", 2, "    @SET count = count + 1")]
    [InlineData("@KOJO start\n    @JUMP #exut\n    @LABEL exit\n    > done", 1, "    @JUMP #exit")]
    [InlineData("@KOJO start\n    @CALL grret\n@FRAGMENT greet\n    > hi", 1, "    @CALL greet")]
    public void FocusedFixesChangeOnlyTheFaultyToken(string text, int line, string corrected)
    {
        var doc = Open("scene.erk", text);
        var fix = Assert.Single(Fixes(doc, line), f => !f.Title.Contains("声明") || corrected.Contains("@LET"));
        var updated = Apply(doc, fix);
        Assert.Equal(corrected, updated.Lines[line]);
        Assert.Empty(Fixes(updated, line));
    }

    [Theory]
    [InlineData("@KOJO start(x: int)\n    @SET x = 1")]
    [InlineData("@KOJO start\n    @SET x = x + 1")]
    [InlineData("@KOJO start\n    @JUMP #exut\n@KOJO other\n    @LABEL exit")]
    [InlineData("@KOJO start\n    mei: @JUMP #exut\n    @LABEL exit")]
    public void FixesDoNotInventDeclarationsOrJumpBetweenScopes(string text)
    {
        Assert.Empty(Fixes(Open("scene.erk", text), 1));
    }
}
