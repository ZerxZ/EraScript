using System.Collections.Frozen;
using System.Text;
using EraScript.Diagnostics;

namespace EraScript.Lexing;

/// <summary>
/// 基于 <see cref="ReadOnlySpan{T}"/> 的 EraScript 词法分析器，
/// 一次性吞掉空白与注释并生成带精确行列范围的 <see cref="EraToken"/> 序列。
/// </summary>
public static class EraLexer
{
    private static readonly FrozenDictionary<string, EraTokenKind> Keywords =
        new Dictionary<string, EraTokenKind>(StringComparer.Ordinal)
        {
            ["let"] = EraTokenKind.Let,
            ["const"] = EraTokenKind.Const,
            ["function"] = EraTokenKind.Function,
            ["return"] = EraTokenKind.Return,
            ["if"] = EraTokenKind.If,
            ["else"] = EraTokenKind.Else,
            ["while"] = EraTokenKind.While,
            ["for"] = EraTokenKind.For,
            ["of"] = EraTokenKind.Of,
            ["in"] = EraTokenKind.In,
            ["not"] = EraTokenKind.Not,
            ["is"] = EraTokenKind.Is,
            ["switch"] = EraTokenKind.Switch,
            ["case"] = EraTokenKind.Case,
            ["when"] = EraTokenKind.When,
            ["with"] = EraTokenKind.With,
            ["enum"] = EraTokenKind.Enum,
            ["record"] = EraTokenKind.Record,
            ["class"] = EraTokenKind.Class,
            ["interface"] = EraTokenKind.Interface,
            ["new"] = EraTokenKind.New,
            ["this"] = EraTokenKind.This,
            ["public"] = EraTokenKind.Public,
            ["private"] = EraTokenKind.Private,
            ["readonly"] = EraTokenKind.ReadOnly,
            ["static"] = EraTokenKind.Static,
            ["get"] = EraTokenKind.Get,
            ["set"] = EraTokenKind.Set,
            ["constructor"] = EraTokenKind.Constructor,
            ["import"] = EraTokenKind.Import,
            ["export"] = EraTokenKind.Export,
            ["from"] = EraTokenKind.From,
            ["include"] = EraTokenKind.Include,
            ["defaults"] = EraTokenKind.Defaults,
            ["true"] = EraTokenKind.True,
            ["false"] = EraTokenKind.False,
            ["null"] = EraTokenKind.Null,
            ["break"] = EraTokenKind.Break,
            ["continue"] = EraTokenKind.Continue,
            ["defer"] = EraTokenKind.Defer,
            ["using"] = EraTokenKind.Using,
            ["chara"] = EraTokenKind.Chara,
            ["trait"] = EraTokenKind.Trait,
            ["base_stat"] = EraTokenKind.BaseStat,
            ["flag"] = EraTokenKind.Flag,
            ["item"] = EraTokenKind.Item,
            ["card_pack"] = EraTokenKind.CardPack,
            ["location"] = EraTokenKind.Location,
            ["duel_ruleset"] = EraTokenKind.DuelRuleset,
            ["command"] = EraTokenKind.Command,
            ["game"] = EraTokenKind.Game,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static (IReadOnlyList<EraToken> Tokens, IReadOnlyList<EraDiagnostic> Diagnostics) Tokenize(
        string source,
        string filePath = "<memory>")
    {
        var tokens = new List<EraToken>(Math.Max(16, source.Length / 4));
        var diagnostics = new List<EraDiagnostic>();
        ReadOnlySpan<char> span = source.AsSpan();

        int i = 0;
        int line = 1;
        int col = 1;

        while (i < span.Length)
        {
            char c = span[i];

            // 空白处理
            if (char.IsWhiteSpace(c))
            {
                if (c == '\n')
                {
                    line++;
                    col = 1;
                }
                else
                {
                    col++;
                }

                i++;
                continue;
            }

            // 单行注释 //
            if (c == '/' && i + 1 < span.Length && span[i + 1] == '/')
            {
                i += 2;
                col += 2;
                while (i < span.Length && span[i] != '\n')
                {
                    i++;
                    col++;
                }

                continue;
            }

            // 多行注释 /* ... */
            if (c == '/' && i + 1 < span.Length && span[i + 1] == '*')
            {
                int startLine = line;
                int startCol = col;
                i += 2;
                col += 2;
                bool closed = false;
                while (i + 1 < span.Length)
                {
                    if (span[i] == '*' && span[i + 1] == '/')
                    {
                        i += 2;
                        col += 2;
                        closed = true;
                        break;
                    }

                    if (span[i] == '\n')
                    {
                        line++;
                        col = 1;
                    }
                    else
                    {
                        col++;
                    }

                    i++;
                }

                if (!closed)
                {
                    diagnostics.Add(new EraDiagnostic(
                        "ERA001",
                        DiagnosticSeverity.Error,
                        "未闭合的多行注释 /* ... */。",
                        new SourceSpan(filePath, startLine, startCol, 2)));
                    break;
                }

                continue;
            }

            // 双引号字符串
            if (c == '"')
            {
                ReadString(span, ref i, ref line, ref col, filePath, tokens, diagnostics);
                continue;
            }

            // 反引号模板字符串
            if (c == '`')
            {
                ReadTemplateString(span, ref i, ref line, ref col, filePath, tokens, diagnostics);
                continue;
            }

            // 数字（含下划线分隔与十六进制 0x）
            if (char.IsAsciiDigit(c))
            {
                ReadNumber(span, ref i, ref col, line, filePath, tokens);
                continue;
            }

            // 标识符与关键字（支持 UTF-8 字母与下划线）
            if (c == '_' || char.IsLetter(c))
            {
                int start = i;
                int startCol = col;
                while (i < span.Length && (span[i] == '_' || char.IsLetterOrDigit(span[i])))
                {
                    i++;
                    col++;
                }

                string ident = source.Substring(start, i - start);
                var kind = Keywords.GetValueOrDefault(ident, EraTokenKind.Identifier);
                tokens.Add(new EraToken(kind, ident, new SourceSpan(filePath, line, startCol, ident.Length)));
                continue;
            }

            // 编译期指令（借鉴 Jai）：#assert / #run
            if (c == '#')
            {
                int startCol = col;
                i++;
                col++;
                int nameStart = i;
                while (i < span.Length && (span[i] == '_' || char.IsLetterOrDigit(span[i])))
                {
                    i++;
                    col++;
                }

                string dirName = source.Substring(nameStart, i - nameStart);
                EraTokenKind? dirKind = dirName switch
                {
                    "assert" => EraTokenKind.HashAssert,
                    "run" => EraTokenKind.HashRun,
                    "complete" => EraTokenKind.HashComplete,
                    "through" => EraTokenKind.HashThrough,
                    _ => null,
                };

                if (dirKind is { } dk)
                {
                    tokens.Add(new EraToken(dk, "#" + dirName, new SourceSpan(filePath, line, startCol, dirName.Length + 1)));
                }
                else
                {
                    diagnostics.Add(new EraDiagnostic(
                        "ERA005",
                        DiagnosticSeverity.Error,
                        $"未知的编译期指令 '#{dirName}'（支持 #assert / #run / #complete / #through）。",
                        new SourceSpan(filePath, line, startCol, dirName.Length + 1)));
                }

                continue;
            }

            // 三字符运算符
            if (i + 2 < span.Length)
            {
                if (c == '?' && span[i + 1] == '?' && span[i + 2] == '=')
                {
                    tokens.Add(new EraToken(EraTokenKind.CoalesceAssign, "??=", new SourceSpan(filePath, line, col, 3)));
                    i += 3;
                    col += 3;
                    continue;
                }

                if (c == '.' && span[i + 1] == '.' && span[i + 2] == '.')
                {
                    tokens.Add(new EraToken(EraTokenKind.Spread, "...", new SourceSpan(filePath, line, col, 3)));
                    i += 3;
                    col += 3;
                    continue;
                }

                if (c == '.' && span[i + 1] == '.' && span[i + 2] == '=')
                {
                    tokens.Add(new EraToken(EraTokenKind.RangeInclusive, "..=", new SourceSpan(filePath, line, col, 3)));
                    i += 3;
                    col += 3;
                    continue;
                }
            }

            // 双字符运算符
            if (i + 1 < span.Length)
            {
                char n = span[i + 1];
                EraTokenKind? twoChar = (c, n) switch
                {
                    ('=', '>') => EraTokenKind.Arrow,
                    ('|', '>') => EraTokenKind.Pipe,
                    ('?', '.') => EraTokenKind.QuestionDot,
                    ('?', '?') => EraTokenKind.Coalesce,
                    ('.', '.') => EraTokenKind.Range,
                    ('+', '=') => EraTokenKind.PlusAssign,
                    ('-', '=') => EraTokenKind.MinusAssign,
                    ('*', '=') => EraTokenKind.StarAssign,
                    ('/', '=') => EraTokenKind.SlashAssign,
                    ('=', '=') => EraTokenKind.Equal,
                    ('!', '=') => EraTokenKind.NotEqual,
                    ('<', '=') => EraTokenKind.LessEqual,
                    ('>', '=') => EraTokenKind.GreaterEqual,
                    ('&', '&') => EraTokenKind.And,
                    ('|', '|') => EraTokenKind.Or,
                    _ => null,
                };

                if (twoChar is { } matched)
                {
                    tokens.Add(new EraToken(matched, source.Substring(i, 2), new SourceSpan(filePath, line, col, 2)));
                    i += 2;
                    col += 2;
                    continue;
                }
            }

            // 单字符运算符与分隔符
            EraTokenKind? single = c switch
            {
                '+' => EraTokenKind.Plus,
                '-' => EraTokenKind.Minus,
                '*' => EraTokenKind.Star,
                '/' => EraTokenKind.Slash,
                '%' => EraTokenKind.Percent,
                '!' => EraTokenKind.Bang,
                '^' => EraTokenKind.Caret,
                '=' => EraTokenKind.Assign,
                '<' => EraTokenKind.Less,
                '>' => EraTokenKind.Greater,
                '?' => EraTokenKind.Question,
                ':' => EraTokenKind.Colon,
                '|' => EraTokenKind.Bar,
                '(' => EraTokenKind.LParen,
                ')' => EraTokenKind.RParen,
                '{' => EraTokenKind.LBrace,
                '}' => EraTokenKind.RBrace,
                '[' => EraTokenKind.LBracket,
                ']' => EraTokenKind.RBracket,
                ',' => EraTokenKind.Comma,
                '.' => EraTokenKind.Dot,
                ';' => EraTokenKind.Semicolon,
                _ => null,
            };

            if (single is { } singleKind)
            {
                tokens.Add(new EraToken(singleKind, c.ToString(), new SourceSpan(filePath, line, col, 1)));
                i++;
                col++;
                continue;
            }

            diagnostics.Add(new EraDiagnostic(
                "ERA002",
                DiagnosticSeverity.Error,
                $"无法识别的字符 '{c}'。",
                new SourceSpan(filePath, line, col, 1)));
            i++;
            col++;
        }

        return (tokens, diagnostics);
    }

    private static void ReadString(
        ReadOnlySpan<char> span,
        ref int i,
        ref int line,
        ref int col,
        string filePath,
        List<EraToken> tokens,
        List<EraDiagnostic> diagnostics)
    {
        int startLine = line;
        int startCol = col;
        var sb = new StringBuilder();
        i++; // 跳过起始 "
        col++;

        while (i < span.Length)
        {
            char c = span[i];
            if (c == '"')
            {
                i++;
                col++;
                tokens.Add(new EraToken(
                    EraTokenKind.StringLiteral,
                    sb.ToString(),
                    new SourceSpan(filePath, startLine, startCol, Math.Max(2, col - startCol))));
                return;
            }

            if (c == '\\' && i + 1 < span.Length)
            {
                char next = span[i + 1];
                sb.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '"' => '"',
                    '\\' => '\\',
                    _ => next,
                });
                i += 2;
                col += 2;
                continue;
            }

            if (c == '\n')
            {
                diagnostics.Add(new EraDiagnostic(
                    "ERA003",
                    DiagnosticSeverity.Error,
                    "字符串字面量未闭合。",
                    new SourceSpan(filePath, startLine, startCol, 1)));
                return;
            }

            sb.Append(c);
            i++;
            col++;
        }

