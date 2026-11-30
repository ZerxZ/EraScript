using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

namespace EraScript.Visual;

/// <summary>
/// <c>.erk</c> 现代文本优先口上的双向可视化编解码器（WebGAL Terre 积木块 ↔ 源码无损互转 +
/// Konado/VoidNovelEngine 分支流程图投影 + YukimiScript 风格任意行舞台状态快照推演）。
/// </summary>
public static partial class ErkVisualCodec
{
    private readonly record struct SrcLine(int LineNumber, int Indent, string Raw, string Trimmed);

    public static ErkVisualDocument FromSource(string source, string filePath, HostTypeCatalog? catalog = null)
    {
        var doc = new ErkVisualDocument
        {
            FilePath = filePath.Replace('\\', '/'),
            BoundCharacter = EraFileKindExtensions.InferKojoCharacterKey(filePath),
        };

        var lines = SplitLines(source);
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

            if (cur.Indent == 0 && cur.Trimmed.StartsWith("@IMPORT ", StringComparison.Ordinal))
            {
                doc.Imports.Add(cur.Trimmed);
                idx++;
                continue;
            }

            if (cur.Indent == 0 && IsVisualAttributeLine(cur.Trimmed))
            {
                pendingAttrs.AddRange(ParseAttributeLine(cur.Trimmed));
                idx++;
                continue;
            }

            if (TryParseKojoHeader(cur.Trimmed, out var secName, out var secParams, out var inlineAttrs))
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

                section.Blocks = ParseBlockList(lines, ref idx, minIndent: 1, NextId);
                doc.Sections.Add(section);
                continue;
            }

