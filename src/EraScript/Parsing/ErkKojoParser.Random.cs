using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    internal static (EraExpr? Weight, EraExpr? When, IReadOnlyList<string> Tags) ReadRandomCase(EraKojoCatalog rules,
        string header, SourceSpan span, List<EraDiagnostic> diagnostics)
    {
        string meta = header.TrimEnd(':').Trim();
        if (meta.Length == 0) return (null, null, []);
        bool hasKeys = meta.StartsWith('[') && meta.EndsWith(']');
        var (expr, errors) = EraParser.ParseExpressionSnippet(
            hasKeys ? $"{{ {meta[1..^1]} }}" : meta, span.FilePath, span.Line);
        diagnostics.AddRange(errors);
        if (!hasKeys) return (expr, null, []);
        EraExpr? weight = null, when = null;
        IReadOnlyList<string>? tags = null;
        if (expr is ObjectLiteralExpr obj)
        {
            foreach (var entry in obj.Entries)
            {
                if (entry.Key is not null && rules.TryGetMetaKey(entry.Key, EraKojoMetaTarget.RandomCase, out var key))
                {
                    if (key.CanonicalKey == "weight" && weight is null) { weight = entry.Value; continue; }
                    if (key.CanonicalKey == "when" && when is null) { when = entry.Value; continue; }
                    if (key.CanonicalKey == "tags" && tags is null)
                    {
                        tags = ContentTagSyntax.ReadEventTags(entry.Value, diagnostics);
                        continue;
                    }
                }
                diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, $"未知或重复的随机池参数 {entry.Key}。", span));
            }
        }
        return (weight, when, tags ?? []);
    }

    private sealed record RandomBranch(EraExpr? WeightExpr, EraExpr? WhenExpr, List<EraStmt> Body, SourceSpan Span);

    private static List<EraStmt> ParseRandomBlock(ParserState state, int baseIndent)
    {
        var span = state.LineSpan(state.Current);
        state.Index++;
        int groupId = ++state.RandomGroupCounter;
        var branches = new List<RandomBranch>();
        SkipBlankAndComments(state);
        if (state.Eof || state.Current.Indent <= baseIndent)
        {
            state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "@RANDOM 需要缩进的台词或 @CASE。", span));
            return [];
        }

        int indent = state.Current.Indent;
        bool explicitCases = TryStripCaseLine(state.KojoRules, state.Current.Trimmed, out _);
        while (!state.Eof && state.Current.Indent > baseIndent)
        {
            var line = state.Current;
            var at = state.LineSpan(line);
            bool isCase = TryStripCaseLine(state.KojoRules, line.Trimmed, out var header);
            if (line.Indent != indent || isCase != explicitCases || (!isCase && line.Trimmed.StartsWith('@')))
            {
                state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error,
                    "@RANDOM 内请统一使用单行台词或 @CASE 分支。", at));
                state.Index++;
            }
            else if (isCase)
            {
                state.Index++;
                var (weight, when, tags) = ReadRandomCase(state.KojoRules, header, at, state.Diagnostics);
                if (when != null) state.Conditions.Add(new("@CASE WHEN", when, at));
                if (tags.Count > 0)
                {
                    state.EventTags.UnionWith(tags);
                    var allowed = new EventTagCheckExpr(tags, at);
                    when = when is null ? allowed : new BinaryExpr("&&", allowed, when, at);
                }
                var body = ParseIndentedBody(state, indent);
                if (body.Count == 0)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "随机分支缺少正文。", at));
                branches.Add(new(weight, when, body, at));
            }
            else
            {
                var body = new List<EraStmt>();
                if (TryReadDialogue(line.Trimmed, state.SpeakerBlock.HasValue, out _, out var text) && text.Length == 0)
                    state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, "多行随机分支需要 @CASE。", at));
                ParseDialogue(state, body);
                branches.Add(new(null, null, body, at));
            }
            SkipBlankAndComments(state);
        }
        if (branches.Count == 0) return [];
        return branches.All(b => b.WeightExpr is null && b.WhenExpr is null)
            ? UniformPool(branches, groupId, span)
            : WeightedPool(branches, groupId, span);
    }

    private static CallExpr DrawBelow(EraExpr maximum, SourceSpan span) =>
        new(new MemberExpr(new IdentExpr("Rng", span), "next_int", false, span),
            [new(null, new IntLiteralExpr(0, span), span), new(null, maximum, span)], false, span);

    private static List<EraStmt> UniformPool(List<RandomBranch> branches, int groupId, SourceSpan span)
    {
        string pick = $"__erk_rand_{groupId}";
        var draw = DrawBelow(new IntLiteralExpr(branches.Count, span), span);
        var cases = branches.Select((branch, index) => new SwitchCaseBranch(
            new ConstantPattern(new IntLiteralExpr(index, branch.Span), branch.Span),
            null, branch.Body, branch.Span)).ToArray();
        return
        [
            new VarDeclStmt(true, pick, null, draw, span),
            new SwitchStmt(new IdentExpr(pick, span), false, cases, span)
        ];
    }

    private static EraExpr NextBoundary(EraExpr total, IdentExpr value, SourceSpan at)
    {
        var zero = new IntLiteralExpr(0, at);
        var positive = new BinaryExpr(">", value, zero, at);
        var remainder = new BinaryExpr("%", value, new IntLiteralExpr(1, at), at);
        var integral = new BinaryExpr("==", remainder, zero, at);
        var remaining = new BinaryExpr("-", new IntLiteralExpr(int.MaxValue, at), total, at);
        var fits = new BinaryExpr("<=", value, remaining, at);
        var valid = new BinaryExpr("&&", positive, new BinaryExpr("&&", fits, integral, at), at);
        return new ConditionalExpr(valid, new BinaryExpr("+", total, value, at), total, at);
    }

    // 每项只读取一次条件，命中时才求权重。累积边界也用于分派，防止有副作用的表达式改变抽取结果。
    private static List<EraStmt> WeightedPool(List<RandomBranch> branches, int groupId, SourceSpan span)
    {
        var statements = new List<EraStmt>();
        EraExpr total = new IntLiteralExpr(0, span);
        IdentExpr Boundary(int i) => new($"__erk_end_{groupId}_{i}", branches[i].Span);
        for (int i = 0; i < branches.Count; i++)
        {
            var (weight, when, _, at) = branches[i];
            var zero = new IntLiteralExpr(0, at);
            var amount = weight ?? new IntLiteralExpr(1, at);
            var value = new IdentExpr($"__erk_weight_{groupId}_{i}", at);
            statements.Add(new VarDeclStmt(true, value.Name, new SimpleTypeRef("int", at),
                when is null ? amount : new ConditionalExpr(when, amount, zero, at), at));
            var boundary = Boundary(i);
            statements.Add(new VarDeclStmt(true, boundary.Name, null, NextBoundary(total, value, at), at));
            total = boundary;
        }

        var roll = new IdentExpr($"__erk_roll_{groupId}", span);
        var draw = DrawBelow(total, span);
        EraStmt? dispatch = null;
        for (int i = branches.Count - 1; i >= 0; i--)
        {
            var branch = branches[i];
            dispatch = new IfStmt(new BinaryExpr("<", roll, Boundary(i), branch.Span),
                new BlockStmt(branch.Body, branch.Span), dispatch, branch.Span);
        }
        statements.Add(new IfStmt(new BinaryExpr(">", total, new IntLiteralExpr(0, span), span),
            new BlockStmt([new VarDeclStmt(true, roll.Name, null, draw, span), dispatch!], span), null, span));
        return statements;
    }
}
