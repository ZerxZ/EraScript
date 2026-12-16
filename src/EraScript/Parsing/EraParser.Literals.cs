using System.Globalization;
using EraScript.Ast;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    private static Parser<EraToken, EraExpr> BuildScalarLiteral() =>
        OneOf(
            Tok(EraTokenKind.IntLiteral).Select(t => (EraExpr)new IntLiteralExpr(ParseInt(t.Text), t.Span)),
            Tok(EraTokenKind.FloatLiteral).Select(t => (EraExpr)new FloatLiteralExpr(double.Parse(t.Text, CultureInfo.InvariantCulture), t.Span)),
            Tok(EraTokenKind.StringLiteral).Select(t => (EraExpr)new StringLiteralExpr(t.Text, t.Span)),
            Tok(EraTokenKind.True).Select(t => (EraExpr)new BoolLiteralExpr(true, t.Span)),
            Tok(EraTokenKind.False).Select(t => (EraExpr)new BoolLiteralExpr(false, t.Span)),
            Tok(EraTokenKind.Null).Select(t => (EraExpr)new NullLiteralExpr(t.Span)));

    // 显式键值对在 with 中用冒号分隔，表字面量还接受 Lua 赋值和 ["key"] 形式。
    private static Parser<EraToken, ObjectEntry> BuildObjectEntry(bool allowLuaKeys)
    {
        var spread = Tok(EraTokenKind.Spread).Then(ExprParser,
            (sp, value) => new ObjectEntry(true, null, value, sp.Span.Merge(value.Span)));
        var shorthand = ExprIdent.Select(key =>
            new ObjectEntry(false, key.Text, new IdentExpr(key.Text, key.Span), key.Span) { KeySpan = key.Span });
        var separator = allowLuaKeys
            ? OneOf(Tok(EraTokenKind.Colon), Tok(EraTokenKind.Assign))
            : Tok(EraTokenKind.Colon);
        var pair = Try(OneOf(IdentOrKeywordAsName, Tok(EraTokenKind.StringLiteral))
            .Before(separator).Then(ExprParser, KeyValue));
        if (!allowLuaKeys) return OneOf(spread, pair, shorthand);

        var indexed = Try(Tok(EraTokenKind.StringLiteral)
            .Between(Tok(EraTokenKind.LBracket), Tok(EraTokenKind.RBracket))
            .Before(Tok(EraTokenKind.Assign)).Then(ExprParser, KeyValue));
        return OneOf(spread, indexed, pair, shorthand);

        static ObjectEntry KeyValue(EraToken key, EraExpr value) =>
            new(false, key.Text, value, key.Span.Merge(value.Span)) { KeySpan = key.Span };
    }

    private static Parser<EraToken, EraExpr> BuildTableLiteral()
    {
        var luaArrayTable = Try(Map(
            (open, elems, close) => (EraExpr)new ArrayLiteralExpr(elems.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBrace),
            ExprParser.Select(e => new ArrayElement(false, e))
                .SeparatedAtLeastOnce(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon)))
                .Before(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon)).Optional()),
            Tok(EraTokenKind.RBrace)));

        return OneOf(
            Try(Map(
                (open, entries, close) => (EraExpr)new ObjectLiteralExpr(entries.ToArray(), open.Span.Merge(close.Span)),
                Tok(EraTokenKind.LBrace),
                BuildObjectEntry(allowLuaKeys: true).SeparatedAndOptionallyTerminated(OneOf(Tok(EraTokenKind.Comma), Tok(EraTokenKind.Semicolon))),
                Tok(EraTokenKind.RBrace))),
            luaArrayTable);
    }

    private static Parser<EraToken, EraExpr> BuildArrayLiteral()
    {
        // 数组字面量 & 列表推导 [expr for x of xs if cond]
        var listComp = Try(Map(
            (open, proj, _, varTok, _, iter, cond, close) => (EraExpr)new ListCompExpr(
                proj,
                varTok.Text,
                iter,
                cond.GetValueOrDefault(),
                open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBracket),
            ExprParser,
            Tok(EraTokenKind.For),
            ExprIdent,
            Tok(EraTokenKind.Of),
            ExprParser,
            Tok(EraTokenKind.If).Then(ExprParser).Optional(),
            Tok(EraTokenKind.RBracket)));

        var arrayElement = OneOf(
            Tok(EraTokenKind.Spread).Then(ExprParser, (_, e) => new ArrayElement(true, e)),
            ExprParser.Select(e => new ArrayElement(false, e)));

        var arrayLiteral = Map(
            (open, elems, close) => (EraExpr)new ArrayLiteralExpr(elems.ToArray(), open.Span.Merge(close.Span)),
            Tok(EraTokenKind.LBracket),
            arrayElement.SeparatedAndOptionallyTerminated(Tok(EraTokenKind.Comma)),
            Tok(EraTokenKind.RBracket));

        return OneOf(listComp, arrayLiteral);
    }

    private static long ParseInt(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(text[2..], 16)
            : long.Parse(text, CultureInfo.InvariantCulture);

    private static EraExpr ParseTemplateString(EraToken token)
    {
        var parts = new List<TemplatePart>();
        string raw = token.Text;
        int pos = 0;

        while (pos < raw.Length)
        {
            int idx = raw.IndexOf("${", pos, StringComparison.Ordinal);
            if (idx < 0)
            {
                if (pos < raw.Length) parts.Add(new TemplatePart(false, raw[pos..], null));
                break;
            }

            if (idx > pos)
            {
                parts.Add(new TemplatePart(false, raw[pos..idx], null));
            }

            int depth = 1;
            int cursor = idx + 2;
            while (cursor < raw.Length && depth > 0)
            {
                if (raw[cursor] == '{') depth++;
                else if (raw[cursor] == '}') depth--;
                cursor++;
            }

            string exprSrc = raw[(idx + 2)..(cursor - 1)];
            var (exprTokens, _) = EraLexer.Tokenize(exprSrc, token.Span.FilePath);
            var parsed = ExprParser.Before(End).Parse(exprTokens);
            parts.Add(new TemplatePart(true, exprSrc, parsed.Success ? parsed.Value : new StringLiteralExpr($"${{{exprSrc}}}", token.Span)));
            pos = cursor;
        }

        return new TemplateStringExpr(parts, token.Span);
    }
}