        diagnostics.Add(new EraDiagnostic(
            "ERA003",
            DiagnosticSeverity.Error,
            "字符串字面量在文件末尾未闭合。",
            new SourceSpan(filePath, startLine, startCol, 1)));
    }

    private static void ReadTemplateString(
        ReadOnlySpan<char> span,
        ref int i,
        ref int line,
        ref int col,
        string filePath,
        List<EraToken> tokens,
        List<EraDiagnostic> diagnostics)
    {
        int startLine = line;
        int startCol = col;
        var sb = new StringBuilder();
        i++; // 跳过起始 `
        col++;

        while (i < span.Length)
        {
            char c = span[i];
            if (c == '`')
            {
                i++;
                col++;
                tokens.Add(new EraToken(
                    EraTokenKind.TemplateString,
                    sb.ToString(),
                    new SourceSpan(filePath, startLine, startCol, Math.Max(2, sb.Length + 2))));
                return;
            }

            if (c == '\\' && i + 1 < span.Length)
            {
                char next = span[i + 1];
                sb.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '`' => '`',
                    '\\' => '\\',
                    '$' => '$',
                    _ => next,
                });
                i += 2;
                col += 2;
                continue;
            }

            if (c == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }

            sb.Append(c);
            i++;
        }

        diagnostics.Add(new EraDiagnostic(
            "ERA004",
            DiagnosticSeverity.Error,
            "模板字符串 `...` 未闭合。",
            new SourceSpan(filePath, startLine, startCol, 1)));
    }

    private static void ReadNumber(
        ReadOnlySpan<char> span,
        ref int i,
        ref int col,
        int line,
        string filePath,
        List<EraToken> tokens)
    {
        int startCol = col;
        var sb = new StringBuilder();
        bool isFloat = false;

        // 十六进制 0x...
        if (span[i] == '0' && i + 1 < span.Length && (span[i + 1] == 'x' || span[i + 1] == 'X'))
        {
            sb.Append("0x");
            i += 2;
            col += 2;
            while (i < span.Length && (Uri.IsHexDigit(span[i]) || span[i] == '_'))
            {
                if (span[i] != '_') sb.Append(span[i]);
                i++;
                col++;
            }

            tokens.Add(new EraToken(EraTokenKind.IntLiteral, sb.ToString(), new SourceSpan(filePath, line, startCol, col - startCol)));
            return;
        }

        while (i < span.Length)
        {
            char c = span[i];
            if (char.IsAsciiDigit(c))
            {
                sb.Append(c);
                i++;
                col++;
            }
            else if (c == '_')
            {
                i++;
                col++;
            }
            else if (c == '.' && !isFloat && i + 1 < span.Length && char.IsAsciiDigit(span[i + 1]))
            {
                isFloat = true;
                sb.Append('.');
                i++;
                col++;
            }
            else
            {
                break;
            }
        }

        tokens.Add(new EraToken(
            isFloat ? EraTokenKind.FloatLiteral : EraTokenKind.IntLiteral,
            sb.ToString(),
            new SourceSpan(filePath, line, startCol, col - startCol)));
    }
}
