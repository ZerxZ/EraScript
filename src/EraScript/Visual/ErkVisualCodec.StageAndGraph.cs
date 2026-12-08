using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.Visual;

public static partial class ErkVisualCodec
{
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

            var bgCallMatch = BgCallRegex().Match(code);
            if (bgCallMatch.Success) snap.Background = bgCallMatch.Groups["val"].Value;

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

}