            idx++;
        }

        // 复用真实 EraCompiler 获取 100% 精准的编译诊断与 ParaTranz 词条数
        var compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        var compiled = compiler.Compile(source, filePath, useCache: false);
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

    public static VisualFlowGraph BuildFlowGraph(ErkVisualDocument doc)
    {
        var graph = new VisualFlowGraph();
        int nodeSeq = 0;
        int rowCursor = 0;

        string AddNode(string kind, string title, string subtitle, string? blockId, string? speaker, string? expr, int line, int col, int row)
        {
            string id = $"n_{++nodeSeq}";
            graph.Nodes.Add(new VisualFlowNode
            {
                Id = id,
                BlockId = blockId,
                Kind = kind,
                Title = title,
                Subtitle = subtitle,
                Speaker = speaker,
                Expression = expr,
                Line = line,
                Column = col,
                Row = row,
            });
            return id;
        }

        List<(string NodeId, string? Label, string Kind)> BuildChain(
            List<ErkVisualBlock> blocks,
            List<(string NodeId, string? Label, string Kind)> incoming,
            int col)
        {
            var tails = incoming;
            foreach (var blk in blocks)
            {
                switch (blk.Kind)
                {
                    case "comment":
                        continue;

                    case "dialogue":
                    {
                        string sp = string.IsNullOrWhiteSpace(blk.Speaker) ? (doc.BoundCharacter ?? "self") : blk.Speaker!;
                        string expr = string.IsNullOrWhiteSpace(blk.Expression) ? "normal" : blk.Expression!;
                        string nid = AddNode("dialogue", $"{sp}({expr})", Truncate(blk.Text ?? "", 26), blk.Id, sp, expr, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [(nid, null, "next")];
                        break;
                    }

                    case "narration":
                    {
                        string nid = AddNode("narration", "旁白", Truncate(blk.Text ?? "", 26), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [(nid, null, "next")];
                        break;
                    }

                    case "action":
                    case "action_block":
                    {
                        string nid = AddNode("action", "@DO 动作", Truncate((blk.Code ?? "").Replace('\n', ' '), 26), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [(nid, null, "next")];
                        break;
                    }

                    case "return":
                    {
                        string nid = AddNode("return", "@RETURN", string.IsNullOrWhiteSpace(blk.Code) ? "结束段落" : blk.Code!, blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [];
                        break;
                    }

                    case "condition":
                    {
                        var branches = blk.Branches ?? [];
                        string condTitle = branches.FirstOrDefault()?.Condition ?? "条件判断";
                        string condId = AddNode("condition", "@IF 条件分支", Truncate(condTitle, 26), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, condId);

                        var nextTails = new List<(string, string?, string)>();
                        bool hasElse = false;
                        for (int bi = 0; bi < branches.Count; bi++)
                        {
                            var br = branches[bi];
                            bool isElse = string.IsNullOrWhiteSpace(br.Condition);
                            if (isElse) hasElse = true;
                            string edgeLabel = isElse ? "@ELSE" : (bi == 0 ? $"@IF {Truncate(br.Condition!, 18)}" : $"@ELSEIF {Truncate(br.Condition!, 16)}");
                            int branchCol = col + bi;
                            if (br.Blocks.Count == 0)
                            {
                                nextTails.Add((condId, edgeLabel, isElse ? "false" : "true"));
                            }
                            else
                            {
                                var branchTails = BuildChain(br.Blocks, [(condId, edgeLabel, isElse ? "false" : "true")], branchCol);
                                nextTails.AddRange(branchTails);
                            }
                        }

                        if (!hasElse)
                        {
                            nextTails.Add((condId, "不满足", "false"));
                        }

                        tails = nextTails;
                        break;
                    }

                    case "choice_group":
                    {
                        var choices = blk.Choices ?? [];
                        string hubId = AddNode("choice", $"@CHOICE 选项 ({choices.Count})", string.Join(" / ", choices.Select(c => Truncate(c.Label, 10))), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, hubId);

                        var nextTails = new List<(string, string?, string)>();
                        for (int ci = 0; ci < choices.Count; ci++)
                        {
                            var ch = choices[ci];
                            string label = string.IsNullOrWhiteSpace(ch.ChoiceId) ? ch.Label : $"{ch.Label} [{ch.ChoiceId}]";
                            if (ch.Blocks.Count == 0)
                            {
                                nextTails.Add((hubId, Truncate(label, 20), "choice"));
                            }
                            else
                            {
                                var chTails = BuildChain(ch.Blocks, [(hubId, Truncate(label, 20), "choice")], col + ci);
                                nextTails.AddRange(chTails);
                            }
                        }

                        tails = nextTails;
                        break;
                    }
                }
            }

            return tails;
        }

        foreach (var sec in doc.Sections)
        {
            string attrSummary = sec.Attributes.Count > 0
                ? string.Join(" ", sec.Attributes.Select(a => $"@{a.Name}"))
                : "@KOJO";
            string startId = AddNode("section", $"@KOJO {sec.Name}", attrSummary, sec.Id, doc.BoundCharacter, null, sec.StartLine, 0, rowCursor++);
            BuildChain(sec.Blocks, [(startId, null, "next")], 0);
            rowCursor++;
        }

        return graph;
    }

    public static ErkStageSnapshot BuildStageSnapshot(
        ErkVisualDocument doc,
        string? targetBlockId,
        IReadOnlyDictionary<string, string>? charaDisplayNames = null)
    {
        var snap = new ErkStageSnapshot
        {
            Background = "default_stage",
            CameraZoom = 1.0,
        };

        var stageChars = new Dictionary<string, StageCharacterState>(StringComparer.OrdinalIgnoreCase);
        bool reached = false;

        string ResolveDisplayName(string key) =>
            charaDisplayNames is not null && charaDisplayNames.TryGetValue(key, out var display) && !string.IsNullOrWhiteSpace(display)
                ? display
                : key;

        void ApplyAction(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            snap.ActionLog.Add(code.Trim());

            var bgMatch = BgArgRegex().Match(code);
            if (bgMatch.Success) snap.Background = bgMatch.Groups["val"].Value;

            var transMatch = TransCallRegex().Match(code);
            if (transMatch.Success) snap.Transition = transMatch.Groups["val"].Value;

            if (code.Contains("clear_chars", StringComparison.OrdinalIgnoreCase) && code.Contains("true", StringComparison.OrdinalIgnoreCase))
            {
                stageChars.Clear();
            }

            var bgmMatch = BgmCallRegex().Match(code);
            if (bgmMatch.Success) snap.Bgm = bgmMatch.Groups["val"].Value;

            var zoomMatch = ZoomCallRegex().Match(code);
            if (zoomMatch.Success && double.TryParse(zoomMatch.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double zoom))
            {
                snap.CameraZoom = zoom;
            }
        }

        void WalkBlocks(List<ErkVisualBlock> blocks, string sectionName)
        {
            foreach (var blk in blocks)
            {
                if (reached) return;

                if (blk.Kind is "action" or "action_block")
                {
                    ApplyAction(blk.Code ?? "");
                }
                else if (blk.Kind == "dialogue")
                {
                    string spKey = string.IsNullOrWhiteSpace(blk.Speaker) ? (doc.BoundCharacter ?? "self") : blk.Speaker!;
                    string expr = string.IsNullOrWhiteSpace(blk.Expression) ? "normal" : blk.Expression!;
                    foreach (var c in stageChars.Values) c.IsSpeaking = false;
                    stageChars[spKey] = new StageCharacterState
                    {
                        Key = spKey,
                        DisplayName = ResolveDisplayName(spKey),
                        Expression = expr,
                        IsSpeaking = true,
                    };

                    snap.SectionName = sectionName;
                    snap.ActiveBlockId = blk.Id;
                    snap.Line = blk.Line;
                    snap.SpeakerKey = spKey;
                    snap.SpeakerName = ResolveDisplayName(spKey);
                    snap.Expression = expr;
                    snap.Text = blk.Text ?? "";
                    snap.IsNarration = false;
                    snap.ActiveChoices.Clear();
                }
                else if (blk.Kind == "narration")
                {
                    foreach (var c in stageChars.Values) c.IsSpeaking = false;
                    snap.SectionName = sectionName;
                    snap.ActiveBlockId = blk.Id;
                    snap.Line = blk.Line;
                    snap.SpeakerKey = null;
                    snap.SpeakerName = null;
                    snap.Expression = null;
                    snap.Text = blk.Text ?? "";
                    snap.IsNarration = true;
                    snap.ActiveChoices.Clear();
                }
                else if (blk.Kind == "choice_group")
                {
                    snap.SectionName = sectionName;
                    snap.ActiveBlockId = blk.Id;
                    snap.Line = blk.Line;
                    snap.ActiveChoices = (blk.Choices ?? []).Select(c => new StageChoicePreview
                    {
                        ChoiceId = c.ChoiceId,
                        Label = c.Label,
                        WhenExpr = c.When,
                        LockExpr = c.Lock,
                        Reason = c.Reason,
                        FirstBlockId = c.Blocks.FirstOrDefault()?.Id,
                    }).ToList();
                }

                if (!string.IsNullOrWhiteSpace(targetBlockId) && blk.Id == targetBlockId)
                {
                    snap.ActiveBlockId = blk.Id;
                    snap.Line = blk.Line;
                    snap.SectionName = sectionName;
                    reached = true;
                    return;
                }

                // 若目标位于某个条件或选项分支内部，递归进入包含目标的那条分支
                if (blk.Kind == "condition" && blk.Branches is not null)
                {
                    foreach (var br in blk.Branches)
                    {
                        if (!string.IsNullOrWhiteSpace(targetBlockId) && ContainsBlockId(br.Blocks, targetBlockId))
                        {
                            WalkBlocks(br.Blocks, sectionName);
                            if (reached) return;
                        }
                    }
                }
                else if (blk.Kind == "choice_group" && blk.Choices is not null)
                {
                    foreach (var ch in blk.Choices)
                    {
                        if (!string.IsNullOrWhiteSpace(targetBlockId) && ContainsBlockId(ch.Blocks, targetBlockId))
                        {
                            snap.ActiveChoices.Clear();
                            WalkBlocks(ch.Blocks, sectionName);
                            if (reached) return;
                        }
                    }
                }
            }
        }

        foreach (var sec in doc.Sections)
        {
            if (string.IsNullOrWhiteSpace(targetBlockId))
            {
                // 默认预览第一个段落的第一条可见台词/旁白
                string? firstVisible = FindFirstPreviewableBlockId(sec.Blocks);
                targetBlockId = firstVisible ?? sec.Id;
            }

            if (sec.Id == targetBlockId)
            {
                snap.ActiveBlockId = sec.Id;
                snap.SectionName = sec.Name;
                snap.Line = sec.StartLine;
                break;
            }

            if (ContainsBlockId(sec.Blocks, targetBlockId))
            {
                WalkBlocks(sec.Blocks, sec.Name);
                break;
            }
        }

        snap.CharactersOnStage = stageChars.Values.ToList();
        return snap;
    }

    private static string? FindFirstPreviewableBlockId(List<ErkVisualBlock> blocks)
    {
        foreach (var b in blocks)
        {
            if (b.Kind is "dialogue" or "narration" or "choice_group") return b.Id;
        }

        return blocks.FirstOrDefault()?.Id;
    }

    private static bool ContainsBlockId(List<ErkVisualBlock> blocks, string targetId)
    {
        foreach (var b in blocks)
        {
            if (b.Id == targetId) return true;
            if (b.Branches is not null && b.Branches.Any(br => ContainsBlockId(br.Blocks, targetId))) return true;
            if (b.Choices is not null && b.Choices.Any(ch => ContainsBlockId(ch.Blocks, targetId))) return true;
        }

        return false;
    }

    private static void ConnectAll(VisualFlowGraph graph, List<(string NodeId, string? Label, string Kind)> incoming, string toId)
    {
        foreach (var (fromId, label, kind) in incoming)
        {
            graph.Edges.Add(new VisualFlowEdge { From = fromId, To = toId, Label = label, Kind = kind });
        }
    }

    private static List<ErkVisualBlock> ParseBlockList(List<SrcLine> lines, ref int idx, int minIndent, Func<string, string> nextId)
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
            if (cur.Trimmed == "@ELSE" ||
                cur.Trimmed.StartsWith("@ELSEIF ", StringComparison.Ordinal) ||
                cur.Trimmed.StartsWith("@ELSE IF ", StringComparison.Ordinal))
            {
                break;
            }

            // @IF / @ELSEIF / @ELSE 条件块
            if (cur.Trimmed.StartsWith("@IF ", StringComparison.Ordinal))
            {
                int condIndent = cur.Indent;
                var condBlock = new ErkVisualBlock
                {
                    Id = nextId("if"),
                    Kind = "condition",
                    Line = cur.LineNumber,
                    Branches = [],
                };

                condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, cur.Trimmed[4..].Trim(), cur.LineNumber, nextId));

                while (idx < lines.Count)
                {
                    int peek = SkipBlanks(lines, idx);
                    if (peek >= lines.Count || lines[peek].Indent != condIndent) break;
                    string t = lines[peek].Trimmed;
                    if (t.StartsWith("@ELSEIF ", StringComparison.Ordinal))
                    {
                        idx = peek;
                        condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, t[8..].Trim(), lines[peek].LineNumber, nextId));
                    }
                    else if (t.StartsWith("@ELSE IF ", StringComparison.Ordinal))
                    {
                        idx = peek;
                        condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, t[9..].Trim(), lines[peek].LineNumber, nextId));
                    }
                    else if (t == "@ELSE")
                    {
                        idx = peek;
                        condBlock.Branches.Add(ParseConditionBranch(lines, ref idx, condIndent, null, lines[peek].LineNumber, nextId));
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
            if (IsChoiceLine(cur.Trimmed))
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
                    if (peek >= lines.Count || lines[peek].Indent != choiceIndent || !IsChoiceLine(lines[peek].Trimmed)) break;

                    idx = peek;
                    var cLine = lines[idx];
                    var item = ParseChoiceHeader(cLine.Trimmed, cLine.LineNumber, nextId("ch"));
                    idx++;
                    item.Blocks = ParseBlockList(lines, ref idx, choiceIndent + 1, nextId);
                    group.Choices.Add(item);
                }

                blocks.Add(group);
                continue;
            }

            // @DO { ... } 多行代码块
            if (cur.Trimmed == "@DO {" || (cur.Trimmed.StartsWith("@DO {", StringComparison.Ordinal) && !cur.Trimmed.EndsWith('}')))
            {
                int startLine = cur.LineNumber;
                var sb = new StringBuilder();
                int depth = CountBraceDelta(cur.Trimmed);
                string firstRest = cur.Trimmed[5..].Trim();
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

            // @DO 单行动作
            if (cur.Trimmed.StartsWith("@DO ", StringComparison.Ordinal))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("act"),
                    Kind = "action",
                    Line = cur.LineNumber,
                    Code = cur.Trimmed[4..].Trim(),
                });
                idx++;
                continue;
            }

            // @RETURN
            if (cur.Trimmed == "@RETURN" || cur.Trimmed.StartsWith("@RETURN ", StringComparison.Ordinal))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("ret"),
                    Kind = "return",
                    Line = cur.LineNumber,
                    Code = cur.Trimmed.Length > 7 ? cur.Trimmed[7..].Trim() : "",
                });
                idx++;
                continue;
            }

            // 对话行：alice(smile): 台词 / (smile): 台词 / alice: 台词
            if (TryParseDialogueLine(cur.Trimmed, out var speaker, out var expr, out var text))
            {
                blocks.Add(new ErkVisualBlock
                {
                    Id = nextId("dlg"),
                    Kind = "dialogue",
                    Line = cur.LineNumber,
                    Speaker = speaker,
                    Expression = expr,
                    Text = text,
                });
                idx++;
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
        List<SrcLine> lines,
        ref int idx,
        int branchIndent,
        string? condition,
        int lineNumber,
        Func<string, string> nextId)
    {
        idx++;
        var body = ParseBlockList(lines, ref idx, branchIndent + 1, nextId);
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

                case "dialogue":
                {
                    string sp = blk.Speaker ?? "";
                    string expr = blk.Expression ?? "";
                    if (!string.IsNullOrWhiteSpace(sp) && !string.IsNullOrWhiteSpace(expr))
                        sb.Append(indent).Append(sp).Append('(').Append(expr).Append("): ").AppendLine(blk.Text ?? "");
                    else if (!string.IsNullOrWhiteSpace(expr))
                        sb.Append(indent).Append('(').Append(expr).Append("): ").AppendLine(blk.Text ?? "");
                    else if (!string.IsNullOrWhiteSpace(sp))
                        sb.Append(indent).Append(sp).Append(": ").AppendLine(blk.Text ?? "");
                    else
                        sb.Append(indent).AppendLine(blk.Text ?? "");
                    break;
                }

                case "action":
                    sb.Append(indent).Append("@DO ").AppendLine((blk.Code ?? "").Trim());
                    break;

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

    private static List<SrcLine> SplitLines(string source)
    {
        var rawLines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var list = new List<SrcLine>(rawLines.Length);
        for (int i = 0; i < rawLines.Length; i++)
        {
            string raw = rawLines[i];
            int indent = 0;
            while (indent < raw.Length && (raw[indent] == ' ' || raw[indent] == '\t'))
            {
                indent += raw[indent] == '\t' ? 4 : 1;
            }

            list.Add(new SrcLine(i + 1, indent, raw, raw.Trim()));
        }

        return list;
    }

    private static int SkipBlanks(List<SrcLine> lines, int idx)
    {
        while (idx < lines.Count && string.IsNullOrWhiteSpace(lines[idx].Trimmed)) idx++;
        return idx;
    }

    private static bool IsChoiceLine(string trimmed) =>
        trimmed.StartsWith("@CHOICE ", StringComparison.Ordinal);

    private static ErkChoiceItem ParseChoiceHeader(string trimmed, int lineNumber, string id)
    {
        string rest = trimmed[8..].Trim();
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
            string inside = rest[(metaOpen + 1)..^1];
            if (inside.Contains("WHEN:", StringComparison.Ordinal) ||
                inside.Contains("LOCK:", StringComparison.Ordinal) ||
                inside.Contains("REASON:", StringComparison.Ordinal))
            {
                rest = rest[..metaOpen].Trim();
                foreach (string part in SplitTopLevel(inside, ','))
                {
                    int colon = part.IndexOf(':');
                    if (colon <= 0) continue;
                    string k = part[..colon].Trim();
                    string v = part[(colon + 1)..].Trim();
                    switch (k)
                    {
                        case "WHEN": whenExpr = v; break;
                        case "LOCK": lockExpr = v; break;
                        case "REASON": reason = v.Trim('"'); break;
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

    private static bool IsVisualAttributeLine(string trimmed)
    {
        if (trimmed.Length < 2 || trimmed[0] != '@' || !char.IsAsciiLetterUpper(trimmed[1])) return false;
        int end = 2;
        while (end < trimmed.Length && (trimmed[end] == '_' || char.IsLetterOrDigit(trimmed[end]))) end++;
        string head = trimmed[1..end];
        if (head is "KOJO" or "IMPORT" or "IF" or "ELSEIF" or "ELSE" or "CHOICE" or "DO" or "RETURN")
        {
            return head == "KOJO" && end < trimmed.Length && trimmed[end] == '(';
        }

        return true;
    }

    private static bool TryParseKojoHeader(
        string trimmed,
        out string name,
        out List<string> parameters,
        out List<ErkVisualAttribute> inlineAttrs)
    {
        name = "";
        parameters = [];
        inlineAttrs = [];
        if (!trimmed.StartsWith("@KOJO ", StringComparison.Ordinal)) return false;

        string rest = trimmed[6..].Trim();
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

    private static bool TryParseDialogueLine(string trimmed, out string speaker, out string expr, out string text)
    {
        speaker = "";
        expr = "";
        text = "";

        var m = DialogueRegex().Match(trimmed);
        if (!m.Success) return false;

        speaker = m.Groups["speaker"].Value;
        expr = m.Groups["expr"].Value;
        text = m.Groups["text"].Value.Trim();
        return !string.IsNullOrEmpty(speaker) || !string.IsNullOrEmpty(expr);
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

    [GeneratedRegex(@"^(?:(?<speaker>[A-Za-z_][A-Za-z0-9_]*)?\s*\((?<expr>[A-Za-z_][A-Za-z0-9_]*)\)|(?<speaker>[A-Za-z_][A-Za-z0-9_]*))\s*[:：]\s*(?<text>.+)$")]
    private static partial Regex DialogueRegex();

    [GeneratedRegex(@"\bbg\s*:\s*""(?<val>[^""]+)""")]
    private static partial Regex BgArgRegex();

    [GeneratedRegex(@"\btrans\s*\(\s*""(?<val>[^""]+)""")]
    private static partial Regex TransCallRegex();

    [GeneratedRegex(@"\bbgm\s*\(\s*""(?<val>[^""]+)""")]
    private static partial Regex BgmCallRegex();

    [GeneratedRegex(@"\bcamera_zoom\s*\(\s*(?<val>[0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex ZoomCallRegex();
}
