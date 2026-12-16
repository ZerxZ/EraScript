using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;
using static EraScript.Lsp.Services.Scripting.ScriptDocumentation;

namespace EraScript.Lsp.Services.Scripting;

internal sealed class ScriptCompletions(EraLspWorkspace workspace, ScriptTypeResolver types, ScriptMembers members)
{
    private readonly ScriptArguments _arguments = new(workspace);

    private static readonly (string Name, string Detail, string? Snippet)[] ErsKeywords =
    [
        ("const", "声明不可变常量", "const ${1:name} = $0"),
        ("let", "声明可变变量", "let ${1:name} = $0"),
        ("function", "声明函数", "function ${1:name}(${2:params}) {\n    $0\n}"),
        ("export", "导出模块符号", null),
        ("import", "导入其他模块导出符号", "import { ${1:Symbol} } from \"./${2:module}.ers\""),
        ("from", "指定 import 模块路径", null),
        ("class", "声明类（支持主构造与接口实现）", "class ${1:Name}(${2:public field: string}) {\n    $0\n}"),
        ("partial", "声明可跨文件/生成器合并的分部类型", "partial class ${1:Name} {\n    $0\n}"),
        ("record", "声明不可变记录值类型（支持 with 复制）", "record ${1:Name}(${2:field: string})"),
        ("interface", "声明结构化接口契约", "interface ${1:IName} {\n    ${2:method}(): ${3:void}\n}"),
        ("enum", "声明强类型枚举", "enum ${1:Name} {\n    ${2:Member},\n}"),
        ("new", "构造类或内置对象实例", "new ${1:StringBuilder}($0)"),
        ("this", "当前类实例引用", null),
        ("public", "公开成员访问修饰符", null),
        ("private", "私有成员访问修饰符", null),
        ("readonly", "只读字段修饰符", null),
        ("static", "静态成员修饰符", null),
        ("get", "只读计算属性访问器", "public get ${1:prop}: ${2:bool} => $0"),
        ("if", "条件分支语句", "if (${1:cond}) {\n    $0\n}"),
        ("else", "条件否则分支", null),
        ("switch", "模式匹配分支（支持 #complete / #through）", "switch (${1:value}) {\n    case ${2:_}:\n        $0\n}"),
        ("case", "switch 匹配分支", null),
        ("when", "模式匹配守卫条件", null),
        ("with", "不可变 record 属性覆写拷贝", "with { ${1:field}: ${2:value} }"),
        ("for", "增强迭代循环（隐式 it / it_index，支持 < 逆序）", "for (${1:items}) {\n    $0\n}"),
        ("while", "条件循环语句", "while (${1:cond}) {\n    $0\n}"),
        ("return", "函数返回语句", null),
        ("break", "跳出当前循环", null),
        ("continue", "继续下一轮循环", null),
        ("defer", "作用域退出时逆序执行的延迟清理语句（Jai）", "defer $0"),
        ("using", "将对象成员展开引入当前词法作用域（Jai）", "using $0"),
        ("in", "零分配成员包含检查（`x in arr`）", null),
        ("not", "逻辑取反 / `not in`", null),
        ("is", "空值判断（`is null` / `is not null`）", null),
        ("true", "布尔真字面量", null),
        ("false", "布尔假字面量", null),
        ("null", "空值字面量", null),
    ];

    private static readonly (string Name, string Detail, string Snippet)[] Directives =
    [
        ("#assert", "编译期静态断言（条件为假直接阻断编译）", "#assert(${1:cond}, \"${2:message}\")"),
        ("#run", "编译期常量求值表达式", "#run (${1:expr})"),
        ("#complete", "强制枚举 switch 穷尽检查（漏分支报错）", "#complete"),
        ("#through", "显式级联穿透到下一个 switch case（Jai）", "#through"),
    ];

