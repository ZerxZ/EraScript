using System.Text;
using EraScript.Ast;
using EraScript.Kojo;
using EraScript.Lexing;
using EraScript.Semantics;

namespace EraScript.Formatting;

/// <summary>
/// 单一职责的 EraScript 统一格式化器（保留 <c>//</c>、<c>--</c>、<c>/* */</c> 与 <c>--[[ ]]</c> 注释与空行节奏）：
/// 完整覆盖 <c>.ers</c>（脚本与 <c>build.ers</c> DSL）、<c>.erc</c>（Xmake 风格声明式配置 DSL）与 <c>.erk</c>（现代口上），
/// 严格保证幂等性（<c>Format(Format(x)) == Format(x)</c>），同时服务 <c>ers fmt</c> 与 LSP <c>textDocument/formatting</c>。
/// </summary>
public static class EraFormatter
{
    private static readonly HashSet<string> BuildDslScopeOpeners = new(StringComparer.Ordinal)
    {
        "target", "option", "rule", "generator",
    };

    private static readonly HashSet<string> BuildDslScopeClosers = new(StringComparer.Ordinal)
    {
        "target_end", "option_end", "rule_end", "generator_end",
    };

    public static string Format(string source, string filePath, int indentSize = 4, HostTypeCatalog? catalog = null) =>
        Format(source, EraFileKindExtensions.FromFilePath(filePath), indentSize, catalog);

