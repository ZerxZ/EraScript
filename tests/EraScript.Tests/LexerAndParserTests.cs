using EraScript.Ast;
using EraScript.Lexing;
using EraScript.Parsing;
using Xunit;

namespace EraScript.Tests;

public sealed class LexerAndParserTests
{
    [Fact]
    public void Lexer_HandlesNumericSeparators_Hex_Comments_And_ModernOperators()
    {
        string code = """
            // 单行注释
            /* 多行
               注释 */
            const hp = 8_000
            const mask = 0x1A_FF
            const ok = a?.b ?? c |> f
            """;

        var (tokens, diags) = EraLexer.Tokenize(code, "test.ers");
        Assert.Empty(diags);
        Assert.Contains(tokens, t => t.Kind == EraTokenKind.IntLiteral && t.Text == "8000");
        Assert.Contains(tokens, t => t.Kind == EraTokenKind.IntLiteral && t.Text == "0x1AFF");
        Assert.Contains(tokens, t => t.Kind == EraTokenKind.QuestionDot);
        Assert.Contains(tokens, t => t.Kind == EraTokenKind.Coalesce);
        Assert.Contains(tokens, t => t.Kind == EraTokenKind.Pipe);
    }

    [Fact]
    public void Parser_ParsesCSharpAttributes_And_FunctionKeyword()
    {
        string code = """
            [Talk(priority: 250, once: true)]
            [Duel("summon")]
            export function on_greet(c: Chara, bonus: int = 10): bool {
                return bonus > 0
            }
            """;

        var (ast, diags) = EraParser.Parse(code, "hooks.ers");
        Assert.NotNull(ast);
        Assert.Empty(diags);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(ast!.Declarations));

        Assert.True(fn.IsExport);
        Assert.Equal("on_greet", fn.Name);
        Assert.Equal(2, fn.Attributes.Count);
        Assert.Equal("Talk", fn.Attributes[0].Name);
        Assert.Equal(2, fn.Attributes[0].Arguments.Count);
        Assert.Equal("priority", fn.Attributes[0].Arguments[0].Name);
        Assert.Equal("Duel", fn.Attributes[1].Name);

        Assert.Equal(2, fn.Parameters.Count);
        Assert.Equal("c", fn.Parameters[0].Name);
        Assert.Equal("Chara", Assert.IsType<SimpleTypeRef>(fn.Parameters[0].Type).Name);
        Assert.Equal("bonus", fn.Parameters[1].Name);
        Assert.Equal("int", Assert.IsType<SimpleTypeRef>(fn.Parameters[1].Type).Name);
        Assert.NotNull(fn.Parameters[1].DefaultValue);
    }

    [Fact]
    public void Parser_ParsesInterface_Record_And_PrimaryConstructorClass()
    {
        string code = """
            interface ISession {
                can_finish(): bool
                get_turns(): int
            }

            export record DuelReward(dp: int, rank: string = "A")

            export class DuelSession(
                public readonly opponent: Chara,
                public turns: int = 0
            ) : ISession {
                private combo = 0
                public static max_turns = 50

                public get is_over: bool => this.turns >= DuelSession.max_turns

                public can_finish(): bool {
                    return this.turns >= 3
                }

                public get_turns(): int {
                    return this.turns
                }
            }
            """;

        var (ast, diags) = EraParser.Parse(code, "oop.ers");
        Assert.NotNull(ast);
        Assert.Empty(diags);
        Assert.Equal(3, ast!.Declarations.Count);

        var iface = Assert.IsType<InterfaceDecl>(ast.Declarations[0]);
        Assert.Equal("ISession", iface.Name);
        Assert.Equal(2, iface.Methods.Count);

        var rec = Assert.IsType<RecordDecl>(ast.Declarations[1]);
        Assert.Equal("DuelReward", rec.Name);
        Assert.Equal(2, rec.Fields.Count);

        var cls = Assert.IsType<ClassDecl>(ast.Declarations[2]);
        Assert.Equal("DuelSession", cls.Name);
        Assert.Equal(2, cls.PrimaryCtorParams.Count);
        Assert.Single(cls.ImplementedInterfaces, "ISession");
        Assert.Equal(5, cls.Members.Count);
    }

    [Fact]
    public void Parser_ParsesChainedComparison_And_NotIn_And_SwitchExpr()
    {
        string code = """
            const mid = 50 <= favor < 200
            const blocked = place not in ["duel_arena", "cafe"]
            const title = favor switch {
                >= 500 when love => "挚爱",
                >= 200 => "亲密",
                _ => "普通"
            }
            """;

        var (ast, diags) = EraParser.Parse(code, "exprs.ers");
        Assert.NotNull(ast);
        Assert.Empty(diags);
        Assert.Equal(3, ast!.Declarations.Count);

        var decl0 = Assert.IsType<TopLevelStmtDecl>(ast.Declarations[0]);
        var var0 = Assert.IsType<VarDeclStmt>(decl0.Statement);
        var chained = Assert.IsType<ChainedComparisonExpr>(var0.Initializer);
        Assert.Equal(3, chained.Operands.Count);
        Assert.Equal(["<=", "<"], chained.Operators);

        var decl1 = Assert.IsType<TopLevelStmtDecl>(ast.Declarations[1]);
        var var1 = Assert.IsType<VarDeclStmt>(decl1.Statement);
        var inExpr = Assert.IsType<InExpr>(var1.Initializer);
        Assert.True(inExpr.Negated);

        var decl2 = Assert.IsType<TopLevelStmtDecl>(ast.Declarations[2]);
        var var2 = Assert.IsType<VarDeclStmt>(decl2.Statement);
        var sw = Assert.IsType<SwitchExpr>(var2.Initializer);
        Assert.Equal(3, sw.Arms.Count);
    }
}