    internal LspCompletionList Complete(AnalyzedDocument doc, LspPosition pos, string prefix)
    {
        // 0. 已知字符串实参白名单补全（build.ers / 生成器 / 舞台函数，防止手填字符串拼错）
        var scriptStrItems = _arguments.Complete(doc, prefix);
        if (scriptStrItems is not null)
        {
            return new LspCompletionList(false, scriptStrItems);
        }

        // 1. 成员访问补全（支持单行 `sb.` 与多行链式 `sb.append_line("x")\n  .indent()\n  .`）
        if (TryExtractMemberAccessReceiverMultiline(doc.Lines, pos.Line, prefix, out string receiverExpr))
        {
            var receiverType = types.ResolveExpressionTypeForCursor(doc, pos.Line, receiverExpr);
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
            var targetType = types.ResolveExpressionTypeForCursor(doc, pos.Line, withMatch.Groups[1].Value);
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

        // 4. 装饰器 @...（源代码生成器装饰器 + [EraKojoHook] 源生成口上钩子装饰器）
        if (Regex.IsMatch(prefix, @"@[\p{L}\p{Nd}_]*$"))
        {
            var items = GeneratorDecorators.Select(d => new LspCompletionItem(
                d.Name,
                LspCompletionItemKind.Event,
                d.Detail,
                null,
                d.Snippet.TrimStart('@'),
                LspInsertTextFormat.Snippet,
                FilterText: d.Name)).ToList();

            foreach (var directive in doc.Catalog.KojoCatalog.ControlDirectives)
            {
                if (directive.Kind is not (EraKojoDirectiveKind.EventTags or EraKojoDirectiveKind.FileTags)) continue;
                string label = "@" + directive.Name;
                items.Add(new(label, LspCompletionItemKind.Keyword, directive.Detail,
                    MakeDoc(directive.Documentation), directive.SnippetWithoutAt, LspInsertTextFormat.Snippet,
                    FilterText: label));
            }
            foreach (var h in doc.Catalog.KojoCatalog.Hooks)
            {
                if (!h.IncludeInScriptDecorators) continue;
                string label = "@" + h.CanonicalName;
                items.Add(new LspCompletionItem(
                    label,
                    LspCompletionItemKind.Event,
                    h.Detail,
                    MakeDoc(h.Documentation),
                    h.ScriptDecoratorSnippet.TrimStart('@'),
                    LspInsertTextFormat.Snippet,
                    FilterText: label));
            }

            return new LspCompletionList(false, items);
        }

        // 5. `new |` 优先补全可实例化类（StringBuilder + 当前与导入的类）
        if (Regex.IsMatch(prefix, @"\bnew\s+[A-Za-z_0-9]*$"))
        {
            var ctorItems = new List<LspCompletionItem>();
            foreach (var (name, t) in types.CollectAllKnownTypes(doc))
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
            foreach (var (name, t) in types.CollectAllKnownTypes(doc))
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
        var scopeSymbols = types.CollectScopeSymbols(doc, pos.Line);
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
        foreach (var (name, t) in types.CollectAllKnownTypes(doc))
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
            string? docText = ResolveSymbolDocumentation(doc.Catalog, name);
            if (docText is null && workspace.Characters.TryGetValue(name, out var charaInfo))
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

    private List<LspCompletionItem> BuildMemberCompletions(EraType receiver, AnalyzedDocument doc, bool allowPrivate)
    {
        var type = ScriptMembers.Receiver(receiver);
        var items = new List<LspCompletionItem>();
        foreach (var member in members.Visible(type, doc, allowPrivate))
        {
            string name = member.Name;
            string detail = type is EnumType en ? $"{en.Name}.{name} = {en.Members[name]}" : member.Type.ToString();
            string? snippet = member.Type is FunctionType fn && member.Kind == LspCompletionItemKind.Method
                ? MethodSnippet(type, name, fn) : null;
            bool field = member.Kind is LspCompletionItemKind.Field or LspCompletionItemKind.Property;
            items.Add(new(name, member.Kind, detail, MakeDoc(members.Documentation(type, name)), snippet,
                snippet is null ? LspInsertTextFormat.PlainText : LspInsertTextFormat.Snippet,
                SortText: (field ? "0_" : "1_") + name));
        }

        return items;
    }

    private static string MethodSnippet(EraType type, string name, FunctionType fn)
    {
        if (type is HostObjectType { IsCharacter: true } host && host.AllowedExpressions?.Contains(name) == true)
            return $"{name}(\"${{1:台词}}\")";
        if (type is ArrayType && fn.Parameters is [{ Name: "fn", Optional: false }])
            return $"{name}(x => $0)";
        var reqParams = fn.Parameters.Where(p => !p.Optional).ToArray();
        if (reqParams.Length == 0)
        {
            return fn.Parameters.Count == 0 ? $"{name}()" : $"{name}($0)";
        }

        var parts = reqParams.Select((p, idx) => $"${{{idx + 1}:{p.Name}}}");
        return $"{name}({string.Join(", ", parts)})";
    }
}
