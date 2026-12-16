using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Semantics;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

/// <summary>
/// 基于 <c>Pidgin</c>（Parser Combinators）的 EraScript 语法解析器。
/// 消费 <see cref="EraLexer"/> 产出的 <see cref="EraToken"/> 序列，构建不可变强类型 AST。
/// </summary>
public static partial class EraParser
{
    private static Parser<EraToken, EraToken> Tok(EraTokenKind kind) =>
        Token(t => t.Kind == kind).Labelled(kind.ToString());

    /// <summary>
    /// 表达式与参数/变量位允许的标识符（所有 .erc 领域名如 item/chara/flag/location/game/talent/include/defaults 均已为普通 Identifier，零关键字冲突）。
    /// </summary>
    private static Parser<EraToken, EraToken> ExprIdent =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial)
            .Labelled("identifier");

    private static Parser<EraToken, EraToken> IdentOrKeywordAsName =>
        Token(t => t.Kind is EraTokenKind.Identifier
            or EraTokenKind.Get or EraTokenKind.Set or EraTokenKind.Partial
            or EraTokenKind.From or EraTokenKind.Of
            or EraTokenKind.When or EraTokenKind.With)
            .Labelled("identifier");

    private static readonly Parser<EraToken, Unit> OptionalSemi =
        Tok(EraTokenKind.Semicolon).Optional().IgnoreResult();

    // 这些组合子只在类型初始化时构建一次，片段解析、整文件解析和错误恢复共享同一套规则。
    private static readonly Parser<EraToken, EraTypeRef> TypeRefParser = BuildTypeRefParser();
    private static readonly Parser<EraToken, EraExpr> ExprParser;
    private static readonly Parser<EraToken, EraStmt> StmtParser;
    private static readonly Parser<EraToken, BlockStmt> BlockParser;
    private static readonly Parser<EraToken, BlockStmt> LuaBlockParser;
    private static readonly Parser<EraToken, BlockStmt> FunctionBody;
    private static readonly Parser<EraToken, IReadOnlyList<EraParam>> ParameterItems;
    private static readonly Parser<EraToken, IReadOnlyList<EraParam>> ParameterList;
    private static readonly Parser<EraToken, IReadOnlyList<EraTypeParam>> TypeParameterList;
    private static readonly Parser<EraToken, IReadOnlyList<EraCallArg>> ArgumentList;
    private static readonly Parser<EraToken, IReadOnlyList<EraAttribute>> AttributesParser;
    private static readonly Parser<EraToken, IReadOnlyList<EraDecl>> FileDeclsParser;
    private static readonly Parser<EraToken, (EraDecl Decl, int EndOffset)> SingleTopLevelDeclParser;
    private static readonly Parser<EraToken, (EraStmt Stmt, int EndOffset)> SingleStmtWithOffsetParser;
    private static readonly Parser<EraToken, RecoveryHeader> FunctionHeaderBeforeBraceParser;

    static EraParser()
    {
        // 表达式可以包含函数体，语句又可以包含表达式。只在实际读取 token 时展开递归。
        Parser<EraToken, EraExpr>? expression = null;
        Parser<EraToken, EraStmt>? statement = null;
        ExprParser = Rec(() => expression!);
        StmtParser = Rec(() => statement!);

        BlockParser = BuildBlock();
        LuaBlockParser = BuildLuaBlock();
        FunctionBody = OneOf(BlockParser, LuaBlockParser);
        ParameterItems = BuildParameterItems(allowAccessModifier: false);
        ParameterList = Parenthesized(ParameterItems);
        TypeParameterList = BuildTypeParameters();
        ArgumentList = BuildArguments();
        AttributesParser = BuildAttributes();

        var literal = BuildScalarLiteral();
        var pattern = BuildPattern(literal);
        var guard = BuildSwitchGuard();
        var arm = BuildSwitchArm(pattern, guard);
        var typeArguments = BuildTypeArguments(TypeRefParser);
        var primary = BuildPrimary(literal, typeArguments, BuildMatchExpression(arm));
        expression = BuildOperators(BuildPostfix(primary, typeArguments, arm));

        var variable = BuildVariableDeclaration();
        statement = BuildStatements(variable, BuildSwitchStatement(pattern, guard));
        var signature = BuildFunctionSignature();
        var declaration = BuildTopLevel(signature, variable);
        FileDeclsParser = declaration.Many().Before(End).Select(xs => (IReadOnlyList<EraDecl>)xs.ToArray());
        SingleTopLevelDeclParser = declaration.Then(CurrentOffset, (decl, offset) => (decl, offset));
        SingleStmtWithOffsetParser = statement.Then(CurrentOffset, (stmt, offset) => (stmt, offset));
        FunctionHeaderBeforeBraceParser = BuildRecoveryHeader(signature);
    }

    private static Parser<EraToken, T> Parenthesized<T>(Parser<EraToken, T> inner) =>
        inner.Between(Tok(EraTokenKind.LParen), Tok(EraTokenKind.RParen));

    public static (EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> Diagnostics) Parse(
        string source,
        string filePath = "<memory>",
        HostTypeCatalog? catalog = null)
    {
        var fileKind = EraFileKindExtensions.FromFilePath(filePath);
        if (fileKind == EraFileKind.Kojo)
        {
            return ErkKojoParser.Parse(source, filePath, catalog);
        }

        return ParseEraCode(
            source,
            filePath,
            fileKind,
            customConfigKinds: catalog?.CustomConfigKinds,
            customConfigKindAliases: catalog?.CustomConfigKindAliases,
            configDesugarCatalog: catalog?.ConfigDesugarCatalog);
    }

    internal static (EraScriptFile? Ast, IReadOnlyList<EraDiagnostic> Diagnostics) ParseEraCode(
        string source,
        string filePath,
        EraFileKind fileKind,
        int startLine = 1,
        IReadOnlySet<string>? customConfigKinds = null,
        IReadOnlyDictionary<string, string>? customConfigKindAliases = null,
        Config.EraConfigDesugarCatalog? configDesugarCatalog = null,
        Func<IReadOnlyList<EraDecl>, IReadOnlySet<string>?>? resolveConfigKinds = null)
    {
        var (tokens, lexDiags) = EraLexer.Tokenize(source, filePath, startLine, customConfigKindAliases);
        if (lexDiags.Count > 0)
        {
            return (null, lexDiags);
        }

        var diagnostics = new List<EraDiagnostic>();
        var fileTags = fileKind == EraFileKind.Script
            ? ReadScriptFileTags(ref tokens, diagnostics) : [];

        var result = FileDeclsParser.Parse(tokens);
        IReadOnlyList<EraDecl> declarations;
        if (result.Success) declarations = result.Value;
        else
        {
            var (recovered, errors) = ParseDeclsWithRecovery(tokens as EraToken[] ?? tokens.ToArray(),
                filePath, startLine, result.Error!);
            diagnostics.AddRange(errors);
            if (recovered.Count == 0) return (null, diagnostics);
            declarations = recovered;
        }

        if (fileKind == EraFileKind.Config)
        {
            fileTags = ReadConfigFileTags(ref declarations, diagnostics);
            declarations = ErcXmakeDesugarer.Desugar(declarations, configDesugarCatalog,
                resolveConfigKinds?.Invoke(declarations) ?? customConfigKinds, customConfigKindAliases, diagnostics);
        }
        var file = new EraScriptFile(filePath, declarations, fileKind) { FileTags = fileTags };
        return (ContentTagSyntax.BindFile(file, diagnostics), diagnostics);
    }
}