    public static string Format(string source, EraFileKind fileKind, int indentSize = 4, HostTypeCatalog? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(source)) return "";
        int tab = Math.Clamp(indentSize, 1, 8);
        return fileKind switch
        {
            EraFileKind.Config => FormatConfig(source, tab, catalog),
            EraFileKind.Kojo => FormatKojo(source, tab, catalog),
            _ => FormatScript(source, tab),
        };
    }

    private static string FormatScript(string source, int indentSize)
    {
        string[] rawLines = NormalizeLines(source);
        var sb = new StringBuilder(source.Length + 64);
        int braceDepth = 0;
        int dslScopeDepth = 0;
        bool inBlockComment = false;
        bool inTemplate = false;
        int blankStreak = 0;

        foreach (string raw in rawLines)
        {
            // 若上一行处于跨行模板字符串或多行块注释内部，原样保留该行内容（仅去除行尾 \r）
            if (inBlockComment || inTemplate)
            {
                sb.Append(raw).Append('\n');
                UpdateMultilineState(raw, ref inBlockComment, ref inTemplate);
                continue;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (sb.Length > 0 && blankStreak == 0)
                {
                    sb.Append('\n');
                    blankStreak++;
                }

                continue;
            }

            blankStreak = 0;

            int leadingClosers = CountLeadingCloseDelimiters(trimmed);
            bool isDslCloser = MatchesHeadCall(trimmed, out string headCall) && BuildDslScopeClosers.Contains(headCall);
            if (isDslCloser && dslScopeDepth > 0)
            {
                dslScopeDepth--;
            }

            int lineDepth = Math.Max(0, braceDepth - leadingClosers) + dslScopeDepth;

            // switch 分支内的 case / default 相对外层 switch `{` 保持 1 层缩进（已由 braceDepth 自然提供）
            string formattedLine = NormalizeInlineSpacingOutsideStringsAndComments(trimmed);
            AppendIndented(sb, lineDepth * indentSize, formattedLine);

            int netDelta = CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref inTemplate);
            braceDepth = Math.Max(0, braceDepth + netDelta);

            if (!isDslCloser && MatchesHeadCall(trimmed, out string openCall) && BuildDslScopeOpeners.Contains(openCall))
            {
                dslScopeDepth++;
            }
        }

        return FinalizeOutput(sb);
    }

    private static string FormatConfig(string source, int indentSize, HostTypeCatalog? catalog)
    {
        var configKinds = new HashSet<string>(EraLexer.BuiltInConfigKinds, StringComparer.Ordinal) { "defaults" };
        if (catalog is not null)
        {
            foreach (string k in catalog.ConfigDesugarCatalog.Descriptors.Keys) configKinds.Add(k);
            foreach (string k in catalog.CustomConfigKinds) configKinds.Add(k);
        }

        string[] rawLines = NormalizeLines(source);
        var sb = new StringBuilder(source.Length + 64);
        int braceDepth = 0;
        bool inXmakeEntityScope = false;
        bool inBlockComment = false;
        bool inTemplate = false;
        int blankStreak = 0;

        foreach (string raw in rawLines)
        {
            if (inBlockComment || inTemplate)
            {
                sb.Append(raw).Append('\n');
                UpdateMultilineState(raw, ref inBlockComment, ref inTemplate);
                continue;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (sb.Length > 0 && blankStreak == 0)
                {
                    sb.Append('\n');
                    blankStreak++;
                }

                continue;
            }

            blankStreak = 0;

            int leadingClosers = CountLeadingCloseDelimiters(trimmed);
            bool isComment = trimmed.StartsWith("//", StringComparison.Ordinal) ||
                             trimmed.StartsWith("--", StringComparison.Ordinal) ||
                             trimmed.StartsWith("/*", StringComparison.Ordinal);

            if (!isComment && braceDepth == 0)
            {
                if (MatchesHeadCall(trimmed, out string callName))
                {
                    bool isEnd = callName.EndsWith("_end", StringComparison.Ordinal) && callName.Length > 4;
                    bool isRootReset = callName is "includes" or "no_auto_defaults";
                    bool isEntityStart = configKinds.Contains(callName) ||
                                         (!isEnd && !isRootReset &&
                                          !callName.StartsWith("set_", StringComparison.Ordinal) &&
                                          !callName.StartsWith("add_", StringComparison.Ordinal) &&
                                          !callName.StartsWith("remove_", StringComparison.Ordinal) &&
                                          callName is not ("extends" or "inherit"));

                    if (isEnd || isRootReset || isEntityStart)
                    {
                        inXmakeEntityScope = false;
                        string norm = NormalizeInlineSpacingOutsideStringsAndComments(trimmed);
                        AppendIndented(sb, 0, norm);
                        int delta = CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref inTemplate);
                        braceDepth = Math.Max(0, braceDepth + delta);
                        if (isEntityStart && braceDepth == 0)
                        {
                            inXmakeEntityScope = true;
                        }

                        continue;
                    }
                }
                else if (trimmed.StartsWith("const ", StringComparison.Ordinal) ||
                         trimmed.StartsWith("enum ", StringComparison.Ordinal) ||
                         trimmed.StartsWith("#assert", StringComparison.Ordinal))
                {
                    inXmakeEntityScope = false;
                }
            }

            int baseIndent = Math.Max(0, braceDepth - leadingClosers) + (inXmakeEntityScope ? 1 : 0);
            string formatted = NormalizeInlineSpacingOutsideStringsAndComments(trimmed);
            AppendIndented(sb, baseIndent * indentSize, formatted);

            int net = CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref inTemplate);
            braceDepth = Math.Max(0, braceDepth + net);
        }

        return FinalizeOutput(sb);
    }

    private static string FormatKojo(string source, int indentSize, HostTypeCatalog? catalog)
    {
        var kojoRules = catalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
        string[] rawLines = NormalizeLines(source);
        var sb = new StringBuilder(source.Length + 64);
        bool inBlockComment = false;
        bool inDoBlock = false;
        int doBraceDepth = 0;
        int blankStreak = 0;
        var indentMap = new List<(int OrigIndent, int NormLevel)>();

        foreach (string raw in rawLines)
        {
            if (inBlockComment)
            {
                sb.Append(raw).Append('\n');
                bool dummyTpl = false;
                UpdateMultilineState(raw, ref inBlockComment, ref dummyTpl);
                continue;
            }

            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                if (sb.Length > 0 && blankStreak == 0)
                {
                    sb.Append('\n');
                    blankStreak++;
                }

                continue;
            }

            blankStreak = 0;

            if (inDoBlock)
            {
                int closers = CountLeadingCloseDelimiters(trimmed);
                int level = Math.Max(1, 1 + doBraceDepth - closers);
                AppendIndented(sb, level * indentSize, NormalizeInlineSpacingOutsideStringsAndComments(trimmed));
                bool dummyTpl = false;
                int delta = CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref dummyTpl);
                doBraceDepth += delta;
                if (doBraceDepth <= 0)
                {
                    inDoBlock = false;
                    doBraceDepth = 0;
                }

                continue;
            }

            int origIndent = MeasureLeadingColumns(raw);

            // 顶层特性或 @KOJO / @IMPORT 始终置于列 0 并重置段落缩进栈（由 EraKojoCatalog 单点真源判断）
            if (kojoRules.IsTopLevelDirectiveOrHookLine(trimmed, catalog?.KojoHookAttributes, catalog?.HookAttributeAliases))
            {
                indentMap.Clear();
                indentMap.Add((0, 0));
                AppendIndented(sb, 0, trimmed);
                bool dummyTpl2 = false;
                CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref dummyTpl2);
                continue;
            }

            // 将原始缩进列数归一化为整齐的层级步进（保持原有的父子缩进拓扑不变）
            while (indentMap.Count > 1 && origIndent < indentMap[^1].OrigIndent)
            {
                indentMap.RemoveAt(indentMap.Count - 1);
            }

            int normLevel;
            if (indentMap.Count == 0)
            {
                normLevel = origIndent > 0 ? 1 : 0;
                indentMap.Add((origIndent, normLevel));
            }
            else if (origIndent > indentMap[^1].OrigIndent)
            {
                normLevel = indentMap[^1].NormLevel + 1;
                indentMap.Add((origIndent, normLevel));
            }
            else
            {
                normLevel = indentMap[^1].NormLevel;
            }

            AppendIndented(sb, normLevel * indentSize, trimmed);

            if (kojoRules.TryStripDirective(trimmed, Attributes.EraKojoDirectiveKind.DoAction, out string afterDo, allowEmptyTail: true, extraDelimiter: '{') &&
                afterDo.StartsWith('{') &&
                trimmed.EndsWith("{", StringComparison.Ordinal))
            {
                inDoBlock = true;
                doBraceDepth = 1;
            }
            else
            {
                bool dummyTpl3 = false;
                CountNetDelimiterDeltaOutsideStringsAndComments(trimmed, ref inBlockComment, ref dummyTpl3);
            }
        }

        return FinalizeOutput(sb);
    }

    private static int MeasureLeadingColumns(string raw)
    {
        int cols = 0;
        foreach (char c in raw)
        {
            if (c == ' ') cols++;
            else if (c == '\t') cols += 4;
            else break;
        }

        return cols;
    }

    private static bool MatchesHeadCall(string trimmed, out string callName)
    {
        callName = "";
        int i = 0;
        while (i < trimmed.Length && (trimmed[i] == '_' || char.IsLetterOrDigit(trimmed[i])))
        {
            i++;
        }

        if (i == 0) return false;
        int p = i;
        while (p < trimmed.Length && char.IsWhiteSpace(trimmed[p])) p++;
        if (p < trimmed.Length && trimmed[p] == '(')
        {
            callName = trimmed[..i];
            return true;
        }

        return false;
    }

    private static int CountLeadingCloseDelimiters(string trimmed)
    {
        int count = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c is '}' or ']' or ')') count++;
            else if (char.IsWhiteSpace(c)) continue;
            else break;
        }

        return count;
    }

    private static int CountNetDelimiterDeltaOutsideStringsAndComments(
        string line,
        ref bool inBlockComment,
        ref bool inTemplate)
    {
        int delta = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inTemplate)
            {
                if (c == '\\' && i + 1 < line.Length) { i++; continue; }
                if (c == '`') inTemplate = false;
                continue;
            }

            if (c == '/' && i + 1 < line.Length)
            {
                if (line[i + 1] == '/') break;
                if (line[i + 1] == '*')
                {
                    inBlockComment = true;
                    i++;
                    continue;
                }
            }

            if (c == '-' && i + 1 < line.Length && line[i + 1] == '-') break;

            if (c is '"' or '\'')
            {
                char quote = c;
                i++;
                while (i < line.Length)
                {
                    if (line[i] == '\\') { i += 2; continue; }
                    if (line[i] == quote) break;
                    i++;
                }

                continue;
            }

            if (c == '`')
            {
                inTemplate = true;
                continue;
            }

            if (c is '{' or '[') delta++;
            else if (c is '}' or ']') delta--;
        }

        return delta;
    }

    private static void UpdateMultilineState(string line, ref bool inBlockComment, ref bool inTemplate)
    {
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }
            }
            else if (inTemplate)
            {
                if (c == '\\' && i + 1 < line.Length) { i++; continue; }
                if (c == '`') inTemplate = false;
            }
        }
    }

    private static string NormalizeInlineSpacingOutsideStringsAndComments(string trimmed)
    {
        var sb = new StringBuilder(trimmed.Length + 8);
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];

            // 行注释原样拷贝剩余部分（仅去除末尾空白，已在入参 Trim 过）
            if ((c == '/' && i + 1 < trimmed.Length && trimmed[i + 1] == '/') ||
                (c == '-' && i + 1 < trimmed.Length && trimmed[i + 1] == '-'))
            {
                sb.Append(trimmed, i, trimmed.Length - i);
                break;
            }

            // 字符串字面量原样拷贝
            if (c is '"' or '\'' or '`')
            {
                char quote = c;
                sb.Append(c);
                i++;
                while (i < trimmed.Length)
                {
                    sb.Append(trimmed[i]);
                    if (trimmed[i] == '\\' && i + 1 < trimmed.Length)
                    {
                        i++;
                        sb.Append(trimmed[i]);
                        i++;
                        continue;
                    }

                    if (trimmed[i] == quote) break;
                    i++;
                }

                continue;
            }

            // 逗号后规范化单空格（除非紧跟换行/行尾或右括号）
            if (c == ',')
            {
                while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                sb.Append(',');
                while (i + 1 < trimmed.Length && trimmed[i + 1] == ' ') i++;
                if (i + 1 < trimmed.Length && trimmed[i + 1] is not (')' or ']' or '}'))
                {
                    sb.Append(' ');
                }

                continue;
            }

            // 折叠代码区内连续多余空格为单空格
            if (c == ' ' || c == '\t')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static void AppendIndented(StringBuilder sb, int spaces, string content)
    {
        if (spaces > 0) sb.Append(' ', spaces);
        sb.Append(content).Append('\n');
    }

    private static string[] NormalizeLines(string source) =>
        source.Replace("\r\n", "\n", StringComparison.Ordinal)
              .Replace('\r', '\n')
              .Split('\n');

    private static string FinalizeOutput(StringBuilder sb)
    {
        while (sb.Length > 0 && (sb[^1] == '\n' || sb[^1] == ' '))
        {
            sb.Length--;
        }

        if (sb.Length > 0) sb.Append('\n');
        return sb.ToString();
    }
}
