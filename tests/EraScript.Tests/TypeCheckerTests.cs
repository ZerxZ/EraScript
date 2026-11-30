using EraScript.Diagnostics;
using Xunit;

namespace EraScript.Tests;

public sealed class TypeCheckerTests
{
    private readonly EraCompiler _compiler = new();

    [Fact]
    public void ConstReassignment_ProducesErrorERA201()
    {
        string code = """
            const x = 10
            x = 20
            """;

        var result = _compiler.Compile(code, "const.ers");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA201" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ReadonlyClassFieldReassignment_ProducesErrorERA202()
    {
        string code = """
            class Box(public readonly id: int) {
                public mutate() {
                    this.id = 99
                }
            }
            """;

        var result = _compiler.Compile(code, "readonly.ers");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA202" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void NullableAccessWithoutCheck_ProducesERA203_And_FlowNarrowingClearsIt()
    {
        string badCode = """
            function f(c: Chara?) {
                const name = c.name
            }
            """;

        var badResult = _compiler.Compile(badCode, "null_bad.ers");
        Assert.False(badResult.Success);
        Assert.Contains(badResult.Diagnostics, d => d.Code == "ERA203");

        string goodEarlyReturn = """
            function f(c: Chara?) {
                if (c is null) {
                    return
                }
                const name = c.name
            }
            """;

        var goodResult1 = _compiler.Compile(goodEarlyReturn, "null_ok1.ers");
        Assert.True(goodResult1.Success, string.Join("; ", goodResult1.Diagnostics));

        string goodBranch = """
            function f(c: Chara?) {
                if (c is not null) {
                    const name = c.name
                }
            }
            """;

        var goodResult2 = _compiler.Compile(goodBranch, "null_ok2.ers");
        Assert.True(goodResult2.Success, string.Join("; ", goodResult2.Diagnostics));
    }

    [Fact]
    public void InterfaceVerification_FlagsMissingMemberERA205()
    {
        string code = """
            interface IRunner {
                run(): void
            }

            class BrokenRunner() : IRunner {
                public walk() {
                }
            }
            """;

        var result = _compiler.Compile(code, "iface.ers");
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA205");
    }

    [Fact]
    public void CharacterExpressionAndTraitWhitelist_FlagsTyposERA206_And_ERA207()
    {
        string badExpr = """
            function talk(c: Chara) {
                c.smiel("拼错表情名")
            }
            """;
        var r1 = _compiler.Compile(badExpr, "bad_expr.ers");
        Assert.False(r1.Success);
        Assert.Contains(r1.Diagnostics, d => d.Code == "ERA206");

        string badTrait = """
            function check(c: Chara) {
                const ok = c.talents.spellcaster
                const bad = c.talents.unknown_talent_xyz
            }
            """;
        var r2 = _compiler.Compile(badTrait, "bad_trait.ers");
        Assert.False(r2.Success);
        Assert.Contains(r2.Diagnostics, d => d.Code == "ERA207");
    }

    [Fact]
    public void SwitchWithoutWildcard_And_DialogueTemplate_EmitWarnings()
    {
        string code = """
            function greet(c: Chara, x: int): string {
                c.smile(`直接插值 ${x} 会触发翻译警告`)
                return x switch {
                    >= 10 => "大",
                    < 10 => "小"
                }
            }
            """;

        var result = _compiler.Compile(code, "warn.ers");
        Assert.True(result.Success, string.Join("; ", result.Diagnostics));
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA301" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA208" && d.Severity == DiagnosticSeverity.Warning);
    }
}
