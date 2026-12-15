using System.Net;
using System.Text;
using EraScript.Visual;

namespace EraScript.Cli;

/// <summary>从试走器的判定记录生成离线报告。剧本文本只能出现在转义后的文本节点中。</summary>
internal static class PreviewBranches
{
    internal static string Render(ErkRoutePreview route, string file, string? section, int seed)
    {
        string title = Escape(Path.GetFileName(file));
        var page = new StringBuilder(Head);
        int taken = route.Branches.Count(b => b.Outcomes.ContainsKey(ErkBranchOutcome.Taken));
        page.Append($"<title>{title} · 剧本分支</title></head><body><main>")
            .Append($"<header>ERASCRIPT　/　剧本分支 <span>SEED　{seed}</span></header>")
            .Append($"<h1>{title} <small>{Escape(section)}</small></h1>")
            .Append($"<p>本次进入 <strong>{taken} / {route.Branches.Count}</strong> 个分支　·　{route.Lines.Count} 句　·　{route.Stop}</p>");
        if (route.Line != 0)
            page.Append($"<p class=stop>停在 {Escape(route.StopFilePath ?? file)}:{route.Line}　{Escape(route.Detail)}</p>");
        page.Append("<p>按文件和源码顺序排列。缩进表示嵌套，次数包含重复调用。未到达只描述这次试走。</p>")
            .Append("<input id=all type=radio name=view checked><label for=all>全部</label>")
            .Append("<input id=taken type=radio name=view><label for=taken>已进入</label>")
            .Append("<input id=other type=radio name=view><label for=other>尚未进入</label>");
        foreach (var group in route.Branches.GroupBy(b => (b.FilePath, b.Section)))
        {
            page.Append($"<section><h2>{Escape(group.Key.Section)} <small>{Escape(group.Key.FilePath)}</small></h2>");
            foreach (var branch in group) AppendBranch(page, branch);
            page.Append("</section>");
        }
        if (route.Branches.Count == 0) page.Append("<p>剧本中没有条件、选项或随机分支。</p>");
        return page.Append("</main></body></html>").ToString();
    }

    private static void AppendBranch(StringBuilder page, ErkPreviewBranch branch)
    {
        bool taken = branch.Outcomes.ContainsKey(ErkBranchOutcome.Taken);
        page.Append($"<article class={(taken ? "taken" : "other")} style=\"--depth:{branch.Depth}\">")
            .Append($"<small>L{branch.Line}</small><div><b>{Escape(branch.Header)}</b>");
        if (!string.IsNullOrEmpty(branch.Condition)) page.Append($" <code>{Escape(branch.Condition)}</code>");
        if (branch.Lock != null) page.Append($"<div>LOCK　<code>{Escape(branch.Lock)}</code>　{Escape(branch.Reason)}</div>");
        if (branch.FirstLine != null) page.Append($"<div class=line>{Escape(branch.FirstLine)}</div>");
        page.Append("</div><div class=status>");
        if (branch.Outcomes.Count == 0) page.Append("未到达");
        foreach (var (outcome, count) in branch.Outcomes)
        {
            string label = outcome switch
            {
                ErkBranchOutcome.Taken => "已进入",
                ErkBranchOutcome.Rejected => "条件不成立",
                ErkBranchOutcome.Skipped => "未判定",
                ErkBranchOutcome.Hidden => "已隐藏",
                ErkBranchOutcome.Locked => "已锁定",
                ErkBranchOutcome.Available => "候选",
                ErkBranchOutcome.Missed => "未抽中",
                ErkBranchOutcome.InvalidWeight => "权重无效",
                ErkBranchOutcome.Unknown => "无法静态判定",
                _ => outcome.ToString()
            };
            page.Append($"<div class={outcome}>{label} × {count}</div>");
        }
        page.Append("</div></article>");
    }

    private static string Escape(string? text) => WebUtility.HtmlEncode(text ?? "");

    private const string Head = """
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <style>
        body{margin:0;background:#f6f5f0;color:#16363a;font:16px/1.6 system-ui,sans-serif}
        main{max-width:980px;margin:auto;padding:4vw;overflow-wrap:anywhere}
        header{letter-spacing:.08em;font-weight:650;border-block:1px solid #76968f;padding:14px 0}
        header span{float:right}h1{font-size:clamp(28px,5vw,54px);margin:24px 0 0}
        h2{font-size:20px;margin-top:32px}small,.line,.status{color:#51676a;font-size:14px;font-weight:400}
        strong{font-size:22px;color:#07695e}label{cursor:pointer;margin:0 20px 0 5px}input{accent-color:#07695e}
        article{display:grid;grid-template-columns:45px 1fr auto;gap:12px;padding:14px;background:white;
          margin:4px 0 4px min(calc(var(--depth)*24px),24%);border-left:4px solid #bbc9c6}
        article.taken{border-color:#087163;background:#e4f3ea}.Taken{color:#00604f;font-weight:700}
        .Locked,.InvalidWeight,.Unknown,.stop{color:#993e17}code{color:#40597d}
        #taken:checked~section .other,#other:checked~section .taken{display:none}
        #taken:checked~section:not(:has(.taken)),#other:checked~section:not(:has(.other)){display:none}
        @media(max-width:600px){article{grid-template-columns:32px 1fr;gap:6px}.status{grid-column:2}}
        @media print{input,label{display:none}article{break-inside:avoid}}
        </style>
        """;
}
