using System.Text.RegularExpressions;
using EraScript.Lsp.Protocol;
using EraScript.Runtime.Workspace;
using static EraScript.Lsp.Services.Scripting.ScriptDocumentation;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;

namespace EraScript.Lsp.Services.Scripting;

/// <summary>工作台和生成器的实参提示。常量名与字符串值均来自运行时发布的同一份表。</summary>
internal sealed class ScriptArguments(EraLspWorkspace workspace)
{
    internal List<LspCompletionItem>? Complete(AnalyzedDocument doc, string prefix)
    {
        if (CallContext.Find(prefix) is not { IsDirective: false } call) return null;
        bool quoted = call.InString && call.CurrentArgument.StartsWith('"');
        if (!quoted && !call.CurrentArgument.All(IsIdentChar)) return null;

        string? group = call.Name switch
        {
            "set_target_lua" when call.Argument == 0 => "LuaTarget",
            "add_rules" => "EraRule",
            "add_generators" => "EraGenerator",
            "add_i18n" => "I18n",
            _ when call.Argument == 0 && call.Name.EndsWith(".configs", StringComparison.Ordinal) => "ConfigKind",
            _ => null,
        };
        if (group is not null) return BuildValues(doc, group, quoted);
        if (!quoted) return null;

        return call.Name switch
        {
            "suppress_diagnostic" => Diagnostics(),
            "get_config" or "has_config" or "set_config" => Options(doc),
            "trans" when call.Argument == 0 => Transitions(),
            _ when call.Name.EndsWith(".classes", StringComparison.Ordinal) ||
                   call.Name.EndsWith(".functions", StringComparison.Ordinal) => Decorators(doc),
            _ => null,
        };
    }

    private List<LspCompletionItem> BuildValues(AnalyzedDocument doc, string group, bool quoted)
    {
        if (quoted && group == "ConfigKind")
            return doc.Catalog.ConfigDesugarCatalog.Descriptors.Values
                .Select(d => new LspCompletionItem(d.Kind, LspCompletionItemKind.EnumMember, d.Description)).ToList();

        var items = new List<LspCompletionItem>();
        foreach (var (member, value) in EraBuildDslGlobals.BuiltInConstantGroups[group])
        {
            string label = quoted ? value : $"{group}.{member}";
            string detail = Describe(group, member) ?? $"{group}.{member}";
            items.Add(new(label, LspCompletionItemKind.EnumMember, quoted ? detail : $"\"{value}\" — {detail}",
                SortText: member == "Lua54" ? "0_" + label : "1_" + label));
        }

        if (quoted && group is "EraRule" or "EraGenerator")
            AddDeclarations(doc, items, group == "EraRule" ? "rule" : "generator");
        return items;
    }

    private void AddDeclarations(AnalyzedDocument doc, List<LspCompletionItem> items, string declaration)
    {
        var seen = items.Select(item => item.Label).ToHashSet(StringComparer.Ordinal);
        void Collect(string text, string source)
        {
            foreach (string name in Names(text, declaration))
                if (seen.Add(name)) items.Add(new(name, LspCompletionItemKind.Value, source, SortText: "0_" + name));
        }

        Collect(doc.Text, $"当前文件声明的 {declaration}");
        if (declaration != "generator") return;
        foreach (string path in Names(doc.Text, "includes"))
            if (workspace.ReadInclude(doc, path) is { } source)
                Collect(source, $"来自 {path} 的自定义生成器");
    }

    private static IEnumerable<string> Names(string source, string declaration) =>
        Regex.Matches(source, $@"\b{declaration}\s*\(\s*""([^""]+)""").Select(m => m.Groups[1].Value);

    private static List<LspCompletionItem>? Options(AnalyzedDocument doc)
    {
        var options = Names(doc.Text, "option").Distinct(StringComparer.Ordinal)
            .Select(name => new LspCompletionItem(name, LspCompletionItemKind.Value, "当前 build.ers 声明的构建开关"))
            .ToList();
        return options.Count > 0 ? options : null;
    }

    private static List<LspCompletionItem> Decorators(AnalyzedDocument doc)
    {
        var attrItems = GeneratorDecorators.Select(d => new LspCompletionItem(
            d.Name.TrimStart('@'),
            LspCompletionItemKind.Event,
            d.Detail)).ToList();
        foreach (var h in doc.Catalog.KojoCatalog.Hooks)
        {
            if (!h.IncludeInScriptDecorators) continue;
            attrItems.Add(new LspCompletionItem(h.CanonicalName, LspCompletionItemKind.Event, h.Detail));
        }

        return attrItems;
    }

