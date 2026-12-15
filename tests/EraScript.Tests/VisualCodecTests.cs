using EraScript.Semantics;
using EraScript.Visual;
using Xunit;

namespace EraScript.Tests;

public sealed class VisualCodecTests
{
    [Fact]
    public void ErkVisualCodec_RoundTripsSource_BuildsFlowGraph_And_ComputesStageSnapshot()
    {
        var catalog = HostTypeCatalog.CreateDefault();
        catalog.AddTalents("barista_ace");
        catalog.RegisterGlobal("bgm", new FunctionType([("track", EraType.String, false)], EraType.Void));
        if (catalog.NamedTypes.TryGetValue("Chara", out var charaType))
        {
            catalog.RegisterGlobal("aria", charaType);
            catalog.RegisterGlobal("leo", charaType);
        }

        const string source = """
            // 晨间开店口上
            @TALK(PRIORITY: 250, ONCE: true)
            @KOJO morning_opening
                @DO trans("fade", { time: 1.2, bg: "starlight_counter", clear_chars: true })
                @DO bgm("morning_bossa")
                风铃轻轻晃动，柔和的晨光洒在木质吧台上。
                aria.surprised: 欢迎光临！[WAIT 0.25]今天起得真早呢，{player}。
                @IF aria.talents.barista_ace
                    .happy: 今天由首席咖啡师亲自为你手冲哦。
                @ELSE
                    .normal: 我来为你准备今天的招牌咖啡。
                @CHOICE "latte" 点一杯焦糖拿铁
                    aria.smile: 好的，立刻为你拉花！
                    @DO aria.favor += 8
                @CHOICE "special" 尝试隐藏的星尘手冲 [LOCK: aria.favor < 30, REASON: "需要好感 >= 30"]
                    aria.excited: 居然点名星尘手冲，眼光真好！
                @RETURN true
            """;

        var doc = ErkVisualCodec.FromSource(source, "kojo/aria/opening.erk", catalog);
        Assert.Equal("aria", doc.BoundCharacter);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        Assert.Single(doc.Sections);
        var sec = doc.Sections[0];
        Assert.Equal("morning_opening", sec.Name);
        Assert.Equal("TALK", sec.Attributes[0].Name);

        // 验证流程图节点与分支连线
        Assert.Contains(doc.FlowGraph.Nodes, n => n.Kind == "section" && n.Title == "@KOJO morning_opening");
        Assert.Contains(doc.FlowGraph.Nodes, n => n.Kind == "condition");
        Assert.Contains(doc.FlowGraph.Nodes, n => n.Kind == "choice");
        Assert.Contains(doc.FlowGraph.Edges, e => e.Kind == "choice");

        // 验证 WebGAL 风格任意行舞台快照推演
        var choiceBlock = sec.Blocks.Single(b => b.Kind == "choice_group");
        var snapAtChoice = ErkVisualCodec.BuildStageSnapshot(
            doc,
            choiceBlock.Id,
            new Dictionary<string, string> { ["aria"] = "艾莉娅" });
        Assert.Equal("starlight_counter", snapAtChoice.Background);
        Assert.Equal("morning_bossa", snapAtChoice.Bgm);
        Assert.Equal(2, snapAtChoice.ActiveChoices.Count);
        Assert.Equal("需要好感 >= 30", snapAtChoice.ActiveChoices[1].Reason);
        Assert.Contains(snapAtChoice.CharactersOnStage, c => c.Key == "aria" && c.DisplayName == "艾莉娅");

        // 修改可视化块并反向序列化回 .erk，验证无损往返且编译 0 错误！
        var dlg = sec.Blocks.First(b => b.Kind == "dialogue");
        dlg.Expression = "blush";
        dlg.Text = "早安，{player}！咖啡已经煮好了。";

        string regenerated = ErkVisualCodec.ToSource(doc);
        Assert.Contains("@TALK(PRIORITY: 250, ONCE: true)", regenerated);
        Assert.Contains("@KOJO morning_opening", regenerated);
        Assert.Contains("aria.blush: 早安，{player}！咖啡已经煮好了。", regenerated);
        Assert.Contains("@CHOICE \"special\" 尝试隐藏的星尘手冲 [LOCK: aria.favor < 30, REASON: \"需要好感 >= 30\"]", regenerated);

        var reparsed = ErkVisualCodec.FromSource(regenerated, "kojo/aria/opening.erk", catalog);
        Assert.DoesNotContain(reparsed.Diagnostics, d => d.Severity == "Error");
        Assert.Equal("blush", reparsed.Sections[0].Blocks.First(b => b.Kind == "dialogue").Expression);
    }

    [Fact]
    public void ErcVisualCodec_RoundTripsCharacterSheet_And_UpdatesTraits()
    {
        const string ercSource = """
            // 角色档案
            includes("../base_defaults.erc")

            chara("aria")
                set_id(1001)
                set_name("艾莉娅")
                set_call_name("艾莉娅")
                set_bio("星光咖啡馆的首席咖啡师。")
                add_talents("gentle", "cheerful")
                set_favor(45)
            """;

        var doc = ErcVisualCodec.FromSource(ercSource, "data/chara/aria.erc");
        Assert.DoesNotContain(doc.Diagnostics, d => d.Severity == "Error");
        Assert.Equal(["../base_defaults.erc"], doc.Includes);
        var chara = Assert.Single(doc.Blocks);
        Assert.Equal("chara", chara.Kind);
        Assert.Equal("aria", chara.Key);

        // 模拟在可视化表单中修改好感并勾选新素質
        var favorField = chara.Fields.Single(f => f.Key == "favor");
        favorField.NumberValue = 80;
        var talentsField = chara.Fields.Single(f => f.Key == "add_talents");
        talentsField.ArrayValues!.Add("lover");

        string regenerated = ErcVisualCodec.ToSource(doc);
        Assert.Contains("includes(\"../base_defaults.erc\")", regenerated);
        Assert.Contains("chara(\"aria\")", regenerated);
        Assert.Contains("set_favor(80)", regenerated);
        Assert.Contains("\"lover\"", regenerated);

        var reparsed = ErcVisualCodec.FromSource(regenerated, "data/chara/aria.erc");
        Assert.DoesNotContain(reparsed.Diagnostics, d => d.Severity == "Error");
        Assert.Equal(80, reparsed.Blocks[0].Fields.Single(f => f.Key == "favor").NumberValue);
        Assert.Contains("lover", reparsed.Blocks[0].Fields.Single(f => f.Key == "add_talents").ArrayValues!);
    }
}
