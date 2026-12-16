using EraScript.Semantics;
using Xunit;

namespace EraScript.Tests;

public sealed class SemanticScopeTests
{
    private static TypeCheckResult Check(string source)
    {
        var result = new EraCompiler().Compile(source, "scopes.ers");
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Assert.IsType<TypeCheckResult>(result.TypeInfo);
    }

    [Fact]
    public void BranchReturnsMergeWithinTheirOwnBody()
    {
        var types = Check("""
            function score(ready: bool) {
                let caption = () => { if (ready) { return "ready" } return "waiting" }
                let accepted = if (ready) { return true } else { false }
                if (accepted) { return 1 }
                return 2.5
            }
            function empty() { let nested = () => { return 1 } }
            """);
        Assert.Equal(EraType.Float, types.Functions["score"].ReturnType);
        Assert.Equal(EraType.Void, types.Functions["empty"].ReturnType);
    }

    [Fact]
    public void CallSiteInferenceUsesTheCalleeParametersAndKeepsCallerBindings()
    {
        var types = Check("""
            function identity(value) { return value }
            function describe(value: string) {
                let number = identity(12)
                return value
            }
            const first = identity(1)
            const second = identity("hello")
            const last = describe("test")
            """);
        Assert.Equal(EraType.Int, types.TopLevelSymbols["first"]);
        Assert.Equal(EraType.String, types.TopLevelSymbols["second"]);
        Assert.Equal(EraType.String, types.TopLevelSymbols["last"]);
        Assert.Equal(EraType.String, types.Functions["describe"].ReturnType);
    }

    [Fact]
    public void GetterAndMethodInferIndependentlyOfEachOtherAndTheirClosures()
    {
        var types = Check("""
            class Menu {
                public get title { return "menu" }
                public count() {
                    let other = () => { return false }
                    return 2
                }
            }
            const menu = new Menu()
            const title = menu.title
            const count = menu.count()
            """);
        Assert.Equal(EraType.String, types.TopLevelSymbols["title"]);
        Assert.Equal(EraType.Int, types.TopLevelSymbols["count"]);
    }

    [Fact]
    public void ChainedCallbacksProduceOneHintPerParameter()
    {
        var types = Check("""
            const values = [1, 2].map(first => first + 1).map(next => next * 2).filter(last => last > 1)
            const result = Ok(1).map(inner => inner + 1).map(outer => outer > 1)
            """);
        var hints = types.TypeHints.Where(h => h.Kind == TypeHintKind.Parameter).ToArray();
        Assert.Equal(["first", "next", "last", "inner", "outer"], hints.Select(h => h.Name));
        Assert.All(hints, hint => Assert.Equal(EraType.Int, hint.InferredType));
        Assert.Equal(EraType.Int, Assert.IsType<ArrayType>(types.TopLevelSymbols["values"]).Element);
        Assert.Equal(EraType.Bool, Assert.IsType<ResultType>(types.TopLevelSymbols["result"]).OkType);
    }

    [Fact]
    public void ChoiceValidationReusesInferredArgumentTypes()
    {
        var result = new EraCompiler().Compile("""
            function ask(options) { return 1 }
            ask([{ when: [1].some(item => item > 0), label: 42 }])
            """, "scopes.ers");
        var error = Assert.Single(result.Diagnostics, d => d.Code == "ERA204");
        Assert.Contains("LABEL", error.Message);
        Assert.Single(result.TypeInfo!.TypeHints, h => h.Kind == TypeHintKind.Parameter && h.Name == "item");
    }

    [Fact]
    public void NestedCallbackCannotFallThroughItsEnclosingSwitch()
    {
        var result = new EraCompiler().Compile("""
            function choose(value: int) {
                switch (value) {
                    case 1:
                        let invalid = () => { #through }
                        if (value == 1) { #through }
                    case _:
                        return 2
                }
            }
            """, "scopes.ers");
        var error = Assert.Single(result.Diagnostics, d => d.Code == "ERA213");
        Assert.Equal(4, error.Span.Line);
    }

    [Fact]
    public void ReturnMismatchIsReportedOnlyInTheDeclaringBody()
    {
        var result = new EraCompiler().Compile("""
            function outer(ready: bool): int {
                const nested = () => { return "ok" }
                if (ready) { return "bad" }
                return 1
            }
            """, "scopes.ers");
        var error = Assert.Single(result.Diagnostics, d => d.Code == "ERA204");
        Assert.Equal(3, error.Span.Line);
        Assert.Equal("scopes.ers", error.Span.FilePath);
    }
}
