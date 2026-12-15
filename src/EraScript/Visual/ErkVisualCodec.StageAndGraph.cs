using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Parsing;
using DialogueCue = EraScript.Parsing.ErkKojoParser.DialogueCue;
namespace EraScript.Visual;

public static partial class ErkVisualCodec
{
    private static DialogueCue Voice(ErkVisualBlock block, DialogueCue? parent, ErkVisualDocument doc) =>
        new DialogueCue(block.Speaker ?? "", block.Expression ?? "").Resolve(parent, doc.BoundCharacter ?? "self", doc.SpeakerAliases, doc.AliasExpressions);

    public static VisualFlowGraph BuildFlowGraph(ErkVisualDocument doc)
    {
        var graph = new VisualFlowGraph();
        int nodeSeq = 0;
        int rowCursor = 0;
        var rules = doc.SourceCatalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var jumps = new List<(string Node, string Target)>();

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
            int col,
            DialogueCue? speaker = null)
        {
            var tails = incoming;
            foreach (var blk in blocks)
            {
                switch (blk.Kind)
                {
                    case "comment":
                        continue;

                    case "label":
                    {
                        string id = AddNode("label", "#" + blk.Text, "", blk.Id, null, null, blk.Line, col, rowCursor++);
                        labels[blk.Text ?? ""] = id;
                        ConnectAll(graph, tails, id);
                        tails = [(id, null, "next")];
                        break;
                    }

                    case "speaker":
                        tails = BuildChain(blk.Body ?? [], tails, col, Voice(blk, speaker, doc));
                        break;

                    case "dialogue":
                    {
                        var (sp, expr) = Voice(blk, speaker, doc);
                        string nid = AddNode("dialogue", $"{sp}({expr})", Truncate(KojoTextTemplate.Preview(blk.Text ?? "", doc.Texts), 26), blk.Id, sp, expr, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [(nid, null, "next")];
                        break;
                    }

                    case "narration":
                    {
                        string nid = AddNode("narration", "旁白", Truncate(KojoTextTemplate.Preview(ErkKojoParser.NarrationText(blk.Text ?? ""), doc.Texts), 26), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [(nid, null, "next")];
                        break;
                    }

                    case "action":
                    case "action_block":
                    {
                        string code = blk.Code ?? "";
                        bool jump = rules.TryStripDirective(code, EraKojoDirectiveKind.SectionJump, out string target);
                        string nid = AddNode("action", jump ? "@JUMP" : "演出", Truncate(code.Replace('\n', ' '), 26),
                            blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        if (jump && target.StartsWith('#')) jumps.Add((nid, target[1..]));
                        tails = jump ? [] : [(nid, null, "next")];
                        break;
                    }

                    case "return":
                    {
                        string nid = AddNode("return", "@RETURN", string.IsNullOrWhiteSpace(blk.Code) ? "结束段落" : blk.Code!, blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, nid);
                        tails = [];
                        break;
                    }

                    case "while" when blk.Branches is [var loop]:
                    {
                        string id = AddNode("while", "@WHILE 循环", Truncate(loop.Condition ?? "", 26),
                            blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, id);
                        var returns = BuildChain(loop.Blocks, [(id, "满足", "true")], col, speaker);
                        ConnectAll(graph, returns, id);
                        tails = [(id, "不满足", "false")];
                        break;
                    }

                    case "random":
                    case "condition":
                    {
                        var branches = blk.Branches ?? [];
                        bool random = blk.Kind == "random";
                        string condTitle = random ? $"{branches.Count} 项" : branches.FirstOrDefault()?.Condition ?? "条件判断";
                        string condId = AddNode(blk.Kind, random ? "@RANDOM 随机池" : "@IF 条件分支", Truncate(condTitle, 26), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, condId);

                        var nextTails = new List<(string, string?, string)>();
                        bool hasElse = false;
                        for (int bi = 0; bi < branches.Count; bi++)
                        {
                            var br = branches[bi];
                            bool isElse = !random && string.IsNullOrWhiteSpace(br.Condition);
                            if (isElse) hasElse = true;
                            string edgeLabel = random ? $"#{bi + 1} {br.CaseHeader}".TrimEnd() :
                                isElse ? "@ELSE" : (bi == 0 ? $"@IF {Truncate(br.Condition!, 18)}" : $"@ELSEIF {Truncate(br.Condition!, 16)}");
                            int branchCol = col + bi;
                            if (br.Blocks.Count == 0)
                            {
                                nextTails.Add((condId, edgeLabel, isElse ? "false" : "true"));
                            }
                            else
                            {
                                var branchTails = BuildChain(br.Blocks, [(condId, edgeLabel, isElse ? "false" : "true")], branchCol, speaker);
                                nextTails.AddRange(branchTails);
                            }
                        }

                        if (!hasElse && !random)
                        {
                            nextTails.Add((condId, "不满足", "false"));
                        }

                        tails = nextTails;
                        break;
                    }

                    case "choice_group":
                    {
                        var choices = blk.Choices ?? [];
                        string hubId = AddNode("choice", $"@CHOICE 选项 ({choices.Count})", string.Join(" / ", choices.Select(c => Truncate(KojoTextTemplate.Preview(c.Label, doc.Texts), 10))), blk.Id, null, null, blk.Line, col, rowCursor++);
                        ConnectAll(graph, tails, hubId);

                        var nextTails = new List<(string, string?, string)>();
                        for (int ci = 0; ci < choices.Count; ci++)
                        {
                            var ch = choices[ci];
                            string label = KojoTextTemplate.Preview(ch.Label, doc.Texts);
                            if (!string.IsNullOrWhiteSpace(ch.ChoiceId)) label += $" [{ch.ChoiceId}]";
                            if (ch.Blocks.Count == 0)
                            {
                                nextTails.Add((hubId, Truncate(label, 20), "choice"));
                            }
                            else
                            {
                                var chTails = BuildChain(ch.Blocks, [(hubId, Truncate(label, 20), "choice")], col + ci, speaker);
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
            string startId = AddNode("section", sec.Header + sec.Name, attrSummary, sec.Id, doc.BoundCharacter, null, sec.StartLine, 0, rowCursor++);
            BuildChain(sec.Blocks, [(startId, null, "next")], 0);
            foreach (var (node, target) in jumps)
                if (labels.TryGetValue(target, out string? id)) ConnectAll(graph, [(node, "#" + target, "jump")], id);
            labels.Clear();
            jumps.Clear();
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

        string Present(string text, int line)
        {
            var rules = doc.SourceCatalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
            return EraInlineAction.Project(KojoTextTemplate.Preview(text, doc.Texts), rules, (code, _) =>
                ApplyStageAction(doc, new ErkVisualBlock { Code = code, Line = line }, snap, stageChars, ResolveDisplayName), afterClearOnly: true);
        }

        void WalkBlocks(List<ErkVisualBlock> blocks, string sectionName, DialogueCue? speaker = null)
        {
            foreach (var blk in blocks)
            {
                if (reached) return;

                if (blk.Kind is "action" or "action_block")
                {
                    ApplyStageAction(doc, blk, snap, stageChars, ResolveDisplayName);
                }
                else if (blk.Kind == "speaker")
                {
                    WalkBlocks(blk.Body ?? [], sectionName, Voice(blk, speaker, doc));
                    if (reached) return;
                }
                else if (blk.Kind == "dialogue")
                {
                    var (spKey, expr) = Voice(blk, speaker, doc);
                    foreach (var c in stageChars.Values) c.IsSpeaking = false;
                    string[] speakers = spKey.Split(',');
                    foreach (string actor in speakers)
                    {
                        stageChars[actor] = new StageCharacterState
                        {
                            Key = actor,
                            Position = stageChars.GetValueOrDefault(actor)?.Position,
                            Appearance = stageChars.GetValueOrDefault(actor)?.Appearance ?? "default",
                            DisplayName = ResolveDisplayName(actor),
                            Expression = expr,
                            IsSpeaking = true,
                        };
                    }

                    snap.SectionName = sectionName;
                    snap.ActiveBlockId = blk.Id;
                    snap.Line = blk.Line;
                    snap.SpeakerKey = spKey;
                    snap.SpeakerName = ErkKojoParser.PreviewDisplayName(blk.DialogueOptions)
                        ?? string.Join("、", speakers.Select(ResolveDisplayName));
                    snap.Expression = expr;
                    snap.Text = Present(blk.Text ?? "", blk.Line);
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
                    snap.Text = Present(ErkKojoParser.NarrationText(blk.Text ?? ""), blk.Line);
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
                        Label = KojoTextTemplate.Preview(c.Label, doc.Texts),
                        WhenExpr = c.When,
                        LockExpr = c.Lock,
                        Reason = c.Reason is null ? null : KojoTextTemplate.Preview(c.Reason, doc.Texts),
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
                if (blk.Kind is "condition" or "random" or "while" && blk.Branches is not null)
                {
                    foreach (var br in blk.Branches)
                    {
                        if (!string.IsNullOrWhiteSpace(targetBlockId) && ContainsBlockId(br.Blocks, targetBlockId))
                        {
                            WalkBlocks(br.Blocks, sectionName, speaker);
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
                            WalkBlocks(ch.Blocks, sectionName, speaker);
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
            if (b.Body is not null && FindFirstPreviewableBlockId(b.Body) is { } first) return first;
            if (b.Kind is "dialogue" or "narration" or "choice_group") return b.Id;
        }

        return blocks.FirstOrDefault()?.Id;
    }

    private static bool ContainsBlockId(List<ErkVisualBlock> blocks, string targetId)
    {
        foreach (var b in blocks)
        {
            if (b.Id == targetId) return true;
            if (b.Body is not null && ContainsBlockId(b.Body, targetId)) return true;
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