    private static List<LspCompletionItem> Diagnostics() =>
        [
            new LspCompletionItem("ERA214", LspCompletionItemKind.EnumMember, "对象未声明属性拼写警告"),
            new LspCompletionItem("ERA301", LspCompletionItemKind.EnumMember, "本地化台词风格提示"),
            new LspCompletionItem("ERA302", LspCompletionItemKind.EnumMember, "译文占位符缺失警告"),
            new LspCompletionItem("ERA303", LspCompletionItemKind.EnumMember, "译文演出标签不匹配警告"),
            new LspCompletionItem("ERA401", LspCompletionItemKind.EnumMember, "原生 Lua 语法兼容迁移提示"),
        ];

    private static List<LspCompletionItem> Transitions() =>
        [
            new LspCompletionItem("fade", LspCompletionItemKind.EnumMember, "黑场/淡入淡出转场"),
            new LspCompletionItem("dissolve", LspCompletionItemKind.EnumMember, "交叉溶解转场"),
            new LspCompletionItem("slide_left", LspCompletionItemKind.EnumMember, "向左滑动转场"),
            new LspCompletionItem("slide_right", LspCompletionItemKind.EnumMember, "向右滑动转场"),
            new LspCompletionItem("wipe", LspCompletionItemKind.EnumMember, "擦除转场"),
            new LspCompletionItem("flash", LspCompletionItemKind.EnumMember, "闪白转场"),
            new LspCompletionItem("none", LspCompletionItemKind.EnumMember, "无动画直接切换"),
        ];

    private static string? Describe(string group, string member) => (group, member) switch
    {
        ("LuaTarget", "Lua54") => "Lua 5.4（支持 <const>、原生整数除法 //）",
        ("LuaTarget", "Lua52") => "Lua 5.2（LuaCSharp 默认纯 C# 沙箱目标）",
        ("LuaTarget", "Luau") => "Luau（原生 continue / 复合赋值 / 内联三元）",
        ("LuaTarget", "Lua53") => "Lua 5.3（原生 // 与位运算）",
        ("LuaTarget", "LuaJIT") => "LuaJIT（兼容 5.1 + goto）",
        ("LuaTarget", "Lua51") => "Lua 5.1（MoonSharp 兼容目标）",
        ("EraRule", "StrictRoles") => "严格校验 .erc / .ers / .erk 三文件职责分层（ERA217–ERA219）",
        ("EraRule", "StrictWarnings") => "将所有编译警告视为错误",
        ("EraRule", "EmitAnnotations") => "在输出的 .lua 中内联 EmmyLua / LuaLS 类型注解",
        ("EraRule", "EmitMeta") => "生成 meta/*.meta.lua 与 .luarc.json 声明文件",
        ("EraRule", "EmitLua") => "将编译后的 .lua 产物落盘到输出目录",
        ("EraRule", "NoEmitLua") => "仅静态检查与生成，不写出 .lua 文件",
        ("EraRule", "NoEmitGenerated") => "不写出源代码生成器产出的 .g.ers 调试副本",
        ("EraRule", "NoHints") => "静默所有非阻塞 Info 提示（含 ERA401）",
        ("EraRule", "Debug") => "注入 DEBUG=true, RELEASE=false",
        ("EraRule", "Release") => "注入 RELEASE=true, DEBUG=false 并关闭 Info 提示",
        ("EraGenerator", "AutoSummary") => "内置生成器：为 @AutoSummary partial class 自动生成 describe(): string",
        ("EraGenerator", "ErcCatalog") => "内置生成器：汇总全部 .erc 实体常量目录（CHARA_KEYS 等）",
        ("I18n", "Json") => "ParaTranz JSON 众包翻译格式",
        ("I18n", "Po") => "GNU Gettext .po 标准本地化格式",
        ("I18n", "GodotCsv") => "Godot Engine 多语言 CSV 翻译表",
        ("I18n", "Csv") => "通用逗号分隔 CSV 翻译表",
        ("I18n", "Tsv") => "通用制表符分隔 TSV 翻译表",
        _ => null,
    };
}
