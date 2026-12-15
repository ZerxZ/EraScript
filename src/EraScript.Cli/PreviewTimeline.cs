using System.Globalization;
using System.Net;
using System.Text;
using EraScript.Kojo;
using EraScript.Visual;

namespace EraScript.Cli;

/// <summary>单文件、离线可打印的路线时间线。只消费预览结果，不读取资源或执行脚本。</summary>
internal static class PreviewTimeline
{
    internal static string Render(ErkRoutePreview route, string file, string? section, int seed)
    {
        string title = Escape(Path.GetFileName(file));
        var page = new StringBuilder(Head);
        page.Append($"<title>{title} · 演出时间线</title></head><body><main>")
            .Append($"<header>ERASCRIPT　/　演出时间线 <small>SEED　{seed}</small></header>")
            .Append($"<h1>{title} <span>{Escape(section)}</span></h1>")
            .Append($"<p>{route.Lines.Count} 句　·　{route.Timeline.Count} 步　·　已知时长 {Seconds(route.Timeline.Sum(e => e.Duration))}</p>")
            .Append("<p>并行动作取最长时长。阅读、配音、等待输入和动态调用的耗时留给宿主。</p>")
            .Append("<input type=checkbox id=only><label for=only>只看演出和节奏</label><ol>");

        foreach (var entry in route.Timeline)
        {
            var step = entry.Step;
            string label = step.Kind switch
            {
                EraDialogueStepKind.Text => entry.Speaker ?? "旁白",
                EraDialogueStepKind.Parallel => "并行",
                EraDialogueStepKind.Stage => "舞台",
                EraDialogueStepKind.Delay => "等待",
                EraDialogueStepKind.Confirm => "确认",
                EraDialogueStepKind.Clear => "清屏",
                EraDialogueStepKind.Voice => "配音",
                _ => "标签"
            };
            page.Append($"<li class='{step.Kind}'><small>{Escape(entry.FilePath)} · {entry.Line}</small>")
                .Append($"<strong>{Escape(label)}</strong><div>");
            if (step.Kind == EraDialogueStepKind.Parallel)
                foreach (var action in step.ParallelActions)
                    page.Append($"<code>{Escape("@" + action.Directive + " " + string.Join(" ", action.Arguments))}</code>");
            else page.Append(Escape(step.Value));
            page.Append("</div><time>");
            if (entry.Duration > 0) page.Append(Seconds(entry.Duration));
            page.Append("</time></li>");
        }
        page.Append($"</ol><footer>{route.Stop}　");
        if (route.Line != 0) page.Append($"{Escape(route.StopFilePath ?? file)} · {route.Line}　{Escape(route.Detail)}");
        foreach (var item in route.Choices)
        {
            string reason = item.Locked ? "　锁定 " + Escape(item.Reason) : "";
            page.Append($"<p><code>{Escape(item.Id)}</code> {Escape(item.Label)}{reason}</p>");
        }
        return page.Append("</footer></main></body></html>").ToString();
    }

    private static string Escape(string? text) => WebUtility.HtmlEncode(text ?? "");
    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture) + " s";

    private const string Head = """
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <style>
        body{background:#f6f5f0;color:#16363a;font:16px/1.6 system-ui,sans-serif;margin:0}
        main{max-width:980px;margin:auto;padding:4vw;overflow-wrap:anywhere}
        header,footer{border-block:1px solid #76968f;padding:14px 0;font-weight:650}
        header{letter-spacing:.08em}header small{float:right}h1{font-size:clamp(28px,5vw,54px);margin:24px 0 0}
        p{margin:4px 0}p+p,small,span{color:#516a69;font-size:14px}input{margin:24px 8px 0 0;accent-color:#137265}
        label{cursor:pointer}ol{list-style:none;padding:0;border-left:2px solid #a1bbb3;margin:1.6em 6px}
        li{position:relative;display:grid;grid-template-columns:24% 14% 1fr 72px;gap:12px;
        align-items:baseline;padding:12px 0 12px 22px;break-inside:avoid;border-bottom:1px solid #dde4de}
        li:before{content:"";position:absolute;left:-6px;top:21px;border-radius:50%;width:10px;height:10px;background:#137265}
        strong,time{color:#106b60;font-size:14px}time{text-align:right;font-variant-numeric:tabular-nums}
        div{white-space:pre-wrap}.Text div{font-size:18px}.Text{padding-block:18px}
        .Confirm strong,.Delay strong,.Confirm time,.Delay time{color:#925027}
        .Confirm:before,.Delay:before{background:#bc7845}code{background:#deede8;padding:3px 8px;border-radius:5px}
        div code{display:block;margin-bottom:4px}#only:checked~ol .Text{display:none}
        @media(max-width:680px){li{grid-template-columns:1fr auto auto}div{grid-column:1/-1}time{grid-area:1/3}}
        @media print{body{background:white}input,label{display:none}}
        </style>
        """;
}
