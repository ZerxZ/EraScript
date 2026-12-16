using System.Globalization;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    // 仅识别空白分隔、以已注册键开头的行末块，保留普通方括号、节奏标签和静态文本。
    internal static string? SplitDialogueOptions(EraKojoCatalog catalog, ref string text)
    {
        if (!text.EndsWith(']')) return null;
        int start = FindMatchingOpeningBracketFromEnd(text);
        if (start < 0 || (start > 0 && !char.IsWhiteSpace(text[start - 1]))) return null;
        string body = text[(start + 1)..^1];
        int colon = body.IndexOf(':');
        if (colon < 1 || !catalog.TryGetMetaKey(body[..colon].Trim(), EraKojoMetaTarget.Dialogue, out _))
            return null;

        text = text[..start].TrimEnd();
        return body;
    }

    private static ObjectLiteralExpr? ReadDialogueOptions(ParserState state, ref string text, SourceSpan span)
    {
        if (SplitDialogueOptions(state.KojoRules, ref text) is not { } body) return null;
        return ParseDialogueOptions(state, body, text.Length == 0, span);
    }

    private static ObjectLiteralExpr ParseDialogueOptions(ParserState state, string body, bool missingText, SourceSpan span)
    {
        void Error(string message) => state.Diagnostics.Add(new EraDiagnostic("ERA100", DiagnosticSeverity.Error, message, span));
        if (missingText) Error("台词参数前缺少正文。");

        return ParseDialogueFields(state.KojoRules, body, span, Error, state.DialogueIds);
    }

    internal static string? PreviewDisplayName(string? body) =>
        PreviewFields(EraBuiltInKojo.DefaultCatalog, body)("display_name") as string;

    internal static Func<string, object?> PreviewFields(EraKojoCatalog catalog, string? body)
    {
        if (body is null) return _ => null;
        var fields = ParseDialogueFields(catalog, body, SourceSpan.Empty, _ => { });
        return name => fields.Entries.FirstOrDefault(e => e.Key == name)?.Value switch
        {
            StringLiteralExpr s => s.Value,
            BoolLiteralExpr b => b.Value,
            FloatLiteralExpr f => f.Value,
            _ => null
        };
    }

    private static ObjectLiteralExpr ParseDialogueFields(EraKojoCatalog catalog, string body, SourceSpan span,
        Action<string> error, ISet<string>? ids = null)
    {
        var fields = new List<ObjectEntry>();
        foreach (string part in SplitDialogueFields(body))
        {
            int colon = part.IndexOf(':');
            if (colon < 1 || !catalog.TryGetMetaKey(part[..colon].Trim(), EraKojoMetaTarget.Dialogue, out var key))
            {
                error($"无法识别台词参数 '{part.Trim()}'。");
                continue;
            }

            if (fields.Any(f => f.Key == key.CanonicalKey))
            {
                error($"重复的台词参数 '{key.Name}'。");
                continue;
            }

            var value = ReadLiteral(key.DialogueValue, part[(colon + 1)..].Trim(), span);
            if (value is null)
            {
                error($"台词参数 '{key.Name}' 的值无效，需要 {key.DialogueValue} 字面量。");
                continue;
            }

            if (key.CanonicalKey == "id" && value is StringLiteralExpr id && ids?.Add(id.Value) is false)
                error($"本文件中已存在台词 ID '{id.Value}'。");
            fields.Add(new ObjectEntry(false, key.CanonicalKey, value, span));
        }
        return new ObjectLiteralExpr(fields, span);
    }

    private static IEnumerable<string> SplitDialogueFields(string body)
    {
        int start = 0;
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] == '"')
            {
                i = FindClosingQuote(body, i);
                if (i < 0) break;
            }
            else if (body[i] == ',')
            {
                yield return body[start..i];
                start = i + 1;
            }
        }
        yield return body[start..];
    }

    private static EraExpr? ReadLiteral(EraKojoLiteralKind kind, string raw, SourceSpan span)
    {
        if (raw.Length == 0) return null;
        switch (kind)
        {
            case EraKojoLiteralKind.Boolean:
                return raw is "true" or "false" ? new BoolLiteralExpr(raw == "true", span) : null;
            case EraKojoLiteralKind.PositiveNumber:
                return double.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double n)
                    && double.IsFinite(n) && n > 0 ? new FloatLiteralExpr(n, span) : null;
            default:
                if (raw.StartsWith('"') ? FindClosingQuote(raw, 0) != raw.Length - 1 : raw.Contains('"') || raw.Any(char.IsWhiteSpace))
                    return null;
                string value = UnquoteIfWrapped(raw);
                if (string.IsNullOrWhiteSpace(value)) return null;
                if (kind == EraKojoLiteralKind.Identifier && !value.All(c => IsIdentChar(c) || c is '-' or '.'))
                    return null;
                return new StringLiteralExpr(value, span);
        }
    }
}
