using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Lexing;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspFeatures
{
    // =========================================================================
    // 2. Completion
    // =========================================================================

    public LspCompletionList GetCompletions(AnalyzedDocument doc, LspPosition pos)
    {
        string line = GetLine(doc.Lines, pos.Line);
        int col = Math.Clamp(pos.Character, 0, line.Length);
        string prefix = line[..col];

        // A. 字符串路径补全：import ... from "./|" 或 includes("./|")
        if (TryGetPathCompletionContext(prefix, out string partialPath))
        {
            return new LspCompletionList(false, CompleteRelativePaths(doc, partialPath));
        }

        // B. import { | } from "./models.ers" 或 "../lua/plain_utils.lua" 导出符号补全
        if (TryGetImportSymbolsContext(line, col, out string? importModulePath) && importModulePath is not null)
        {
            return new LspCompletionList(false, CompleteImportSymbols(doc, importModulePath));
        }

        // C. .erk 口上文件专属补全
        if (doc.FileKind == EraFileKind.Kojo)
        {
            return CompleteInKojo(doc, pos, line, prefix);
        }

        // D. .erc 静态配置文件专属补全
        if (doc.FileKind == EraFileKind.Config)
        {
            var ercItems = TryCompleteInConfig(doc, pos, line, prefix);
            if (ercItems is not null)
            {
                return new LspCompletionList(false, ercItems);
            }
        }

        // E. 通用 EraScript 表达式与作用域补全
        return CompleteInScript(doc, pos, line, prefix);
    }

    private LspCompletionList CompleteInScript(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        // 0. 已知字符串实参白名单补全（build.ers / 生成器 / 舞台函数，防止手填字符串拼错）
        var scriptStrItems = TryCompleteKnownScriptStringArg(doc, prefix);
        if (scriptStrItems is not null)
        {
            return new LspCompletionList(false, scriptStrItems);
        }

        // 1. 成员访问补全（支持单行 `sb.` 与多行链式 `sb.append_line("x")\n  .indent()\n  .`）
        if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, prefix, out string receiverExpr))
        {
            var receiverType = ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr);
            if (receiverType is not null)
            {
                bool allowPrivate = string.Equals(receiverExpr.Trim(), "this", StringComparison.Ordinal);
                return new LspCompletionList(false, BuildMemberCompletions(receiverType, doc, allowPrivate));
            }
        }

        // 2. Record `expr with { | }` 字段补全
        var withMatch = Regex.Match(prefix, @"([A-Za-z_][A-Za-z0-9_.\(\)]*)\s+with\s*\{[^}]*$");
        if (withMatch.Success)
        {
            var targetType = ResolveExpressionTypeForCursor(doc, pos.Line, withMatch.Groups[1].Value);
            if (targetType?.UnwrapNullable() is RecordType rec)
            {
                var fields = rec.Fields.Select(kv => new LspCompletionItem(
                    kv.Key,
                    LspCompletionItemKind.Field,
                    kv.Value.ToString(),
                    MakeDoc($"覆写 `{rec.Name}.{kv.Key}` 字段。"),
                    $"{kv.Key}: ${{1}}",
                    LspInsertTextFormat.Snippet,
                    SortText: "0_" + kv.Key)).ToList();
                return new LspCompletionList(false, fields);
            }
        }

        // 3. 编译期指令 #...
        if (Regex.IsMatch(prefix, @"#[A-Za-z_]*$"))
        {
            var items = Directives.Select(d => new LspCompletionItem(
                d.Name,
                LspCompletionItemKind.Keyword,
                d.Detail,
                null,
                d.Snippet.TrimStart('#'),
                LspInsertTextFormat.Snippet,
                FilterText: d.Name)).ToList();
            return new LspCompletionList(false, items);
        }

        // 4. 装饰器 @...
        if (Regex.IsMatch(prefix, @"@[A-Za-z_]*$"))
        {
            var items = BuiltInDecorators.Select(d => new LspCompletionItem(
                d.Name,
                LspCompletionItemKind.Event,
                d.Detail,
                null,
                d.Snippet.TrimStart('@'),
                LspInsertTextFormat.Snippet,
                FilterText: d.Name)).ToList();
            return new LspCompletionList(false, items);
        }

        // 5. `new |` 优先补全可实例化类（StringBuilder + 当前与导入的类）
        if (Regex.IsMatch(prefix, @"\bnew\s+[A-Za-z_0-9]*$"))
        {
            var ctorItems = new List<LspCompletionItem>();
            foreach (var (name, t) in CollectAllKnownTypes(doc))
            {
                if (t is ClassType)
                {
                    ctorItems.Add(new LspCompletionItem(
                        name,
                        LspCompletionItemKind.Class,
                        $"class {name}",
                        MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                        $"{name}($0)",
                        LspInsertTextFormat.Snippet,
                        SortText: "0_" + name));
                }
            }

            return new LspCompletionList(false, ctorItems);
        }

        // 6. 类型标注位置（如 `x: |` / `): |` / `let a: |`）：置顶全部已知类型
        if (IsTypeAnnotationPosition(prefix))
        {
            var typeItems = new List<LspCompletionItem>();
            var seenTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, t) in CollectAllKnownTypes(doc))
            {
                if (!seenTypes.Add(name)) continue;
                int kind = t switch
                {
                    ClassType => LspCompletionItemKind.Class,
                    InterfaceType => LspCompletionItemKind.Interface,
                    EnumType => LspCompletionItemKind.Enum,
                    RecordType => LspCompletionItemKind.Struct,
                    _ => LspCompletionItemKind.Keyword,
                };
                typeItems.Add(new LspCompletionItem(
                    name,
                    kind,
                    t.ToString(),
                    MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                    SortText: (t is PrimitiveType ? "0_" : "1_") + name));
            }

            if (seenTypes.Add("Map"))
            {
                typeItems.Add(new LspCompletionItem("Map", LspCompletionItemKind.Class, "Map<K, V>", MakeDoc("内置泛型键值映射容器 `Map<K, V>`。"), "Map<${1:string}, ${2:any}>", LspInsertTextFormat.Snippet, SortText: "1_Map"));
            }

            if (seenTypes.Add("Result"))
            {
                typeItems.Add(new LspCompletionItem("Result", LspCompletionItemKind.Class, "Result<T, E>", MakeDoc(BuiltInDocs["Result"]), "Result<${1:int}, ${2:string}>", LspInsertTextFormat.Snippet, SortText: "1_Result"));
            }

            return new LspCompletionList(false, typeItems);
        }

        // 7. 常规标识符 / 类型 / 全局 / 关键字补全
        var result = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddItem(LspCompletionItem item)
        {
            if (seen.Add(item.Label)) result.Add(item);
        }

        // 7a. 当前作用域局部变量、参数、it/it_index、this、using 展开成员
        var scopeSymbols = CollectScopeSymbols(doc, pos.Line);
        foreach (var (name, info) in scopeSymbols)
        {
            AddItem(new LspCompletionItem(
                name,
                info.Kind,
                info.Type.ToString(),
                info.Doc is not null ? MakeDoc(info.Doc) : null,
                SortText: "0_" + name));
        }

        // 7b. 顶层声明与导入符号（含从 .ers 与 .lua 导入的强类型函数/常量/类型）
        if (doc.CompileResult.TypeInfo is { } typeInfo)
        {
            foreach (var (name, fnType) in typeInfo.Functions)
            {
                AddItem(new LspCompletionItem(
                    name,
                    LspCompletionItemKind.Function,
                    fnType.ToString(),
                    SortText: "1_" + name));
            }

            foreach (var (name, symType) in typeInfo.TopLevelSymbols)
            {
                AddItem(new LspCompletionItem(
                    name,
                    TypeToCompletionKind(symType),
                    symType.ToString(),
                    SortText: "1_" + name));
            }
        }

        // 7c. 类型目录（StringBuilder, Map, int, string, 用户/导入 class/record/enum/interface）
        foreach (var (name, t) in CollectAllKnownTypes(doc))
        {
            int kind = t switch
            {
                ClassType => LspCompletionItemKind.Class,
                InterfaceType => LspCompletionItemKind.Interface,
                EnumType => LspCompletionItemKind.Enum,
                RecordType => LspCompletionItemKind.Struct,
                _ => LspCompletionItemKind.Keyword,
            };
            AddItem(new LspCompletionItem(
                name,
                kind,
                t.ToString(),
                MakeDoc(BuiltInDocs.GetValueOrDefault(name)),
                SortText: "2_" + name));
        }

        AddItem(new LspCompletionItem("Map", LspCompletionItemKind.Class, "Map<K, V>", MakeDoc("内置泛型键值映射容器 `Map<K, V>`。"), "Map<${1:string}, ${2:any}>", LspInsertTextFormat.Snippet, SortText: "2_Map"));
        AddItem(new LspCompletionItem("Result", LspCompletionItemKind.Class, "Result<T, E>", MakeDoc(BuiltInDocs["Result"]), "Result<${1:int}, ${2:string}>", LspInsertTextFormat.Snippet, SortText: "2_Result"));

        // 7d. 宿主全局符号（Math, Str, Rng, CafeApi, guest, world, aria, leo, build.ers DSL, .meta.lua 模块等）
        foreach (var (name, gType) in doc.Catalog.Globals)
        {
            string? docText = BuiltInDocs.GetValueOrDefault(name);
            if (docText is null && _workspace.Characters.TryGetValue(name, out var charaInfo))
            {
                docText = FormatErcEntityDoc(charaInfo);
            }

            AddItem(new LspCompletionItem(
                name,
                TypeToCompletionKind(gType),
                gType.ToString(),
                MakeDoc(docText),
                SortText: "3_" + name));
        }

        // 7e. 关键字与代码片段
        foreach (var (kw, detail, snippet) in ErsKeywords)
        {
            AddItem(new LspCompletionItem(
                kw,
                LspCompletionItemKind.Keyword,
                detail,
                null,
                snippet,
                snippet is not null ? LspInsertTextFormat.Snippet : LspInsertTextFormat.PlainText,
                SortText: "4_" + kw));
        }

        return new LspCompletionList(false, result);
    }

    private LspCompletionList CompleteInKojo(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        string trimmedPrefix = prefix.TrimStart();

        // 1. 行首 @ 指令补全（例如 `@` / `@C` / `@IF`）
        if (Regex.IsMatch(trimmedPrefix, @"^@[A-Za-z_]*$"))
        {
            return new LspCompletionList(false, KojoDirectives.Select((d, idx) => new LspCompletionItem(
                d.Label,
                LspCompletionItemKind.Keyword,
                d.Detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(d.Label.TrimStart('@'))),
                d.SnippetWithoutAt,
                LspInsertTextFormat.Snippet,
                SortText: $"0_{idx:D2}_{d.Label}",
                FilterText: d.Label)).ToList());
        }

        // 2. 角色表情点号补全：aria.| / aria.sm| / .| / .sm|
        var exprMatch = Regex.Match(trimmedPrefix, @"^(?:([A-Za-z_][A-Za-z0-9_]*))?\.([A-Za-z_]*)$");
        if (exprMatch.Success)
        {
            var expressions = doc.Catalog.DefaultExpressions;
            var items = expressions.OrderBy(e => e, StringComparer.Ordinal).Select(expr => new LspCompletionItem(
                expr,
                LspCompletionItemKind.EnumMember,
                "角色表情",
                MakeDoc($"使用表情 `{expr}` 发言。"),
                SortText: "0_" + expr)).ToList();
            return new LspCompletionList(false, items);
        }

        // 3. @DO / @IF / @ELSEIF / @RETURN / [WHEN: ...] / [LOCK: ...] / 多行 @DO { ... } 内部：完整 EraScript 补全！
        if (TryStripKojoScriptPrefix(trimmedPrefix, out string scriptPrefix))
        {
            return CompleteInScript(doc, pos, line, scriptPrefix);
        }

        if (Regex.IsMatch(prefix, @"\[(WHEN|LOCK)\s*:[^\]]*$"))
        {
            int colonIdx = prefix.LastIndexOf(':');
            string exprPrefix = colonIdx >= 0 ? prefix[(colonIdx + 1)..] : prefix;
            return CompleteInScript(doc, pos, line, exprPrefix);
        }

        if (IsInsideMultilineDoBlock(doc.Lines, pos.Line))
        {
            return CompleteInScript(doc, pos, line, prefix);
        }

        // 4. @CHOICE 尾随元数据键补全：[WHEN / LOCK / REASON]
        if (trimmedPrefix.StartsWith("@CHOICE", StringComparison.Ordinal) && prefix.Contains('['))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("WHEN", LspCompletionItemKind.Property, "仅当条件为真时显示选项", MakeDoc(BuiltInDocs["WHEN"]), "WHEN: ${1:cond}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("LOCK", LspCompletionItemKind.Property, "条件为真时灰显锁定选项", MakeDoc(BuiltInDocs["LOCK"]), "LOCK: ${1:cond}, REASON: \"${2:锁定原因}\"", LspInsertTextFormat.Snippet),
                new LspCompletionItem("REASON", LspCompletionItemKind.Property, "选项锁定提示文案", MakeDoc(BuiltInDocs["REASON"]), "REASON: \"${1:说明}\"", LspInsertTextFormat.Snippet),
            ]);
        }

        // 5. @TALK(...) / @EVENT(...) 特性参数键补全
        if (Regex.IsMatch(trimmedPrefix, @"^@(?:TALK|EVENT|COMMAND|DAILY)\s*\([^)]*$"))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("PRIORITY", LspCompletionItemKind.Property, "口上优先级（整数）", MakeDoc(BuiltInDocs["PRIORITY"]), "PRIORITY: ${1:200}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("ONCE", LspCompletionItemKind.Property, "是否仅触发一次", MakeDoc(BuiltInDocs["ONCE"]), "ONCE: ${1|true,false|}", LspInsertTextFormat.Snippet),
            ]);
        }

        // 6. 对话/旁白内的 {placeholder} 插值补全
        if (Regex.IsMatch(prefix, @"\{[A-Za-z0-9_.]*$"))
        {
            var phItems = new List<LspCompletionItem>
            {
                new("player", LspCompletionItemKind.Variable, "玩家称呼", MakeDoc("当前玩家角色显示名。"), SortText: "0_player"),
                new("self", LspCompletionItemKind.Variable, "当前口上角色", MakeDoc("当前口上绑定角色。"), SortText: "0_self"),
                new("target", LspCompletionItemKind.Variable, "当前交互目标", MakeDoc("当前交互目标角色。"), SortText: "0_target"),
                new("world.day", LspCompletionItemKind.Property, "当前天数", SortText: "1_world.day"),
                new("world.dp", LspCompletionItemKind.Property, "当前世界点数", SortText: "1_world.dp"),
                new("world.location", LspCompletionItemKind.Property, "当前地点", SortText: "1_world.location"),
            };
            foreach (var (key, info) in _workspace.Characters)
            {
                phItems.Add(new LspCompletionItem(key, LspCompletionItemKind.Variable, info.DisplayName ?? key, MakeDoc(FormatErcEntityDoc(info)), SortText: "0_" + key));
            }

            return new LspCompletionList(false, phItems);
        }

        // 7. 对话/旁白内的 [-] / [>] / [wait] 节奏标签补全
        if (Regex.IsMatch(prefix, @"\[[A-Za-z0-9_=\->]*$"))
        {
            return new LspCompletionList(false,
            [
                new LspCompletionItem("[-]", LspCompletionItemKind.Keyword, "句内短停顿", null, "-]", LspInsertTextFormat.PlainText, FilterText: "[-]"),
                new LspCompletionItem("[>]", LspCompletionItemKind.Keyword, "等待点击继续", null, ">]", LspInsertTextFormat.PlainText, FilterText: "[>]"),
                new LspCompletionItem("[wait]", LspCompletionItemKind.Keyword, "等待输入继续", null, "wait]", LspInsertTextFormat.PlainText, FilterText: "[wait]"),
                new LspCompletionItem("[clear]", LspCompletionItemKind.Keyword, "清空对话框", null, "clear]", LspInsertTextFormat.PlainText, FilterText: "[clear]"),
                new LspCompletionItem("[br]", LspCompletionItemKind.Keyword, "强制换行", null, "br]", LspInsertTextFormat.PlainText, FilterText: "[br]"),
                new LspCompletionItem("[shake]", LspCompletionItemKind.Keyword, "抖动演出特效", null, "shake]", LspInsertTextFormat.PlainText, FilterText: "[shake]"),
                new LspCompletionItem("[flash]", LspCompletionItemKind.Keyword, "闪白演出特效", null, "flash]", LspInsertTextFormat.PlainText, FilterText: "[flash]"),
            ]);
        }

        // 8. 对话行起始：补全全部角色发言模板 + 省略角色名表情模板 + 全部 @ 口上指令
        var list = new List<LspCompletionItem>();
        foreach (var (key, info) in _workspace.Characters)
        {
            list.Add(new LspCompletionItem(
                key,
                LspCompletionItemKind.Variable,
                info.DisplayName is not null ? $"角色：{info.DisplayName}" : "角色",
                MakeDoc(FormatErcEntityDoc(info)),
                $"{key}.${{1:smile}}: $0",
                LspInsertTextFormat.Snippet,
                SortText: "0_" + key));
        }

        list.Add(new LspCompletionItem(
            ".smile: ...",
            LspCompletionItemKind.Snippet,
            "使用当前绑定角色表情发言",
            MakeDoc("省略角色名时自动绑定为当前目录角色（`self`）。"),
            ".${1|smile,normal,happy,surprised,blush,excited,smirk,angry|}: $0",
            LspInsertTextFormat.Snippet,
            SortText: "0__expr"));

        foreach (var (d, idx) in KojoDirectives.Select((v, i) => (v, i)))
        {
            list.Add(new LspCompletionItem(
                d.Label,
                LspCompletionItemKind.Keyword,
                d.Detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(d.Label.TrimStart('@'))),
                "@" + d.SnippetWithoutAt,
                LspInsertTextFormat.Snippet,
                SortText: $"1_{idx:D2}_{d.Label}"));
        }

        return new LspCompletionList(false, list);
    }

    private List<LspCompletionItem>? TryCompleteInConfig(AnalyzedDocument doc, LspPosition pos, string line, string prefix)
    {
        // 1. add_talents(|) / set_talents(|) / remove_talents(|) / set_talent(|) -> 裸标识符或字符串素質键补全
        if (Regex.IsMatch(prefix, @"\b(add_talents|set_talents|remove_talents)\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$") ||
            Regex.IsMatch(prefix, @"\bset_talent\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var items = new List<LspCompletionItem>();
            foreach (var (key, info) in _workspace.Talents)
            {
                items.Add(new LspCompletionItem(
                    key,
                    LspCompletionItemKind.Value,
                    info.DisplayName ?? key,
                    MakeDoc(FormatErcEntityDoc(info)),
                    SortText: "0_" + key));
            }

            foreach (string key in doc.Catalog.TalentKeys)
            {
                if (_workspace.Talents.ContainsKey(key)) continue;
                items.Add(new LspCompletionItem(key, LspCompletionItemKind.Value, "内置素質", SortText: "1_" + key));
            }

            return items;
        }

        // 2. set_talent(element, |) / set_talent("element", "|") / set_talent(bravery, |) -> 枚举与分级挡位补全（支持裸标识符与引号）
        var talentValMatch = Regex.Match(prefix, @"\bset_talent\s*\(\s*(?:""([^""]+)""|([A-Za-z_][A-Za-z0-9_]*))\s*,\s*(?:""[^""]*|[-A-Za-z_0-9]*)$");
        if (talentValMatch.Success)
        {
            string talentKey = talentValMatch.Groups[1].Success ? talentValMatch.Groups[1].Value : talentValMatch.Groups[2].Value;
            if (doc.Catalog.TryGetTalentDefinition(talentKey, out var def))
            {
                if (def.Kind == EraTalentKind.Enum && def.AllowedValues is { Count: > 0 })
                {
                    return def.AllowedValues.Select(v => new LspCompletionItem(
                        v,
                        LspCompletionItemKind.EnumMember,
                        def.Labels is not null && def.Labels.TryGetValue(v, out var lbl) ? $"{talentKey}: {lbl}" : $"{talentKey} 枚举值")).ToList();
                }

                if (def.Kind == EraTalentKind.Graded && def.Min.HasValue && def.Max.HasValue)
                {
                    var gradedItems = new List<LspCompletionItem>();
                    for (int v = def.Min.Value; v <= def.Max.Value && gradedItems.Count < 32; v++)
                    {
                        string keyStr = v.ToString();
                        string detail = def.Labels is not null && def.Labels.TryGetValue(keyStr, out var lbl)
                            ? $"{talentKey} 挡位：{lbl}（区间 {def.Min}..{def.Max}）"
                            : $"{talentKey} 分级值（区间 {def.Min}..{def.Max}）";
                        gradedItems.Add(new LspCompletionItem(keyStr, LspCompletionItemKind.Value, detail, SortText: $"{v + 1000:D4}"));
                    }

                    return gradedItems;
                }

                if (def.Kind == EraTalentKind.Bool)
                {
                    return
                    [
                        new LspCompletionItem("true", LspCompletionItemKind.Value, $"启用布尔素質 {talentKey}"),
                        new LspCompletionItem("false", LspCompletionItemKind.Value, $"关闭布尔素質 {talentKey}"),
                    ];
                }
            }
        }

        string? activeKind = DetectActiveConfigBlockKind(doc.Lines, pos.Line, doc.Catalog.CustomConfigKinds);

        // 2b. defaults(|) -> 补全可限定的配置实体类型
        if (Regex.IsMatch(prefix, @"\bdefaults\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("chara", LspCompletionItemKind.Keyword, "角色默认属性块"),
                new LspCompletionItem("talent", LspCompletionItemKind.Keyword, "素質默认属性块"),
                new LspCompletionItem("item", LspCompletionItemKind.Keyword, "道具默认属性块"),
                new LspCompletionItem("location", LspCompletionItemKind.Keyword, "场景地点默认属性块"),
                new LspCompletionItem("flag", LspCompletionItemKind.Keyword, "标志默认属性块"),
            ];
        }

        // 2c. extends(|) / inherit(|) -> 按当前配置块类型补全工作区已有同类型基类实体键
        if (Regex.IsMatch(prefix, @"\b(?:extends|inherit)\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var pool = activeKind switch
            {
                "chara" => _workspace.Characters.Values,
                "talent" => _workspace.Talents.Values,
                "item" => _workspace.Items.Values,
                "location" => _workspace.Locations.Values,
                "flag" => _workspace.Flags.Values,
                _ => Enumerable.Empty<ErcEntityInfo>(),
            };
            return pool.Select(ent => new LspCompletionItem(
                ent.Key,
                LspCompletionItemKind.Value,
                ent.DisplayName ?? ent.Key,
                MakeDoc(FormatErcEntityDoc(ent)))).ToList();
        }

        // 2d. set_relation(|) -> 第一个参数补全工作区角色键
        if (Regex.IsMatch(prefix, @"\bset_relation\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Characters.Values.Select(ch => new LspCompletionItem(
                ch.Key,
                LspCompletionItemKind.Value,
                ch.DisplayName ?? ch.Key,
                MakeDoc(FormatErcEntityDoc(ch)))).ToList();
        }

        // 2e. set_schedule_slot(slot, loc) -> 第一个参数补全时段，第二个参数补全地点
        if (Regex.IsMatch(prefix, @"\bset_schedule_slot\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("morning", LspCompletionItemKind.EnumMember, "早间时段"),
                new LspCompletionItem("afternoon", LspCompletionItemKind.EnumMember, "午后时段"),
                new LspCompletionItem("evening", LspCompletionItemKind.EnumMember, "夜间时段"),
                new LspCompletionItem("night", LspCompletionItemKind.EnumMember, "深夜时段"),
            ];
        }

        if (Regex.IsMatch(prefix, @"\bset_schedule_slot\s*\(\s*(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)\s*,\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Locations.Values.Select(loc => new LspCompletionItem(
                loc.Key,
                LspCompletionItemKind.Value,
                loc.DisplayName ?? loc.Key,
                MakeDoc(FormatErcEntityDoc(loc)))).ToList();
        }

        // 3. set_kind(|) / set_scope(|) / set_type(|) 固定枚举值补全（支持裸标识符，无需引号，同时兼容引号）
        if (Regex.IsMatch(prefix, @"\bset_kind\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("bool", LspCompletionItemKind.EnumMember, "布尔标签型素質（默认）"),
                new LspCompletionItem("graded", LspCompletionItemKind.EnumMember, "分级/双向极性整数素質（配合 set_range）"),
                new LspCompletionItem("enum", LspCompletionItemKind.EnumMember, "离散枚举字符串素質（配合 set_values）"),
            ];
        }

        if (Regex.IsMatch(prefix, @"\bset_scope\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("global", LspCompletionItemKind.EnumMember, "全局存档作用域"),
                new LspCompletionItem("chara", LspCompletionItemKind.EnumMember, "单角色作用域"),
                new LspCompletionItem("session", LspCompletionItemKind.EnumMember, "当前会话/当日临时作用域"),
            ];
        }

        if (Regex.IsMatch(prefix, @"\bset_type\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("bool", LspCompletionItemKind.EnumMember, "布尔标志"),
                new LspCompletionItem("int", LspCompletionItemKind.EnumMember, "整数计数器标志"),
                new LspCompletionItem("float", LspCompletionItemKind.EnumMember, "浮点数值标志"),
                new LspCompletionItem("string", LspCompletionItemKind.EnumMember, "字符串状态标志"),
            ];
        }

        // 3b. set_category(|) -> 按当前块（talent / item）推荐分类 + 工作区已用分类（支持裸标识符）
        if (Regex.IsMatch(prefix, @"\bset_category\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var presets = activeKind == "item"
                ? new (string Val, string Detail)[]
                {
                    ("consumable", "消耗品"),
                    ("ingredient", "原料/素材"),
                    ("equipment", "装备"),
                    ("gift", "礼物"),
                    ("key_item", "关键剧情道具"),
                    ("book", "书籍/秘籍"),
                }
                : new (string Val, string Detail)[]
                {
                    ("personality", "性格与气质"),
                    ("skill", "技能与特长"),
                    ("faction", "阵营与属性"),
                    ("physical", "体质与外貌"),
                    ("status", "状态与经历"),
                    ("background", "背景与出身"),
                };
            return MergeStringPresetsWithWorkspaceValues(
                presets,
                activeKind == "item" ? _workspace.Items.Values : _workspace.Talents.Values,
                "category");
        }

        // 3c. set_kojo_style(|) -> 常用口上风格 + 工作区已有风格（支持裸标识符）
        if (Regex.IsMatch(prefix, @"\bset_kojo_style\s*\(\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            var presets = new (string Val, string Detail)[]
            {
                ("cheerful", "元气开朗"),
                ("cool", "冷静毒舌"),
                ("gentle", "温柔体贴"),
                ("shy", "害羞内向"),
                ("energetic", "活泼元气"),
                ("polite", "礼貌端庄"),
                ("mysterious", "神秘莫测"),
                ("tsundere", "口嫌体正直"),
            };
            return MergeStringPresetsWithWorkspaceValues(presets, _workspace.Characters.Values, "kojo_style");
        }

        // 3d. set_expressions(|) / add_expressions(|) -> 角色表情白名单（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_expressions\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return doc.Catalog.DefaultExpressions
                .OrderBy(e => e, StringComparer.Ordinal)
                .Select(e => new LspCompletionItem(e, LspCompletionItemKind.EnumMember, "已注册角色立绘表情"))
                .ToList();
        }

        // 3e. set_color("|") -> 常用高对比度角色主题色预设
        if (Regex.IsMatch(prefix, @"\bset_color\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("#60a5fa", LspCompletionItemKind.Value, "天空蓝"),
                new LspCompletionItem("#f59e0b", LspCompletionItemKind.Value, "琥珀金"),
                new LspCompletionItem("#f472b6", LspCompletionItemKind.Value, "樱花粉"),
                new LspCompletionItem("#34d399", LspCompletionItemKind.Value, "翡翠绿"),
                new LspCompletionItem("#a78bfa", LspCompletionItemKind.Value, "星尘紫"),
                new LspCompletionItem("#fb7185", LspCompletionItemKind.Value, "珊瑚红"),
                new LspCompletionItem("#38bdf8", LspCompletionItemKind.Value, "晴空青"),
                new LspCompletionItem("#fbbf24", LspCompletionItemKind.Value, "暖阳黄"),
            ];
        }

        // 3f. set_connections(|) / add_connections(|) -> 工作区全部 location 键（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_connections\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Locations.Values.Select(loc => new LspCompletionItem(
                loc.Key,
                LspCompletionItemKind.Value,
                loc.DisplayName ?? loc.Key,
                MakeDoc(FormatErcEntityDoc(loc)))).ToList();
        }

        // 3g. set_tags(|) / add_tags(|) -> 常用场景/道具标签（支持裸标识符与引号）
        if (Regex.IsMatch(prefix, @"\b(?:set|add)_tags\s*\([^)]*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return
            [
                new LspCompletionItem("indoor", LspCompletionItemKind.Value, "室内场景"),
                new LspCompletionItem("outdoor", LspCompletionItemKind.Value, "室外场景"),
                new LspCompletionItem("public", LspCompletionItemKind.Value, "公共区域"),
                new LspCompletionItem("private", LspCompletionItemKind.Value, "私密区域"),
                new LspCompletionItem("shop", LspCompletionItemKind.Value, "商店/交易点"),
                new LspCompletionItem("rest", LspCompletionItemKind.Value, "休息点"),
                new LspCompletionItem("event", LspCompletionItemKind.Value, "剧情触发点"),
            ];
        }

        // 4. set_schedule({ morning: | }) / set_schedule({ morning: "|" }) -> 补全工作区 location 键
        if (Regex.IsMatch(prefix, @"\b(morning|afternoon|evening|night)\s*:\s*(?:""[^""]*|[A-Za-z_0-9]*)$"))
        {
            return _workspace.Locations.Values.Select(loc => new LspCompletionItem(
                loc.Key,
                LspCompletionItemKind.Value,
                loc.DisplayName ?? loc.Key,
                MakeDoc(FormatErcEntityDoc(loc)))).ToList();
        }

        // 5. set_relations({ | }) -> 补全工作区角色键；set_schedule({ | }) -> 时段键
        if (Regex.IsMatch(prefix, @"\bset_relations\s*\(\s*\{[^}]*$"))
        {
            return _workspace.Characters.Values.Select(ch => new LspCompletionItem(
                ch.Key,
                LspCompletionItemKind.Property,
                ch.DisplayName ?? ch.Key,
                MakeDoc(FormatErcEntityDoc(ch)),
                $"{ch.Key}: ${{1:100}}",
                LspInsertTextFormat.Snippet)).ToList();
        }

        if (Regex.IsMatch(prefix, @"\bset_schedule\s*\(\s*\{[^}]*$"))
        {
            return
            [
                new LspCompletionItem("morning", LspCompletionItemKind.Property, "早间时段", null, "morning: ${1:counter}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("afternoon", LspCompletionItemKind.Property, "午后时段", null, "afternoon: ${1:counter}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("evening", LspCompletionItemKind.Property, "夜间时段", null, "evening: ${1:terrace}", LspInsertTextFormat.Snippet),
                new LspCompletionItem("night", LspCompletionItemKind.Property, "深夜时段", null, "night: ${1:terrace}", LspInsertTextFormat.Snippet),
            ];
        }

        // 6. 检测当前所处的 .erc 配置块类型与缩进层级
        bool isIndented = prefix.Length > 0 && char.IsWhiteSpace(prefix[0]);
        var itemsOut = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddVerb(string label, int kind, string detail, string snippet, string sortPrefix)
        {
            if (!seen.Add(label)) return;
            itemsOut.Add(new LspCompletionItem(
                label,
                kind,
                detail,
                MakeDoc(BuiltInDocs.GetValueOrDefault(label)),
                snippet,
                LspInsertTextFormat.Snippet,
                SortText: sortPrefix + label));
        }

        // 非缩进行（第 0 列）优先展示所有顶层配置块声明；缩进行内优先展示当前块动词，同时仍保留顶层块声明以免被卡住
        bool isModManifest = Path.GetFileName(doc.FilePath).Equals("mod.erc", StringComparison.OrdinalIgnoreCase);

        void AddTopLevelConfigBlocks(string sortTier)
        {
            if (isModManifest)
            {
                AddVerb(
                    "mod",
                    LspCompletionItemKind.Keyword,
                    "声明社区 Mod 清单配置块",
                    "mod(\"${1:mod_id}\")\n    set_name(\"${2:Mod 名称}\")\n    set_version(\"${3:1.0.0}\")\n    set_author(\"${4:作者}\")",
                    $"{sortTier}_00_");
            }

            for (int i = 0; i < ErcTopLevelBlocks.Length; i++)
            {
                var b = ErcTopLevelBlocks[i];
                AddVerb(b.Label, LspCompletionItemKind.Keyword, b.Detail, b.Snippet, $"{sortTier}_{i + 1:D2}_");
            }

            int customIdx = 50;
            foreach (string customKind in doc.Catalog.CustomConfigKinds)
            {
                if (customKind == "mod" && isModManifest) continue;
                AddVerb(
                    customKind,
                    LspCompletionItemKind.Keyword,
                    $"宿主扩展配置块 '{customKind}'",
                    $"{customKind}(\"${{1:key}}\")\n    $0",
                    $"{sortTier}_{customIdx++:D2}_");
            }
        }

        if (!isIndented || activeKind is null)
        {
            AddTopLevelConfigBlocks("0");
        }

        var blockVerbs = GetErcVerbsForKind(activeKind);
        string verbPriority = isIndented && activeKind is not null ? "0_" : "1_";
        for (int i = 0; i < blockVerbs.Length; i++)
        {
            var v = blockVerbs[i];
            AddVerb(v.Label, LspCompletionItemKind.Method, v.Detail, v.Snippet, $"{verbPriority}{i:D2}_");
        }

        if (isIndented && activeKind is not null)
        {
            AddTopLevelConfigBlocks("2");
        }

        if (!TryExtractMemberAccessReceiver(prefix, out _))
        {
            return itemsOut;
        }

        return null;
    }

    private static (string Label, string Detail, string Snippet)[] GetErcVerbsForKind(string? activeKind) => activeKind switch
    {
        "chara" =>
        [
            ("extends", "继承基类角色模板属性与素質", "extends(\"${1:base_chara}\")"),
            ("set_id", "设置角色唯一数值 ID", "set_id(${1:1001})"),
            ("set_name", "设置角色全名", "set_name(\"${1:名字}\")"),
            ("set_call_name", "设置角色日常称呼", "set_call_name(\"${1:称呼}\")"),
            ("set_color", "设置角色主题色（Hex）", "set_color(\"${1:#60a5fa}\")"),
            ("set_kojo_style", "设置口上语气风格标签（免引号）", "set_kojo_style(${1|cheerful,cool,gentle,shy,energetic,polite|})"),
            ("set_bio", "设置角色人物简介", "set_bio(\"${1:简介}\")"),
            ("add_talents", "追加布尔素質列表（免引号）", "add_talents(${1:barista_ace})"),
            ("set_talents", "覆写角色布尔素質列表（免引号）", "set_talents(${1:barista_ace})"),
            ("remove_talents", "移除从默认模板继承的素質（免引号）", "remove_talents(${1:cheerful})"),
            ("set_talent", "设置分级或枚举素質值（免引号）", "set_talent(${1:bravery}, ${2:1})"),
            ("set_expressions", "覆写角色允许的表情白名单（免引号）", "set_expressions(${1:normal}, ${2:smile})"),
            ("add_expressions", "追加角色可用的立绘表情（免引号）", "add_expressions(${1:smile})"),
            ("set_skills", "设置技能等级表", "set_skills({ ${1:cooking}: ${2:1} })"),
            ("set_skill", "设置单个技能初始等级", "set_skill(${1:cooking}, ${2:1})"),
            ("set_relations", "设置与其他角色的关系相性", "set_relations({ ${1:aria}: ${2:100} })"),
            ("set_relation", "设置与单个角色的关系相性", "set_relation(${1:aria}, ${2:100})"),
            ("set_favor", "设置初始好感度", "set_favor(${1:0})"),
            ("set_stamina", "设置初始体力", "set_stamina(${1:1000})"),
            ("set_energy", "设置初始精力", "set_energy(${1:1000})"),
            ("set_schedule", "设置日程地点安排（免引号）", "set_schedule({ morning: ${1:counter}, afternoon: ${2:counter}, evening: ${3:terrace} })"),
            ("set_schedule_slot", "设置单个时段的所在地点", "set_schedule_slot(${1|morning,afternoon,evening,night|}, ${2:counter})"),
            ("chara_end", "显式结束当前 chara 作用域", "chara_end()"),
        ],
        "talent" =>
        [
            ("extends", "继承基类素質定义", "extends(\"${1:base_talent}\")"),
            ("set_name", "设置素質显示名称", "set_name(\"${1:名称}\")"),
            ("set_category", "设置素質分类（免引号）", "set_category(${1|personality,skill,faction,physical,status,background|})"),
            ("set_desc", "设置素質描述", "set_desc(\"${1:描述}\")"),
            ("set_order", "设置显示排序权重", "set_order(${1:10})"),
            ("set_kind", "设置素質形态：bool / graded / enum（免引号）", "set_kind(${1|bool,graded,enum|})"),
            ("set_range", "设置 graded 素質取值区间 (min, max)", "set_range(${1:-1}, ${2:1})"),
            ("set_min", "设置 graded 素質最小值下限", "set_min(${1:-1})"),
            ("set_max", "设置 graded 素質最大值上限", "set_max(${1:1})"),
            ("set_default", "设置默认值", "set_default(${1:0})"),
            ("set_values", "设置 enum 素質允许的离散值列表（免引号）", "set_values(${1:light}, ${2:dark})"),
            ("set_labels", "设置分级/枚举值对应的显示文案映射", "set_labels({ ${1:key}: \"${2:显示名}\" })"),
            ("set_hidden", "是否对玩家界面隐藏", "set_hidden(${1:false})"),
            ("talent_end", "显式结束当前 talent 作用域", "talent_end()"),
        ],
        "flag" =>
        [
            ("extends", "继承基类标志定义", "extends(\"${1:base_flag}\")"),
            ("set_name", "设置标志显示名称", "set_name(\"${1:名称}\")"),
            ("set_scope", "设置作用域（global / chara / session，免引号）", "set_scope(${1|global,chara,session|})"),
            ("set_type", "设置标志类型（bool / int / float / string，免引号）", "set_type(${1|bool,int,float,string|})"),
            ("set_default", "设置默认值", "set_default(${1:false})"),
            ("set_desc", "设置标志说明", "set_desc(\"${1:说明}\")"),
            ("flag_end", "显式结束当前 flag 作用域", "flag_end()"),
        ],
        "item" =>
        [
            ("extends", "继承基类道具模板", "extends(\"${1:base_item}\")"),
            ("set_name", "设置道具名称", "set_name(\"${1:名称}\")"),
            ("set_category", "设置道具分类（免引号）", "set_category(${1|consumable,ingredient,equipment,gift,key_item,book|})"),
            ("set_consumable", "是否为消耗品", "set_consumable(${1:true})"),
            ("set_max_stack", "最大堆叠上限", "set_max_stack(${1:99})"),
            ("set_desc", "设置道具说明", "set_desc(\"${1:说明}\")"),
            ("set_price", "设置价格", "set_price(${1:100})"),
            ("set_tags", "设置道具标签（免引号）", "set_tags(${1:shop})"),
            ("add_tags", "追加道具标签（免引号）", "add_tags(${1:gift})"),
            ("item_end", "显式结束当前 item 作用域", "item_end()"),
        ],
        "location" =>
        [
            ("extends", "继承基类地点模板", "extends(\"${1:base_location}\")"),
            ("set_name", "设置地点名称", "set_name(\"${1:名称}\")"),
            ("set_desc", "设置地点说明", "set_desc(\"${1:说明}\")"),
            ("set_connections", "覆写相邻可通行地点列表（免引号）", "set_connections(${1:counter})"),
            ("add_connections", "追加相邻可通行地点（免引号）", "add_connections(${1:terrace})"),
            ("set_tags", "设置地点场景标签（免引号）", "set_tags(${1:indoor}, ${2:public})"),
            ("add_tags", "追加地点场景标签（免引号）", "add_tags(${1:event})"),
            ("location_end", "显式结束当前 location 作用域", "location_end()"),
        ],
        "game" =>
        [
            ("set_name", "设置游戏标题", "set_name(\"${1:标题}\")"),
            ("set_version", "设置游戏版本号", "set_version(\"${1:0.1.0}\")"),
            ("set_min_save_version", "设置兼容的最低存档版本", "set_min_save_version(\"${1:0.1.0}\")"),
            ("set_starting_coins", "设置初始资金", "set_starting_coins(${1:300})"),
            ("game_end", "显式结束当前 game 作用域", "game_end()"),
        ],
        "mod" =>
        [
            ("set_name", "设置 Mod 显示名称", "set_name(\"${1:Mod 名称}\")"),
            ("set_version", "设置 Mod 版本号（SemVer）", "set_version(\"${1:1.0.0}\")"),
            ("set_author", "设置 Mod 作者署名", "set_author(\"${1:作者}\")"),
            ("set_desc", "设置 Mod 简介说明", "set_desc(\"${1:Mod 说明}\")"),
            ("set_min_game_version", "设置兼容的最低宿主游戏版本", "set_min_game_version(\"${1:0.2.0}\")"),
            ("set_workshop_id", "设置创意工坊 ID", "set_workshop_id(\"${1:ws_10001}\")"),
            ("set_load_order", "设置同层拓扑加载权重", "set_load_order(${1:100})"),
            ("set_allow_override_base", "是否允许覆写宿主基础包配置", "set_allow_override_base(${1:false})"),
            ("add_dependencies", "追加强依赖前置 Mod（支持 @>=1.0.0）", "add_dependencies(\"${1:other_mod@>=1.0.0}\")"),
            ("add_load_after", "追加软性后置加载约束", "add_load_after(\"${1:other_mod}\")"),
            ("add_load_before", "追加软性前置加载约束", "add_load_before(\"${1:other_mod}\")"),
            ("add_incompatible_with", "声明互斥冲突 Mod ID", "add_incompatible_with(\"${1:conflict_mod}\")"),
            ("mod_end", "显式结束当前 mod 作用域", "mod_end()"),
        ],
        _ =>
        [
            ("set_stamina", "默认体力", "set_stamina(${1:1000})"),
            ("set_energy", "默认精力", "set_energy(${1:1000})"),
            ("add_talents", "追加默认素質", "add_talents(${1:cheerful})"),
            ("set_talent", "设置默认分级或枚举素質", "set_talent(${1:bravery}, ${2:1})"),
            ("set_schedule", "默认日程安排", "set_schedule({ morning: ${1:counter} })"),
            ("defaults_end", "显式结束当前 defaults 作用域", "defaults_end()"),
        ],
    };

    private static bool IsInsideUnclosedDoubleQuote(string text)
    {
        bool inStr = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && inStr)
            {
                i++;
                continue;
            }
            if (text[i] == '"') inStr = !inStr;
        }

        return inStr;
    }

    private List<LspCompletionItem>? TryCompleteKnownScriptStringArg(AnalyzedDocument doc, string prefix)
    {
        // 0. build.ers / generator 脚本强类型常量枚举免引号补全
        // （在 `set_target_lua(|)` / `add_rules(|)` / `add_i18n(|)` / `add_generators("custom", |)` / `ctx.configs(|)` 直接推荐 Enum.Member）
        if (!IsInsideUnclosedDoubleQuote(prefix))
        {
            if (Regex.IsMatch(prefix, @"\bset_target_lua\s*\(\s*[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("LuaTarget", "推荐免引号 Lua 目标常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_rules\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("EraRule", "推荐免引号编译规则常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_i18n\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("I18n", "推荐免引号本地化格式常量");
            }

            if (Regex.IsMatch(prefix, @"\badd_generators\s*\((?:[^)]*,\s*)?[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("EraGenerator", "推荐免引号内置生成器常量");
            }

            if (Regex.IsMatch(prefix, @"\.configs\s*\(\s*[A-Za-z_0-9]*$"))
            {
                return BuildConstantEnumItems("ConfigKind", "推荐免引号 .erc 配置块常量");
            }
        }

        // 1. set_target_lua("|")
        if (Regex.IsMatch(prefix, @"\bset_target_lua\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("lua54", LspCompletionItemKind.EnumMember, "Lua 5.4（支持 <const>、原生整数除法 //）", SortText: "0_lua54"),
                new LspCompletionItem("lua52", LspCompletionItemKind.EnumMember, "Lua 5.2（LuaCSharp 默认纯 C# 沙箱目标）", SortText: "1_lua52"),
                new LspCompletionItem("luau", LspCompletionItemKind.EnumMember, "Luau（原生 continue / 复合赋值 / 内联三元）", SortText: "2_luau"),
                new LspCompletionItem("lua53", LspCompletionItemKind.EnumMember, "Lua 5.3（原生 // 与位运算）", SortText: "3_lua53"),
                new LspCompletionItem("luajit", LspCompletionItemKind.EnumMember, "LuaJIT（兼容 5.1 + goto）", SortText: "4_luajit"),
                new LspCompletionItem("lua51", LspCompletionItemKind.EnumMember, "Lua 5.1（MoonSharp 兼容目标）", SortText: "5_lua51"),
            ];
        }

        // 2. add_rules("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_rules\s*\([^)]*""[^""]*$"))
        {
            var items = new List<LspCompletionItem>
            {
                new("era.strict_roles", LspCompletionItemKind.EnumMember, "严格校验 .erc / .ers / .erk 三文件职责分层（ERA217–ERA219）"),
                new("era.strict_warnings", LspCompletionItemKind.EnumMember, "将所有编译警告视为错误"),
                new("era.emit_annotations", LspCompletionItemKind.EnumMember, "在输出的 .lua 中内联 EmmyLua / LuaLS 类型注解"),
                new("era.emit_meta", LspCompletionItemKind.EnumMember, "生成 meta/*.meta.lua 与 .luarc.json 声明文件"),
                new("era.emit_lua", LspCompletionItemKind.EnumMember, "将编译后的 .lua 产物落盘到输出目录"),
                new("era.no_emit_lua", LspCompletionItemKind.EnumMember, "仅静态检查与生成，不写出 .lua 文件"),
                new("era.no_emit_generated", LspCompletionItemKind.EnumMember, "不写出源代码生成器产出的 .g.ers 调试副本"),
                new("era.no_hints", LspCompletionItemKind.EnumMember, "静默所有非阻塞 Info 提示（含 ERA401）"),
                new("mode.debug", LspCompletionItemKind.EnumMember, "注入 DEBUG=true, RELEASE=false"),
                new("mode.release", LspCompletionItemKind.EnumMember, "注入 RELEASE=true, DEBUG=false 并关闭 Info 提示"),
            };
            var seen = new HashSet<string>(items.Select(i => i.Label), StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\brule\s*\(\s*""([^""]+)"""))
            {
                string custom = m.Groups[1].Value;
                if (seen.Add(custom))
                {
                    items.Add(new LspCompletionItem(custom, LspCompletionItemKind.Value, "当前 build.ers 自定义规则", SortText: "0_" + custom));
                }
            }

            return items;
        }

        // 3. add_generators("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_generators\s*\([^)]*""[^""]*$"))
        {
            var items = new List<LspCompletionItem>
            {
                new("era.auto_summary", LspCompletionItemKind.EnumMember, "内置生成器：为 @AutoSummary partial class 自动生成 describe(): string"),
                new("era.erc_catalog", LspCompletionItemKind.EnumMember, "内置生成器：汇总全部 .erc 实体常量目录（CHARA_KEYS 等）"),
            };
            var seen = new HashSet<string>(items.Select(i => i.Label), StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\bgenerator\s*\(\s*""([^""]+)"""))
            {
                string gen = m.Groups[1].Value;
                if (seen.Add(gen))
                {
                    items.Add(new LspCompletionItem(gen, LspCompletionItemKind.Value, "当前文件声明的自定义生成器", SortText: "0_" + gen));
                }
            }

            // 扫描通过 includes("generators/...") 引入的生成器脚本
            string? baseDir = Path.GetDirectoryName(doc.FilePath);
            if (!string.IsNullOrEmpty(baseDir))
            {
                foreach (Match inc in Regex.Matches(doc.Text, @"\bincludes\s*\(\s*""([^""]+)"""))
                {
                    string? p = EraLspWorkspace.ResolveRelativeModulePath(baseDir, inc.Groups[1].Value);
                    string? src = p is not null ? _workspace.GetDocumentText(p) : null;
                    if (src is null) continue;
                    foreach (Match gm in Regex.Matches(src, @"\bgenerator\s*\(\s*""([^""]+)"""))
                    {
                        string gen = gm.Groups[1].Value;
                        if (seen.Add(gen))
                        {
                            items.Add(new LspCompletionItem(gen, LspCompletionItemKind.Value, $"来自 {inc.Groups[1].Value} 的自定义生成器", SortText: "0_" + gen));
                        }
                    }
                }
            }

            return items;
        }

        // 4. add_i18n("...", "|")
        if (Regex.IsMatch(prefix, @"\badd_i18n\s*\([^)]*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("json", LspCompletionItemKind.EnumMember, "ParaTranz JSON 众包翻译格式"),
                new LspCompletionItem("po", LspCompletionItemKind.EnumMember, "GNU Gettext .po 标准本地化格式"),
                new LspCompletionItem("godot_csv", LspCompletionItemKind.EnumMember, "Godot Engine 多语言 CSV 翻译表"),
                new LspCompletionItem("csv", LspCompletionItemKind.EnumMember, "通用逗号分隔 CSV 翻译表"),
                new LspCompletionItem("tsv", LspCompletionItemKind.EnumMember, "通用制表符分隔 TSV 翻译表"),
            ];
        }

        // 5. suppress_diagnostic("...", "|")
        if (Regex.IsMatch(prefix, @"\bsuppress_diagnostic\s*\([^)]*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("ERA214", LspCompletionItemKind.EnumMember, "对象未声明属性拼写警告"),
                new LspCompletionItem("ERA301", LspCompletionItemKind.EnumMember, "本地化台词风格提示"),
                new LspCompletionItem("ERA302", LspCompletionItemKind.EnumMember, "译文占位符缺失警告"),
                new LspCompletionItem("ERA303", LspCompletionItemKind.EnumMember, "译文演出标签不匹配警告"),
                new LspCompletionItem("ERA401", LspCompletionItemKind.EnumMember, "原生 Lua 语法兼容迁移提示"),
            ];
        }

        // 6. has_config("|") / get_config("|") / set_config("|")
        if (Regex.IsMatch(prefix, @"\b(?:has|get|set)_config\s*\(\s*""[^""]*$"))
        {
            var opts = new List<LspCompletionItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Regex.Matches(doc.Text, @"\boption\s*\(\s*""([^""]+)"""))
            {
                string opt = m.Groups[1].Value;
                if (seen.Add(opt))
                {
                    opts.Add(new LspCompletionItem(opt, LspCompletionItemKind.Value, "当前 build.ers 声明的构建开关 option"));
                }
            }

            if (opts.Count > 0) return opts;
        }

        // 7. ctx.configs("|") -> 6 大内置 .erc 配置块类型
        if (Regex.IsMatch(prefix, @"\.configs\s*\(\s*""[^""]*$"))
        {
            return EraLexer.BuiltInConfigKinds.Select(k => new LspCompletionItem(
                k,
                LspCompletionItemKind.EnumMember,
                BuiltInDocs.GetValueOrDefault(k, $".erc 配置块类型 `{k}`"))).ToList();
        }

        // 8. ctx.classes("|") / ctx.functions("|") -> 常用特性名
        if (Regex.IsMatch(prefix, @"\.(?:classes|functions)\s*\(\s*""[^""]*$"))
        {
            return BuiltInDecorators.Select(d => new LspCompletionItem(
                d.Name.TrimStart('@'),
                LspCompletionItemKind.Event,
                d.Detail)).ToList();
        }

        // 9. trans("|", ...) -> 常用舞台转场效果名
        if (Regex.IsMatch(prefix, @"\btrans\s*\(\s*""[^""]*$"))
        {
            return
            [
                new LspCompletionItem("fade", LspCompletionItemKind.EnumMember, "黑场/淡入淡出转场"),
                new LspCompletionItem("dissolve", LspCompletionItemKind.EnumMember, "交叉溶解转场"),
                new LspCompletionItem("slide_left", LspCompletionItemKind.EnumMember, "向左滑动转场"),
                new LspCompletionItem("slide_right", LspCompletionItemKind.EnumMember, "向右滑动转场"),
                new LspCompletionItem("wipe", LspCompletionItemKind.EnumMember, "擦除转场"),
                new LspCompletionItem("flash", LspCompletionItemKind.EnumMember, "闪白转场"),
                new LspCompletionItem("none", LspCompletionItemKind.EnumMember, "无动画直接切换"),
            ];
        }

        return null;
    }

    private static List<LspCompletionItem> BuildConstantEnumItems(string groupName, string categoryDesc)
    {
        if (!EraScript.Runtime.Workspace.EraBuildDslGlobals.BuiltInConstantGroups.TryGetValue(groupName, out var members))
        {
            return [];
        }

        return members.Select(kv => new LspCompletionItem(
            $"{groupName}.{kv.Key}",
            LspCompletionItemKind.EnumMember,
            $"\"{kv.Value}\" — {categoryDesc}",
            SortText: $"0_{kv.Key}")).ToList();
    }

    private static List<LspCompletionItem> MergeStringPresetsWithWorkspaceValues(
        (string Val, string Detail)[] presets,
        IEnumerable<ErcEntityInfo> entities,
        string metadataKey)
    {
        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (val, detail) in presets)
        {
            if (seen.Add(val))
            {
                items.Add(new LspCompletionItem(val, LspCompletionItemKind.EnumMember, detail, SortText: "0_" + val));
            }
        }

        foreach (var e in entities)
        {
            if (e.Metadata.TryGetValue(metadataKey, out var used) && !string.IsNullOrWhiteSpace(used) && seen.Add(used))
            {
                items.Add(new LspCompletionItem(used, LspCompletionItemKind.Value, $"工作区已有值（来自 {Path.GetFileName(e.FilePath)}）", SortText: "1_" + used));
            }
        }

        return items;
    }

    private List<LspCompletionItem> BuildMemberCompletions(EraType rawType, AnalyzedDocument doc, bool allowPrivate = false)
    {
        var type = rawType.UnwrapNullable();
        if (type is TypeParamType { Constraint: not null } tp) type = tp.Constraint.UnwrapNullable();

        var items = new List<LspCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string name, int kind, string detail, string? docText = null, string? insert = null, bool isSnippet = false)
        {
            if (!seen.Add(name)) return;
            items.Add(new LspCompletionItem(
                name,
                kind,
                detail,
                MakeDoc(docText),
                insert,
                isSnippet ? LspInsertTextFormat.Snippet : LspInsertTextFormat.PlainText,
                SortText: (kind == LspCompletionItemKind.Property || kind == LspCompletionItemKind.Field ? "0_" : "1_") + name));
        }

        switch (type)
        {
            case ClassType cls:
                foreach (var (mName, mInfo) in cls.Members)
                {
                    if (mInfo.IsPrivate && !allowPrivate) continue;
                    string docKey = $"{cls.Name}.{mName}";
                    string? docText = BuiltInDocs.GetValueOrDefault(docKey);
                    int kind = mInfo.IsMethod
                        ? LspCompletionItemKind.Method
                        : (mInfo.IsPropertyGetter ? LspCompletionItemKind.Property : LspCompletionItemKind.Field);
                    string? snippet = mInfo.IsMethod && mInfo.Type is FunctionType fn
                        ? BuildCallSnippet(mName, fn)
                        : null;
                    Add(mName, kind, mInfo.Type.ToString(), docText, snippet, snippet is not null);
                }

                break;

            case RecordType rec:
                foreach (var (fName, fType) in rec.Fields)
                {
                    Add(fName, LspCompletionItemKind.Field, fType.ToString());
                }

                break;

            case InterfaceType iface:
                foreach (var (mName, fn) in iface.Methods)
                {
                    Add(mName, LspCompletionItemKind.Method, fn.ToString(), null, BuildCallSnippet(mName, fn), true);
                }

                break;

            case EnumType en:
                foreach (var (mName, val) in en.Members)
                {
                    Add(mName, LspCompletionItemKind.EnumMember, $"{en.Name}.{mName} = {val}");
                }

                break;

            case ObjectShapeType shape:
                foreach (var (fName, fType) in shape.Fields)
                {
                    Add(fName, LspCompletionItemKind.Property, fType.ToString());
                }

                break;

            case ArrayType arr:
                Add("length", LspCompletionItemKind.Property, "int", "数组元素数量。");
                Add("push", LspCompletionItemKind.Method, $"(item: {arr.Element}) => void", "向数组末尾追加元素。", "push(${1:item})", true);
                Add("map", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => R) => R[]", "映射转换数组元素。", "map(x => $0)", true);
                Add("filter", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => {arr}", "按条件过滤数组元素。", "filter(x => $0)", true);
                Add("find", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => {arr.Element}?", "查找首个满足条件的元素。", "find(x => $0)", true);
                Add("some", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => bool", "是否存在任意满足条件的元素。", "some(x => $0)", true);
                Add("every", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => bool) => bool", "是否全部元素都满足条件。", "every(x => $0)", true);
                Add("count", LspCompletionItemKind.Method, $"(fn?: (it: {arr.Element}) => bool) => int", "统计满足条件的元素数量。", "count($0)", true);
                Add("sort_by", LspCompletionItemKind.Method, $"(fn: (it: {arr.Element}) => any) => {arr}", "按键函数返回排序后的新数组。", "sort_by(x => $0)", true);
                break;

            case MapType:
                Add("length", LspCompletionItemKind.Property, "int", "映射键值对数量。");
                break;

            case PrimitiveType { Name: "string" }:
                Add("length", LspCompletionItemKind.Property, "int", "字符串的 UTF-8 字符长度。");
                break;

            case HostObjectType host:
                foreach (var (mName, mType) in host.Members)
                {
                    int kind = mType is FunctionType ? LspCompletionItemKind.Method : LspCompletionItemKind.Property;
                    string? snippet = mType is FunctionType fn ? BuildCallSnippet(mName, fn) : null;
                    Add(mName, kind, mType.ToString(), BuiltInDocs.GetValueOrDefault($"{host.Name}.{mName}"), snippet, snippet is not null);
                }

                if (host.Name == "TalentBag")
                {
                    foreach (var (key, info) in _workspace.Talents)
                    {
                        var valType = info.TalentDefinition?.ValueType ?? EraType.Bool;
                        Add(key, LspCompletionItemKind.Property, valType.ToString(), FormatErcEntityDoc(info));
                    }

                    foreach (string key in doc.Catalog.TalentKeys)
                    {
                        Add(key, LspCompletionItemKind.Property, "bool", $"素質 `{key}`");
                    }
                }
                else if (host.Name == "FlagBag")
                {
                    foreach (var (key, info) in _workspace.Flags)
                    {
                        Add(key, LspCompletionItemKind.Property, info.Metadata.GetValueOrDefault("type", "bool"), FormatErcEntityDoc(info));
                    }
                }

                if (host.IsCharacter && host.AllowedExpressions is not null)
                {
                    foreach (string expr in host.AllowedExpressions.OrderBy(e => e, StringComparer.Ordinal))
                    {
                        Add(expr, LspCompletionItemKind.Method, "(text: string, opts?: any) => void", $"以 `{expr}` 表情输出角色台词。", $"{expr}(\"${{1:台词}}\")", true);
                    }
                }

                break;
        }

        return items;
    }

}
