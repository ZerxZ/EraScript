using EraScript.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace EraScript.Tests;

public sealed class GeneratorDriverTests
{
    [Fact]
    public void LocalizationChangeInvalidatesTheGeneratedField()
    {
        const string input = """
            [EraConfig("menu")] public partial class Menu {
                [EraConfigField(Localized = false)] public string Name { get; set; } = "";
            }
            """;
        var first = Compile(input);
        var driver = Driver(new EraConfigGenerator()).RunGenerators(first);
        Assert.Contains("Localized = false", Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString());
        var changed = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(input.Replace("false", "true")).SyntaxTrees.Single());
        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out _);
        Assert.Contains("Localized = true", Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString());
        Assert.DoesNotContain(output.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("item", "location")]
    [InlineData("small", "large")]
    [InlineData("false", "true")]
    public void FieldRulesOnlyInvalidateTheEditedDescriptor(string from, string to)
    {
        const string input = """
            [EraConfig] public partial class Shipment {
                [EraReference("item", AllowEmptyCatalog = false)] public string? Gift { get; set; }
                [EraAllowedValues("small", "medium")] public string? Size { get; set; }
            }
            [EraConfig] public partial class Untouched { public int Price { get; set; } }
            """;
        var first = Compile(input);
        var driver = Driver(new EraConfigGenerator()).RunGenerators(first);
        var changed = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(input.Replace(from, to)).SyntaxTrees.Single());
        var result = Assert.Single(driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out _).GetRunResult().Results);
        var reasons = result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs)
            .Select(o => o.Reason).ToArray();
        Assert.Single(reasons, r => r == IncrementalStepRunReason.Cached);
        Assert.Single(reasons, r => r == IncrementalStepRunReason.Modified);
        Assert.DoesNotContain(output.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
    }

    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Append(typeof(EraCompiler).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(p => MetadataReference.CreateFromFile(p)).ToArray();

    private static CSharpCompilation Compile(string source) =>
        CSharpCompilation.Create("Downstream",
            [CSharpSyntaxTree.ParseText("using EraScript.Attributes;\n" + source, path: "Pack.cs")],
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

    private static GeneratorDriver Driver(params IIncrementalGenerator[] generators) =>
        CSharpGeneratorDriver.Create(generators.Select(g => g.AsSourceGenerator()),
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));

    [Theory]
    [InlineData("ERAGEN001", "[EraConfig] public class Broken { }")]
    [InlineData("ERAGEN002", "[EraGlobal] public static partial class Broken { public static void F(System.DateTime value) {} }")]
    [InlineData("ERAGEN003", "[EraGlobal] public static partial class Broken { public static void F(int n) {} public static void F(string s) {} }")]
    [InlineData("ERAGEN004", "[EraGlobal] public static partial class Broken { public static void F(ref int n) {} }")]
    [InlineData("ERAGEN005", "[EraConfig] public partial class Broken { [EraConfigField(Aliases = new[]{ \"cost\" })] public int Price {get;set;} public int Cost {get;set;} }")]
    [InlineData("ERAGEN006", "[EraSerializable] public class Broken { private Broken() {} }")]
    [InlineData("ERAGEN007", "[EraKojoLibrary] public static partial class Broken { [EraKojoCommand(\"FADE\")] public static void A() {} [EraKojoCommand(\"FADE\")] public static void B() {} }")]
    [InlineData("ERAGEN008", "[EraSerializable] public class Broken { public int[,] Matrix {get;set;} = new int[1,2]; }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraRange(5, 2)] public int Cost {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraRange(1, 5)] public bool Cost {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraLength(-1, 5)] public string? Name {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraElementRange(1, 5)] public int Cost {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraReference(\"item\")] public int Cost {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraReference(\"item\", MapKey = true)] public string? Text {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraReference(\"item\"), EraReference(\"flag\")] public string? Text {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraAllowedValues(\"ABC\", \"abc\", IgnoreCase = true)] public string? Text {get;set;} }")]
    [InlineData("ERAGEN009", "[EraConfig] public partial class Broken { [EraAllowedValues] public string? Text {get;set;} }")]
    public void InvalidDeclarationsPointAtHostSource(string code, string source)
    {
        var compilation = Compile(source);
        var run = Driver(new EraDiagnosticsGenerator()).RunGenerators(compilation).GetRunResult();
        var error = Assert.Single(run.Diagnostics, d => d.Id == code);
        Assert.Equal("Pack.cs", error.Location.GetLineSpan().Path);
        Assert.Equal(1, error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void DuplicateHooksAreScopedToTheSelectedRegistry()
    {
        const string definitions = """
            [EraKojoHook("WELCOME"), EraRegistryGroup("a")] public partial class HelloHook { }
            [EraKojoHook("OTHER", Aliases = new[] { "welcome" }), EraRegistryGroup("b")] public partial class IntroHook { }
            """;
        var both = Compile(definitions + "\n[EraRegistry] public static partial class All { }");
        var selected = Compile(definitions + "\n[EraRegistry(\"a\")] public static partial class Selected { }");
        var driver = Driver(new EraRegistryGenerator());
        Assert.Contains(driver.RunGenerators(both).GetRunResult().Diagnostics, d => d.Id == "ERAGEN007");
        Assert.Empty(driver.RunGenerators(selected).GetRunResult().Diagnostics);
    }

    [Fact]
    public void ManyModelsOnlyRegenerateTheChangedBinding()
    {
        const int count = 100;
        var source = string.Join("\n", Enumerable.Range(0, count).Select(i =>
            $"[EraGlobal] public static partial class Api{i} {{ public static int Value{i}() => {i}; }}"));
        var first = Compile(source);
        var driver = Driver(new EraBindingGenerator()).RunGenerators(first);
        var changed = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(source.Replace("Value50()", "Renamed()")).SyntaxTrees.Single());
        var result = Assert.Single(driver.RunGenerators(changed).GetRunResult().Results);
        Assert.Equal(count, result.GeneratedSources.Length);
        var reasons = result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs)
            .Select(o => o.Reason).ToArray();
        Assert.Equal(count - 1, reasons.Count(r => r == IncrementalStepRunReason.Cached));
        Assert.Single(reasons, r => r == IncrementalStepRunReason.Modified);
    }

    [Fact]
    public void DialogueTypeAndPacingEffectInvalidateTheGeneratedLibrary()
    {
        const string input = """
            [EraKojoLibrary(SchemaOnly = true)]
            [EraKojoMetaKey("STYLE", "style", Targets = EraKojoMetaTarget.Dialogue,
                DialogueValue = EraKojoLiteralKind.Text)]
            [EraKojoPacingTag("[step]", "step", Effect = EraKojoPacingEffect.Host)]
            public static partial class Cues {}
            """;
        var first = Compile(input);
        var driver = Driver(new EraKojoGenerator()).RunGenerators(first);
        var before = Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString();
        var withType = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(input.Replace(".Text", ".Identifier")).SyntaxTrees.Single());
        driver = driver.RunGenerators(withType);
        var typed = Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString();
        Assert.NotEqual(before, typed);
        Assert.Contains("DialogueValue =", typed);
        var withEffect = withType.ReplaceSyntaxTree(withType.SyntaxTrees.Single(),
            Compile(input.Replace(".Text", ".Identifier").Replace(".Host", ".Confirm")).SyntaxTrees.Single());
        driver = driver.RunGeneratorsAndUpdateCompilation(withEffect, out var output, out _);
        var after = Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString();
        Assert.NotEqual(typed, after);
        Assert.Contains("Effect =", after);
        Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void InlinePermissionAloneInvalidatesTheCommandDescriptor()
    {
        const string input = """
            [EraKojoLibrary] public static partial class Sound {
                [EraKojoCommand("DING", AllowInline = false)]
                public static void Ding() {}
            }
            """;
        var first = Compile(input);
        var driver = Driver(new EraKojoGenerator()).RunGenerators(first);
        var changed = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(input.Replace("false", "true")).SyntaxTrees.Single());
        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out _);
        Assert.Contains("AllowInline = true", Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString());
        Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void KojoArgumentStyleChangeUpdatesTheGeneratedDescriptor()
    {
        const string input = """
            [EraKojoLibrary] public static partial class Captions {
                [EraKojoCommand("SIGN", ArgumentStyle = EraKojoArgumentStyle.Text)]
                public static void Sign(string value) {}
                [EraKojoCommand("CAST", ArgumentStyle = EraKojoArgumentStyle.Names)]
                public static void Cast(string actor, string mood) {}
            }
            """;
        var first = Compile(input);
        var driver = Driver(new EraKojoGenerator()).RunGenerators(first);
        var before = Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString();
        var changed = first.ReplaceSyntaxTree(first.SyntaxTrees.Single(),
            Compile(input.Replace(".Text", ".Names")).SyntaxTrees.Single());
        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out _);
        var after = Assert.Single(driver.GetRunResult().GeneratedTrees).GetText().ToString();
        Assert.NotEqual(before, after);
        Assert.Contains("ArgumentStyle =", after);
        Assert.Contains("SIGN ${1:value}", before);
        Assert.Contains("CAST ${1:actor} ${2:mood}", after);
        Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UnrelatedChangesDoNotInvalidateGeneratedSources()
    {
        const string input = """
            [EraConfig("kit")] public partial class Kit { public int Price {get;set;} }
            [EraKojoLibrary] public static partial class Stage { public static int Open(int value)=>value; }
            [EraGlobal] public static partial class Host { public static int Ping(int value)=>value; }
            [EraSerializable] public partial class Save { public int Id {get;set;} }
            """;
        var unrelated = CSharpSyntaxTree.ParseText("class Other { int Value => 1; }");
        var first = Compile(input).AddSyntaxTrees(unrelated);
        var driver = Driver(new EraBindingGenerator(), new EraKojoGenerator(), new EraConfigGenerator(),
            new EraSerializerGenerator()).RunGenerators(first);
        var second = first.ReplaceSyntaxTree(unrelated, CSharpSyntaxTree.ParseText("class Other { int Value => 2; }"));
        driver = driver.RunGenerators(second);
        foreach (var result in driver.GetRunResult().Results)
        {
            Assert.Single(result.GeneratedSources);
            var outputs = result.TrackedOutputSteps.Values.SelectMany(steps => steps).SelectMany(step => step.Outputs);
            Assert.NotEmpty(outputs);
            Assert.All(outputs, o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
        }
        var changed = second.ReplaceSyntaxTree(first.SyntaxTrees.First(), Compile(input.Replace("Price", "Cost")
            .Replace("Open", "Close").Replace("Ping", "Pong").Replace("Id", "ItemId")).SyntaxTrees.Single());
        driver = driver.RunGeneratorsAndUpdateCompilation(changed, out var output, out var errors);
        Assert.Empty(errors);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning));
        foreach (var result in driver.GetRunResult().Results)
            Assert.Contains(result.TrackedOutputSteps.Values.SelectMany(s => s).SelectMany(s => s.Outputs),
                o => o.Reason == IncrementalStepRunReason.Modified);
    }
}
