using System.Collections.Frozen;
using System.Text;
using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Lexing;

/// <summary>
/// 基于 <see cref="ReadOnlySpan{T}"/> 的 EraScript 词法分析器，
/// 一次性吞掉空白与注释（支持 <c>//</c>/<c>/* */</c> 与 Lua <c>--</c>/<c>--[[ ]]</c>）并生成带精确行列范围的 <see cref="EraToken"/> 序列；
/// 在 <c>.erc</c> 配置文件中支持通用 Era 领域配置块的中文/日语关键字并在词法阶段统一归一化为英文主规范键；
/// 语法分隔符统一要求半角 ASCII 标点，误写全角标点直接报词法错误 <c>ERA002</c>。
/// </summary>
public static class EraLexer
{
    private static readonly FrozenDictionary<string, EraTokenKind> Keywords =
        new Dictionary<string, EraTokenKind>(StringComparer.Ordinal)
        {
            ["let"] = EraTokenKind.Let,
            ["const"] = EraTokenKind.Const,
            ["local"] = EraTokenKind.Local,
            ["function"] = EraTokenKind.Function,
            ["return"] = EraTokenKind.Return,
            ["if"] = EraTokenKind.If,
            ["then"] = EraTokenKind.Then,
            ["elseif"] = EraTokenKind.ElseIf,
            ["else"] = EraTokenKind.Else,
            ["end"] = EraTokenKind.End,
            ["while"] = EraTokenKind.While,
            ["do"] = EraTokenKind.Do,
            ["repeat"] = EraTokenKind.Repeat,
            ["until"] = EraTokenKind.Until,
            ["for"] = EraTokenKind.For,
            ["of"] = EraTokenKind.Of,
            ["in"] = EraTokenKind.In,
            ["not"] = EraTokenKind.Not,
            ["and"] = EraTokenKind.And,
            ["or"] = EraTokenKind.Or,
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
            ["nil"] = EraTokenKind.Null,
            ["break"] = EraTokenKind.Break,
            ["continue"] = EraTokenKind.Continue,
            ["defer"] = EraTokenKind.Defer,
            ["using"] = EraTokenKind.Using,
            ["chara"] = EraTokenKind.Chara,
            ["trait"] = EraTokenKind.Trait,
            ["base_stat"] = EraTokenKind.BaseStat,
            ["flag"] = EraTokenKind.Flag,
            ["item"] = EraTokenKind.Item,
            ["location"] = EraTokenKind.Location,
            ["command"] = EraTokenKind.Command,
            ["game"] = EraTokenKind.Game,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// <c>.erc</c> 通用 Era 领域配置块的中文/日语关键字映射（编译归一化为英文主规范键；
    /// 通用编程关键字 <c>defaults/include/import/from/enum/const/true/false/null</c> 统一使用英文，
    /// 特定游戏配置块及其别名通过 <c>HostTypeCatalog.RegisterConfigKindAliases</c> 由外部按需注册）。
    /// </summary>
    private static readonly FrozenDictionary<string, (EraTokenKind Kind, string Canonical)> ConfigCjkKeywords =
        new Dictionary<string, (EraTokenKind, string)>(StringComparer.Ordinal)
        {
            // 中文关键字（.erc 通用 Era 角色与配置）
            ["角色"] = (EraTokenKind.Chara, "chara"),
            ["素質"] = (EraTokenKind.Trait, "trait"),
            ["素质"] = (EraTokenKind.Trait, "trait"),
            ["特质"] = (EraTokenKind.Trait, "trait"),
            ["基础"] = (EraTokenKind.BaseStat, "base_stat"),
            ["基礎"] = (EraTokenKind.BaseStat, "base_stat"),
            ["基础属性"] = (EraTokenKind.BaseStat, "base_stat"),
            ["标识"] = (EraTokenKind.Flag, "flag"),
            ["道具"] = (EraTokenKind.Item, "item"),
            ["物品"] = (EraTokenKind.Item, "item"),
            ["地点"] = (EraTokenKind.Location, "location"),
            ["场所"] = (EraTokenKind.Location, "location"),
            ["位置"] = (EraTokenKind.Location, "location"),
            ["指令"] = (EraTokenKind.Command, "command"),
            ["命令"] = (EraTokenKind.Command, "command"),
            ["游戏"] = (EraTokenKind.Game, "game"),
            ["游戏配置"] = (EraTokenKind.Game, "game"),

            // 日语关键字（.erc 汎用 Era キャラクター・設定）
            ["キャラ"] = (EraTokenKind.Chara, "chara"),
            ["キャラクター"] = (EraTokenKind.Chara, "chara"),
            ["才能"] = (EraTokenKind.Trait, "trait"),
            ["フラグ"] = (EraTokenKind.Flag, "flag"),
            ["アイテム"] = (EraTokenKind.Item, "item"),
            ["場所"] = (EraTokenKind.Location, "location"),
            ["ロケーション"] = (EraTokenKind.Location, "location"),
            ["コマンド"] = (EraTokenKind.Command, "command"),
            ["ゲーム"] = (EraTokenKind.Game, "game"),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static (IReadOnlyList<EraToken> Tokens, IReadOnlyList<EraDiagnostic> Diagnostics) Tokenize(
        string source,
        string filePath = "<memory>",
        int baseLine = 1,
        IReadOnlySet<string>? customConfigKinds = null,
        IReadOnlyDictionary<string, string>? customConfigKindAliases = null)
    {
        var tokens = new List<EraToken>(Math.Max(16, source.Length / 4));
        var diagnostics = new List<EraDiagnostic>();
        ReadOnlySpan<char> span = source.AsSpan();
        bool isConfigFile = EraFileKindExtensions.FromFilePath(filePath) == EraFileKind.Config;

        int i = 0;
        int line = baseLine;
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

            // Lua 注释：--[[ ... ]] 多行注释 与 -- 单行注释
            if (c == '-' && i + 1 < span.Length && span[i + 1] == '-')
            {
                int startLine = line;
                int startCol = col;
                if (i + 3 < span.Length && span[i + 2] == '[' && span[i + 3] == '[')
                {
                    i += 4;
                    col += 4;
                    bool closed = false;
                    while (i + 1 < span.Length)
                    {
                        if (span[i] == ']' && span[i + 1] == ']')
                        {
                            i += 2;
                            col += 2;
                            closed = true;
                            break;
                        }

                        if (span[i] == '\n') { line++; col = 1; }
                        else { col++; }
                        i++;
                    }

                    if (!closed)
                    {
                        diagnostics.Add(new EraDiagnostic(
                            "ERA001",
                            DiagnosticSeverity.Error,
                            "未闭合的多行注释 --[[ ... ]]。",
                            new SourceSpan(filePath, startLine, startCol, 4)));
                        break;
                    }

                    continue;
                }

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

            // 双引号与 Lua 单引号字符串
            if (c == '"' || c == '\'')
            {
                ReadString(span, c, ref i, ref line, ref col, filePath, tokens, diagnostics);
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

            // 标识符与关键字（支持 UTF-8 字母与下划线；.erc 额外支持通用 Era 领域与宿主注册的中文/日语配置块关键字）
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
                if (isConfigFile)
                {
                    if (ConfigCjkKeywords.TryGetValue(ident, out var cjk))
                    {
                        tokens.Add(new EraToken(cjk.Kind, cjk.Canonical, new SourceSpan(filePath, line, startCol, ident.Length)));
                        continue;
                    }

                    if (customConfigKindAliases is not null &&
                        customConfigKindAliases.TryGetValue(ident, out var canonicalCustom))
                    {
                        tokens.Add(new EraToken(EraTokenKind.CustomConfigKind, canonicalCustom, new SourceSpan(filePath, line, startCol, ident.Length)));
                        continue;
                    }
                }

                var kind = Keywords.GetValueOrDefault(ident, EraTokenKind.Identifier);
                if (kind == EraTokenKind.Identifier && customConfigKinds is not null && customConfigKinds.Contains(ident))
                {
                    kind = EraTokenKind.CustomConfigKind;
                }

                tokens.Add(new EraToken(kind, ident, new SourceSpan(filePath, line, startCol, ident.Length)));
                continue;
            }

            // 编译期指令（#assert / #run / #complete / #through）或 Lua 长度运算符 #
            if (c == '#')
            {
                int startCol = col;
                int probe = i + 1;
                while (probe < span.Length && (span[probe] == '_' || char.IsLetterOrDigit(span[probe])))
                {
                    probe++;
                }

                string dirName = probe > i + 1 ? source.Substring(i + 1, probe - (i + 1)) : "";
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
                    int len = probe - i;
                    tokens.Add(new EraToken(dk, "#" + dirName, new SourceSpan(filePath, line, startCol, len)));
                    i = probe;
                    col += len;
                    continue;
                }

                // Lua 长度前缀运算符 #arr / #str
                tokens.Add(new EraToken(EraTokenKind.Hash, "#", new SourceSpan(filePath, line, startCol, 1)));
                i++;
                col++;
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
                    ('~', '=') => EraTokenKind.NotEqual,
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

            char? halfwidthHint = c switch
            {
                '：' => ':',
                '，' => ',',
                '；' => ';',
                '（' => '(',
                '）' => ')',
                '｛' => '{',
                '｝' => '}',
                '［' or '【' => '[',
                '］' or '】' => ']',
                '“' or '”' => '"',
                _ => null,
            };

            diagnostics.Add(new EraDiagnostic(
                "ERA002",
                DiagnosticSeverity.Error,
                halfwidthHint is { } expected
                    ? $"词法错误：不允许使用全角标点 '{c}'，请改用半角 '{expected}'。"
                    : $"无法识别的字符 '{c}'。",
                new SourceSpan(filePath, line, col, 1)));
            i++;
            col++;
        }

        return (tokens, diagnostics);
    }

    private static void ReadString(
        ReadOnlySpan<char> span,
        char quoteChar,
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
        i++; // 跳过起始引号
        col++;

        while (i < span.Length)
        {
            char c = span[i];
            if (c == quoteChar)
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
                    '\'' => '\'',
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
