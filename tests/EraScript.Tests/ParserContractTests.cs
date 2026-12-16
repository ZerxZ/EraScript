using EraScript.Ast;
using EraScript.Parsing;
using Xunit;

namespace EraScript.Tests;

public sealed class ParserContractTests
{
    private static EraExpr Expression(string source)
    {
        var (file, errors) = EraParser.Parse("let result = " + source, "expression.ers");
        Assert.Empty(errors);
        var top = Assert.IsType<TopLevelStmtDecl>(Assert.Single(file!.Declarations));
        return Assert.IsType<VarDeclStmt>(top.Statement).Initializer;
    }

    [Fact]
    public void AssignmentConditionPipeAndCoalescingHaveDistinctPrecedence()
    {
        var assignment = Assert.IsType<AssignExpr>(Expression(
            "outcome = backup ??= ok ? a || b && c ?? d ?? e |> render : missing ? left : right"));
        Assert.Equal("=", assignment.Operator);
        var fallback = Assert.IsType<AssignExpr>(assignment.Value);
        Assert.Equal("??=", fallback.Operator);
        var conditional = Assert.IsType<ConditionalExpr>(fallback.Value);
        var pipe = Assert.IsType<PipeExpr>(conditional.WhenTrue);
        var coalesce = Assert.IsType<BinaryExpr>(pipe.Input);
        Assert.Equal("??", coalesce.Operator);
        Assert.True(coalesce.Left is BinaryExpr { Operator: "||", Right: BinaryExpr { Operator: "&&" } });
        Assert.True(coalesce.Right is BinaryExpr { Operator: "??" });
        Assert.IsType<ConditionalExpr>(conditional.WhenFalse);
    }

    [Fact]
    public void GenericCallsSlicesAndComparisonsSurviveOperatorBacktracking()
    {
        var chain = Assert.IsType<ChainedComparisonExpr>(Expression(
            "low < take<int>(items)[1..endAt][^1] * -2 + 5 - offset <= high"));
        Assert.Equal(["<", "<="], chain.Operators);
        var subtract = Assert.IsType<BinaryExpr>(chain.Operands[1]);
        Assert.Equal("-", subtract.Operator);
        var add = Assert.IsType<BinaryExpr>(subtract.Left);
        Assert.Equal("+", add.Operator);
        var multiply = Assert.IsType<BinaryExpr>(add.Left);
        Assert.Equal("*", multiply.Operator);
        Assert.True(multiply.Right is UnaryExpr { Operator: "-" });
        var index = Assert.IsType<IndexExpr>(multiply.Left);
        Assert.True(index.FromEnd);
        var slice = Assert.IsType<SliceExpr>(index.Target);
        var call = Assert.IsType<CallExpr>(slice.Target);
        Assert.True(Assert.Single(call.TypeArguments!) is SimpleTypeRef { Name: "int" });
    }

    [Fact]
    public void MatchDistinguishesCallStatementAndGuardedExpression()
    {
        Assert.IsType<CallExpr>(Expression("match(value)"));
        var expr = Assert.IsType<SwitchExpr>(Expression("match(value) { -2 | 4 when active => 1, _ => 0 }"));
        var arm = expr.Arms[0];
        Assert.True(arm.Guard is IdentExpr { Name: "active" });
        var alternatives = Assert.IsType<OrPattern>(arm.Pattern);
        Assert.True(alternatives.Patterns[0] is ConstantPattern { Value: IntLiteralExpr { Value: -2 } });
        var (file, errors) = EraParser.Parse("match(value) { case -2 | 4 when active: return 1 }", "statement.ers");
        Assert.Empty(errors);
        var top = Assert.IsType<TopLevelStmtDecl>(Assert.Single(file!.Declarations));
        var branch = Assert.Single(Assert.IsType<SwitchStmt>(top.Statement).Cases);
        Assert.IsType<OrPattern>(branch.Pattern);
        Assert.True(branch.Guard is IdentExpr { Name: "active" });
    }

    [Fact]
    public void KeywordOperatorsSharePrecedenceWithTheirSymbolicForms()
    {
        var disjunction = Assert.IsType<BinaryExpr>(Expression("not ready or item not in bag and value is not null"));
        Assert.Equal("||", disjunction.Operator);
        Assert.True(disjunction.Left is UnaryExpr { Operator: "!" });
        var conjunction = Assert.IsType<BinaryExpr>(disjunction.Right);
        Assert.Equal("&&", conjunction.Operator);
        Assert.True(conjunction.Left is InExpr { Negated: true });
        Assert.True(conjunction.Right is IsNullExpr { Negated: true });
        var range = Assert.IsType<BinaryExpr>(Expression("1 .. 2 .. 3"));
        Assert.Equal("..", range.Operator);
        Assert.True(range.Right is BinaryExpr { Operator: ".." });
    }

