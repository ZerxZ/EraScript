using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Visual;

/// <summary>
/// <c>.erk</c> 现代文本优先口上的双向可视化编解码器（WebGAL Terre 积木块 ↔ 源码无损互转 +
/// Konado/VoidNovelEngine 分支流程图投影 + YukimiScript 风格任意行舞台状态快照推演）。
/// </summary>
public static partial class ErkVisualCodec
{
    public static ErkVisualDocument FromSource(string source, string filePath, HostTypeCatalog? catalog = null)
    {
        var kojoRules = catalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
        var doc = new ErkVisualDocument
        {
            SourceCatalog = catalog,
            FilePath = filePath.Replace('\\', '/'),
            BoundCharacter = EraFileKindExtensions.InferKojoCharacterKey(filePath),
        };

        var lines = ErkKojoParser.SplitLines(source);
        int idx = 0;
        int blockSeq = 0;
        string NextId(string prefix) => $"{prefix}_{++blockSeq}";

        // 收集顶部文件注释
        while (idx < lines.Count && (string.IsNullOrWhiteSpace(lines[idx].Trimmed) || lines[idx].Trimmed.StartsWith("//", StringComparison.Ordinal)))
        {
            if (lines[idx].Trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                doc.HeaderComments.Add(lines[idx].Trimmed[2..].TrimStart());
            }

            idx++;
        }

        var pendingAttrs = new List<ErkVisualAttribute>();
        while (idx < lines.Count)
        {
            var cur = lines[idx];
            if (string.IsNullOrWhiteSpace(cur.Trimmed) || cur.Trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                idx++;
                continue;
            }

            if (cur.Indent == 0 && kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.TopLevelImport, out _))
            {
                doc.Imports.Add(cur.Trimmed);
                idx++;
                continue;
            }

            if (cur.Indent == 0 && IsVisualAttributeLine(cur.Trimmed, kojoRules, catalog))
            {
                pendingAttrs.AddRange(ParseAttributeLine(cur.Trimmed));
                idx++;
                continue;
            }

            if (TryParseKojoHeader(cur.Trimmed, kojoRules, out var secName, out var secParams, out var inlineAttrs))
            {
                var section = new ErkVisualSection
                {
                    Id = NextId("sec"),
                    Name = secName,
                    Parameters = secParams,
                    Attributes = [.. pendingAttrs, .. inlineAttrs],
                    StartLine = cur.LineNumber,
                };
                pendingAttrs.Clear();
                idx++;

                section.Blocks = ParseBlockList(lines, ref idx, minIndent: 1, kojoRules, NextId);
                doc.Sections.Add(section);
                continue;
            }

            idx++;
        }

        // 复用真实 EraCompiler 获取 100% 精准的编译诊断与 ParaTranz 词条数
        var compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        var compiled = compiler.Compile(source, filePath, useCache: false);
        foreach (var text in compiled.KojoTexts) doc.Texts.Add(text.Key, text.Text);
        doc.ParaTranzCount = compiled.ParaTranzEntries.Count;
        foreach (var d in compiled.Diagnostics)
        {
            doc.Diagnostics.Add(new VisualDiagnosticDto
            {
                Code = d.Code,
                Severity = d.Severity.ToString(),
                Message = d.Message,
                Line = d.Span.Line,
                Column = d.Span.Column,
            });
        }

        doc.FlowGraph = BuildFlowGraph(doc);
        return doc;
    }

    private static void AppendStaticTexts(StringBuilder sb, IReadOnlyDictionary<string, string> texts)
    {
        bool inGroup = false;
        foreach (var (key, text) in texts)
        {
            // 连续短文案合并成一组。需要保留前导空白的正文仍用多行格式转义。
            if (text.Length > 0 && !char.IsWhiteSpace(text[0]) && text.IndexOfAny(['\r', '\n']) < 0)
            {
                if (!inGroup) sb.AppendLine("@TEXT");
                inGroup = true;
                sb.Append("    ").Append(key).Append(": ").AppendLine(text);
                continue;
            }

            if (inGroup) sb.AppendLine();
            inGroup = false;
            sb.Append("@TEXT ").AppendLine(key);
            foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                sb.Append("    ");
                if (line.Length == 0 || line[0] is '@' or '>' || char.IsWhiteSpace(line[0]) ||
                    line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("/*", StringComparison.Ordinal))
                    sb.Append(line.Length == 0 ? ">" : "> ");
                sb.AppendLine(line);
            }
            sb.AppendLine();
        }

        if (inGroup) sb.AppendLine();
    }

    public static string ToSource(ErkVisualDocument doc)
    {
        var sb = new StringBuilder();
        foreach (var comment in doc.HeaderComments)
        {
            sb.Append("// ").AppendLine(comment);
        }

        if (doc.HeaderComments.Count > 0) sb.AppendLine();

        foreach (var imp in doc.Imports)
        {
            sb.AppendLine(imp);
        }

        if (doc.Imports.Count > 0) sb.AppendLine();

        AppendStaticTexts(sb, doc.Texts);

        for (int s = 0; s < doc.Sections.Count; s++)
        {
            var sec = doc.Sections[s];
            if (s > 0) sb.AppendLine();

            foreach (var attr in sec.Attributes)
            {
                sb.Append('@').Append(attr.Name);
                if (attr.Arguments.Count > 0)
                {
                    sb.Append('(');
                    sb.Append(string.Join(", ", attr.Arguments.Select(a =>
                        string.IsNullOrWhiteSpace(a.Name) ? a.Value : $"{a.Name}: {a.Value}")));
                    sb.Append(')');
                }

                sb.AppendLine();
            }

            sb.Append("@KOJO ").Append(sec.Name);
            if (sec.Parameters.Count > 0)
            {
                sb.Append('(').Append(string.Join(", ", sec.Parameters)).Append(')');
            }

            sb.AppendLine();
            EmitBlocks(sb, sec.Blocks, indentLevel: 1);
        }

        return sb.ToString().TrimEnd() + "\n";
    }


    private static List<ErkVisualBlock> ParseBlockList(
        List<ErkKojoParser.SourceLine> lines,
        ref int idx,
        int minIndent,
        EraKojoCatalog kojoRules,
        Func<string, string> nextId,
        bool inSpeakerBlock = false)
    {
        var blocks = new List<ErkVisualBlock>();

        while (idx < lines.Count)
        {
            var cur = lines[idx];
            if (string.IsNullOrWhiteSpace(cur.Trimmed))
            {
                idx++;
                continue;
            }

            if (cur.Indent < minIndent) break;

            if (cur.Trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("cmt"),
                    Kind = "comment",
                    Line = cur.LineNumber,
                    Text = cur.Trimmed[2..].TrimStart(),
                });
                idx++;
                continue;
            }

            // @ELSE / @ELSEIF 属于外层 @IF，不在此消费
            if (kojoRules.IsBareDirective(cur.Trimmed, EraKojoDirectiveKind.ConditionElse, allowTrailingColon: true) ||
                kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.ConditionElseIf, out _, extraDelimiter: '('))
            {
                break;
            }

            // @IF / @ELSEIF / @ELSE 条件块
            if (kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.ConditionIf, out string firstIfCond, extraDelimiter: '('))
            {
                int condIndent = cur.Indent;
                var condBlock = new ErkVisualBlock
                {
                    Id = nextId("if"),
                    Kind = "condition",
                    Line = cur.LineNumber,
                    Branches = [],
                };

                condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, firstIfCond, cur.LineNumber, kojoRules, nextId, inSpeakerBlock));

                while (idx < lines.Count)
                {
                    int peek = SkipBlanks(lines, idx);
                    if (peek >= lines.Count || lines[peek].Indent != condIndent) break;
                    string t = lines[peek].Trimmed;
                    if (kojoRules.TryStripDirective(t, EraKojoDirectiveKind.ConditionElseIf, out string elseIfCond, extraDelimiter: '('))
                    {
                        idx = peek;
                        condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, elseIfCond, lines[peek].LineNumber, kojoRules, nextId, inSpeakerBlock));
                    }
                    else if (kojoRules.IsBareDirective(t, EraKojoDirectiveKind.ConditionElse, allowTrailingColon: true))
                    {
                        idx = peek;
                        condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, null, lines[peek].LineNumber, kojoRules, nextId, inSpeakerBlock));
                        break;
                    }
                    else
                    {
                        break;
                    }
                }

                blocks.Add(condBlock);
                continue;
            }

            // @CHOICE 连续选项组
            if (kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.ChoiceItem, out _))
            {
                int choiceIndent = cur.Indent;
                var group = new ErkVisualBlock
                {
                    Id = nextId("chgrp"),
                    Kind = "choice_group",
                    Line = cur.LineNumber,
                    Choices = [],
                };

                while (idx < lines.Count)
                {
                    int peek = SkipBlanks(lines, idx);
                    if (peek >= lines.Count ||
                        lines[peek].Indent != choiceIndent ||
                        !kojoRules.TryStripDirective(lines[peek].Trimmed, EraKojoDirectiveKind.ChoiceItem, out string choiceRest))
                    {
                        break;
                    }

                    idx = peek;
                    var cLine = lines[idx];
                    var item = ParseChoiceHeader(choiceRest, cLine.LineNumber, nextId("ch"), kojoRules);
                    idx++;
                    item.Blocks = ParseBlockList(lines, ref idx, choiceIndent + 1, kojoRules, nextId, inSpeakerBlock);
                    group.Choices.Add(item);
                }

                blocks.Add(group);
                continue;
            }

            // @DO { ... } 多行代码块 或 @DO 单行动作
            if (kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.DoAction, out string afterDo, allowEmptyTail: true, extraDelimiter: '{'))
            {
                if (afterDo.StartsWith('{') && !cur.Trimmed.EndsWith('}'))
                {
                    int startLine = cur.LineNumber;
                    var sb = new StringBuilder();
                    int depth = CountBraceDelta(cur.Trimmed);
                    string firstRest = afterDo[1..].Trim();
                    if (!string.IsNullOrEmpty(firstRest)) sb.AppendLine(firstRest);
                    idx++;

                    while (idx < lines.Count && depth > 0)
                    {
                        string raw = lines[idx].Trimmed;
                        depth += CountBraceDelta(raw);
                        if (depth <= 0 && raw == "}")
                        {
                            idx++;
                            break;
                        }

                        sb.AppendLine(raw);
                        idx++;
                    }

                    blocks.Add(new ErkVisualBlock
                    {
                        Id = nextId("actblk"),
                        Kind = "action_block",
                        Line = startLine,
                        Code = sb.ToString().Trim(),
                    });
                    continue;
                }

                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("act"),
                    Kind = "action",
                    Line = cur.LineNumber,
                    Code = afterDo,
                });
                idx++;
                continue;
            }

            // @RETURN
            if (kojoRules.TryStripDirective(cur.Trimmed, EraKojoDirectiveKind.ReturnAction, out string retExpr, allowEmptyTail: true))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("ret"),
                    Kind = "return",
                    Line = cur.LineNumber,
                    Code = retExpr,
                });
                idx++;
                continue;
            }

            // 由 [EraKojoCommand] 源生成的口上动作指令（如 @BGM "morning_bossa" / @TRANS "fade", {...} / @CUTIN "ace"）
            if (kojoRules.TryMatchActionDirective(cur.Trimmed, out _, out _, out _))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("act"),
                    Kind = "action",
                    Line = cur.LineNumber,
                    Code = cur.Trimmed,
                });
                idx++;
                continue;
            }

            if (ErkKojoParser.TryReadDialogue(cur.Trimmed, inSpeakerBlock, out var cue, out var text))
            {
                idx++;
                bool header = text.Length == 0;
                string? options = header ? null : ErkKojoParser.SplitDialogueOptions(kojoRules, ref text);
                var dialogue = new ErkVisualBlock
                {
                    Id = nextId(header ? "sp" : "dlg"),
                    Kind = header ? "speaker" : "dialogue",
                    Line = cur.LineNumber,
                    Speaker = cue.Speaker,
                    Expression = cue.Expression,
                    DialogueOptions = options,
                    Text = text,
                };
                if (header)
                    dialogue.Body = ParseBlockList(lines, ref idx, cur.Indent + 1, kojoRules, nextId, inSpeakerBlock: true);
                blocks.Add(dialogue);
                continue;
            }

            // 纯文本旁白
            blocks.Add(new ErkVisualBlock
            {
                Id = nextId("nar"),
                Kind = "narration",
                Line = cur.LineNumber,
                Text = cur.Trimmed,
            });
            idx++;
        }

        return blocks;
    }

    private static ErkConditionBranch ParseConditionBranch(
        List<ErkKojoParser.SourceLine> lines,
        ref int idx,
        int branchIndent,
        string? condition,
        int lineNumber,
        EraKojoCatalog kojoRules,
        Func<string, string> nextId,
        bool inSpeakerBlock = false)
    {
        idx++;
        var body = ParseBlockList(lines, ref idx, branchIndent + 1, kojoRules, nextId, inSpeakerBlock);
        return new ErkConditionBranch
        {
            Id = nextId("br"),
            Condition = condition,
            Line = lineNumber,
            Blocks = body,
        };
    }

    private static void EmitBlocks(StringBuilder sb, List<ErkVisualBlock> blocks, int indentLevel)
    {
        string indent = new(' ', indentLevel * 4);
        foreach (var blk in blocks)
        {
            switch (blk.Kind)
            {
                case "comment":
                    sb.Append(indent).Append("// ").AppendLine(blk.Text ?? "");
                    break;

                case "narration":
                    sb.Append(indent).AppendLine(blk.Text ?? "");
                    break;

                case "speaker":
                case "dialogue":
                {
                    sb.Append(indent);
                    bool hasSpeaker = !string.IsNullOrEmpty(blk.Speaker);
                    bool hasExpression = !string.IsNullOrEmpty(blk.Expression);
                    if (hasSpeaker) sb.Append(blk.Speaker);
                    if (hasExpression) sb.Append('.').Append(blk.Expression);
                    if (blk.Kind == "speaker")
                    {
                        sb.AppendLine(":");
                        EmitBlocks(sb, blk.Body ?? [], indentLevel + 1);
                    }
                    else
                    {
                        if (hasSpeaker || hasExpression) sb.Append(": ");
                        sb.Append(blk.Text ?? "");
                        if (blk.DialogueOptions is { Length: > 0 } options) sb.Append(" [").Append(options).Append(']');
                        sb.AppendLine();
                    }
                    break;
                }

                case "action":
                {
                    string code = (blk.Code ?? "").Trim();
                    sb.Append(indent);
                    if (!code.StartsWith('@')) sb.Append("@DO ");
                    sb.AppendLine(code);
                    break;
                }

                case "action_block":
                {
                    sb.Append(indent).AppendLine("@DO {");
                    string innerIndent = new(' ', (indentLevel + 1) * 4);
                    foreach (string line in (blk.Code ?? "").Replace("\r\n", "\n").Split('\n'))
                    {
                        sb.Append(innerIndent).AppendLine(line.Trim());
                    }

                    sb.Append(indent).AppendLine("}");
                    break;
                }

                case "return":
                {
                    string expr = (blk.Code ?? "").Trim();
                    sb.Append(indent).Append(string.IsNullOrEmpty(expr) ? "@RETURN" : $"@RETURN {expr}").AppendLine();
                    break;
                }

                case "condition":
                {
                    var branches = blk.Branches ?? [];
                    for (int i = 0; i < branches.Count; i++)
                    {
                        var br = branches[i];
                        if (i == 0)
                            sb.Append(indent).Append("@IF ").AppendLine(br.Condition ?? "true");
                        else if (!string.IsNullOrWhiteSpace(br.Condition))
                            sb.Append(indent).Append("@ELSEIF ").AppendLine(br.Condition);
                        else
                            sb.Append(indent).AppendLine("@ELSE");

                        EmitBlocks(sb, br.Blocks, indentLevel + 1);
                    }

                    break;
                }

                case "choice_group":
                {
                    foreach (var ch in blk.Choices ?? [])
                    {
                        sb.Append(indent).Append("@CHOICE ");
                        if (!string.IsNullOrWhiteSpace(ch.ChoiceId))
                        {
                            sb.Append('"').Append(ch.ChoiceId).Append("\" ");
                        }

                        sb.Append(ch.Label);

                        var meta = new List<string>();
                        if (!string.IsNullOrWhiteSpace(ch.When)) meta.Add($"WHEN: {ch.When}");
                        if (!string.IsNullOrWhiteSpace(ch.Lock)) meta.Add($"LOCK: {ch.Lock}");
                        if (!string.IsNullOrWhiteSpace(ch.Reason)) meta.Add($"REASON: \"{ch.Reason.Replace("\"", "\\\"")}\"");
                        if (meta.Count > 0)
                        {
                            sb.Append(" [").Append(string.Join(", ", meta)).Append(']');
                        }

                        sb.AppendLine();
                        EmitBlocks(sb, ch.Blocks, indentLevel + 1);
                    }

                    break;
                }
            }
        }
    }

    private static int SkipBlanks(List<ErkKojoParser.SourceLine> lines, int idx)
    {
        while (idx < lines.Count && string.IsNullOrWhiteSpace(lines[idx].Trimmed)) idx++;
        return idx;
    }

    private static ErkChoiceItem ParseChoiceHeader(
        string rest,
        int lineNumber,
        string id,
        EraKojoCatalog kojoRules)
    {
        string choiceId = "";
        if (rest.StartsWith('"'))
        {
            int endQuote = rest.IndexOf('"', 1);
            if (endQuote > 0)
            {
                choiceId = rest[1..endQuote];
                rest = rest[(endQuote + 1)..].Trim();
            }
        }

        string? whenExpr = null, lockExpr = null, reason = null;
        int metaOpen = rest.LastIndexOf('[');
        if (metaOpen >= 0 && rest.EndsWith(']'))
        {
            string inside = rest[(metaOpen + 1)..^1].Trim();
            if (kojoRules.LooksLikeChoiceMetaBlock(inside))
            {
                rest = rest[..metaOpen].Trim();
                foreach (string part in SplitTopLevel(inside, ','))
                {
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;
                    string k = part[..colon].Trim();
                    string v = part[(colon + 1)..].Trim();
                    string canonical = kojoRules.TryGetMetaKey(k, EraKojoMetaTarget.Choice, out var metaDesc)
                        ? metaDesc.CanonicalKey
                        : k;
                    switch (canonical)
                    {
                        case "id": choiceId = v.Trim('"'); break;
                        case "when": whenExpr = v; break;
                        case "lock": lockExpr = v; break;
                        case "reason": reason = v.Trim('"'); break;
                    }
                }
            }
        }

        return new ErkChoiceItem
        {
            Id = id,
            ChoiceId = choiceId,
            Label = rest,
            When = whenExpr,
            Lock = lockExpr,
            Reason = reason,
            Line = lineNumber,
        };
    }

    private static bool IsVisualAttributeLine(string trimmed, EraKojoCatalog kojoRules, HostTypeCatalog? catalog)
    {
        if (trimmed.Length < 2 || trimmed[0] != '@' || !(trimmed[1] == '_' || char.IsLetter(trimmed[1])))
        {
            return false;
        }

        int end = 2;
        while (end < trimmed.Length && (trimmed[end] == '_' || char.IsLetterOrDigit(trimmed[end]))) end++;
        string head = trimmed[1..end];

        if (kojoRules.IsNonHookDirectiveName(head))
        {
            return false;
        }

        if (head == "KOJO")
        {
            return end < trimmed.Length && trimmed[end] == '(';
        }

        if (!char.IsAsciiLetterUpper(head[0]) &&
            !kojoRules.HooksByDirectiveOrAlias.ContainsKey(head) &&
            !(catalog?.HookAttributeAliases.ContainsKey(head) ?? false))
        {
            return false;
        }

        return true;
    }

    private static bool TryParseKojoHeader(
        string trimmed,
        EraKojoCatalog kojoRules,
        out string name,
        out List<string> parameters,
        out List<ErkVisualAttribute> inlineAttrs)
    {
        name = "";
        parameters = [];
        inlineAttrs = [];
        if (!kojoRules.TryStripDirective(trimmed, EraKojoDirectiveKind.SectionHeader, out string rest))
        {
            return false;
        }
        int attrStart = rest.IndexOf('@');
        if (attrStart >= 0)
        {
            inlineAttrs = ParseAttributeLine(rest[attrStart..].Trim());
            rest = rest[..attrStart].Trim();
        }

        int lp = rest.IndexOf('(');
        if (lp >= 0 && rest.EndsWith(')'))
        {
            name = rest[..lp].Trim();
            string paramText = rest[(lp + 1)..^1].Trim();
            if (!string.IsNullOrEmpty(paramText))
            {
                parameters = paramText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            }
        }
        else
        {
            name = rest;
        }

        return !string.IsNullOrWhiteSpace(name);
    }

    private static List<ErkVisualAttribute> ParseAttributeLine(string trimmed)
    {
        var list = new List<ErkVisualAttribute>();
        if (!trimmed.StartsWith('@')) return list;

        int pos = 0;
        while (pos < trimmed.Length)
        {
            while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos])) pos++;
            if (pos >= trimmed.Length || trimmed[pos] != '@') break;
            pos++; // 跳过 '@'

            int nameStart = pos;
            while (pos < trimmed.Length && (trimmed[pos] == '_' || char.IsLetterOrDigit(trimmed[pos]))) pos++;
            if (pos == nameStart) break;
            string name = trimmed[nameStart..pos];

            var attr = new ErkVisualAttribute { Name = name };
            if (pos < trimmed.Length && trimmed[pos] == '(')
            {
                int depth = 0;
                bool inStr = false;
                int close = -1;
                for (int i = pos; i < trimmed.Length; i++)
                {
                    char c = trimmed[i];
                    if (c == '"' && (i == 0 || trimmed[i - 1] != '\\')) inStr = !inStr;
                    if (inStr) continue;
                    if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0) { close = i; break; }
                    }
                }

                if (close > pos)
                {
                    string argsText = trimmed[(pos + 1)..close].Trim();
                    foreach (string arg in SplitTopLevel(argsText, ','))
                    {
                        int colon = arg.IndexOf(':');
                        if (colon > 0 && !arg[..colon].Contains('"'))
                        {
                            attr.Arguments.Add(new ErkVisualAttributeArg
                            {
                                Name = arg[..colon].Trim(),
                                Value = arg[(colon + 1)..].Trim(),
                            });
                        }
                        else if (!string.IsNullOrWhiteSpace(arg))
                        {
                            attr.Arguments.Add(new ErkVisualAttributeArg { Value = arg.Trim() });
                        }
                    }

                    pos = close + 1;
                }
            }

            list.Add(attr);
        }

        return list;
    }

    private static List<string> SplitTopLevel(string input, char sep)
    {
        var result = new List<string>();
        int depth = 0;
        bool inStr = false;
        int start = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && (i == 0 || input[i - 1] != '\\')) inStr = !inStr;
            else if (!inStr)
            {
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                else if (c == sep && depth == 0)
                {
                    result.Add(input[start..i]);
                    start = i + 1;
                }
            }
        }

        if (start <= input.Length) result.Add(input[start..]);
        return result;
    }

    private static int CountBraceDelta(string text)
    {
        int d = 0;
        bool inStr = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"' && (i == 0 || text[i - 1] != '\\')) inStr = !inStr;
            else if (!inStr)
            {
                if (c == '{') d++;
                else if (c == '}') d--;
            }
        }

        return d;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
}