    [Fact]
    public void TableKeysAndWithOverridesKeepTheirOwnSeparators()
    {
        var table = Assert.IsType<ObjectLiteralExpr>(Expression("""{ a = 1, ["b"] = 2, c: 3, name, ...more }"""));
        Assert.Equal(["a", "b", "c", "name", null], table.Entries.Select(e => e.Key));
        Assert.True(table.Entries[^1].IsSpread);
        var copy = Assert.IsType<WithCopyExpr>(Expression("recording with { c: 3, name, ...more }"));
        Assert.Equal(["c", "name", null], copy.Overrides.Select(e => e.Key));
        Assert.True(copy.Overrides[1].Value is IdentExpr { Name: "name" });
        var (_, diagnostics) = EraParser.Parse("let bad = recording with { c = 3 }", "copy.ers");
        Assert.Contains(diagnostics, error => error.Code == "ERA100");
    }

    [Theory]
    [InlineData("\n@FILE_TAGS(+)\n@KOJO start", "特性")]
    [InlineData("@KOJO start\n    @LET points = +", "语句")]
    [InlineData("@KOJO start\n    @IF +\n        > text", "表达式")]
    public void StorySnippetErrorsReferToOriginalSource(string source, string kind)
    {
        var (_, diagnostics) = EraParser.Parse(source, "source.erk");
        var error = Assert.Single(diagnostics, d => d.Message.StartsWith(kind + "语法错误", StringComparison.Ordinal));
        Assert.Equal("ERA100", error.Code);
        Assert.Equal("source.erk", error.Span.FilePath);
        Assert.Equal(2, error.Span.Line);
        Assert.Equal(source.Split('\n')[1].IndexOf('+') + 1, error.Span.Column);
    }

    [Fact]
    public void MixedLineEndingsKeepDialogueSpacingDirectivesAndOriginalLineNumbers()
    {
        const string source = "@ALIAS 店长 = self.smile\r\n@KOJO start\r" +
            "\t店长：  店长好\u2028再见\n\t>  @RETURN\r\n\t@RETURN\n\t店长: 明天见\r\n";
        var (file, diagnostics) = ErkKojoParser.Parse(source, "morning.erk");
        var warning = Assert.Single(diagnostics);
        Assert.Equal("ERA245", warning.Code);
        Assert.Equal(6, warning.Span.Line);
        var section = Assert.IsType<FunctionDecl>(Assert.Single(file!.Declarations));
        var lines = section.Body.Statements.OfType<ExprStmt>().ToArray();
        Assert.Equal([3, 4, 6], lines.Select(line => line.Span.Line));
        Assert.Equal([" 店长好\u2028再见", " @RETURN", "明天见"], lines.Select(line =>
            Assert.IsType<StringLiteralExpr>(Assert.IsType<CallExpr>(line.Expression).Arguments[0].Value).Value));
    }

    [Fact]
    public void RecoveryPreservesTheDecoratedGenericSignatureAndFollowingDeclarations()
    {
        const string source = """
            @FILE_TAGS("chapter")
            @TAGS("bonus")
            @Event("read", once: true)
            export function read<T: Marker>(input: T, count: int = 2): T {
                let broken = 1
                return input
            }
            export const after = 42
            """;
        var (valid, errors) = EraParser.Parse(source, "recover.ers");
        Assert.Empty(errors);
        var (recovered, diagnostics) = EraParser.Parse(source.Replace("broken = 1", "broken = +"), "recover.ers");
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("ERA100", diagnostic.Code);
        Assert.Equal(5, diagnostic.Span.Line);
        var good = Assert.IsType<FunctionDecl>(valid!.Declarations[0]);
        var fn = Assert.IsType<FunctionDecl>(recovered!.Declarations[0]);
        Assert.Equal(good.Span, fn.Span);
        Assert.Equal(good.Body.Span, fn.Body.Span);
        Assert.Equal(good.Name, fn.Name);
        Assert.True(fn.IsExport);
        Assert.Equal(good.TypeParameters!.ToArray(), fn.TypeParameters!.ToArray());
        Assert.Equal(good.Parameters.ToArray(), fn.Parameters.ToArray());
        Assert.Equal(good.ReturnType, fn.ReturnType);
        Assert.Equal(["chapter", "bonus"], fn.EventTags);
        Assert.Equal("Event", Assert.Single(fn.Attributes).Name);
        Assert.Equal(good.Body.Statements[1], Assert.Single(fn.Body.Statements));
        Assert.Equal(valid.Declarations[1], recovered.Declarations[1]);
    }
}
