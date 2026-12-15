using EraScript.Semantics;

namespace EraScript.Lsp.Services.Scripting;

internal static class ScriptDocumentation
{
    internal static readonly Dictionary<string, string> BuiltInDocs = new(StringComparer.Ordinal)
    {
        // 内置类型与 StringBuilder
        ["Result"] = "内置零异常错误传播容器 `Result<T, E>`，配合 `Ok(value)`、`Err(error)` 与后缀 `?` 运算符使用。",
        ["Ok"] = "构造成功态 `Result<T, E>` 值。",
        ["Err"] = "构造错误态 `Result<T, E>` 值。",
        ["StringBuilder"] = "内置零 Lua 标准库依赖的高性能字符串构建器（分治归并 $O(N \\log N)$ + 结果缓存），专为代码生成与多行文本排版设计。",
        ["StringBuilder.length"] = "当前已写入的 UTF-8 字符（Rune）总数（只读）。",
        ["StringBuilder.is_empty"] = "缓冲区是否为空（只读）。",
        ["StringBuilder.indent_level"] = "当前缩进层级（只读，每级 4 空格）。",
        ["StringBuilder.append"] = "追加任意值并返回 `this`（支持链式调用）。",
        ["StringBuilder.append_line"] = "追加可选内容及换行符 `\\n`，返回 `this`。",
        ["StringBuilder.append_join"] = "使用分隔符 `sep` 连接数组/列表 `items` 并追加，返回 `this`。",
        ["StringBuilder.append_lines"] = "逐行追加数组/列表中的每一项（每项后自动换行），返回 `this`。",
        ["StringBuilder.append_indent"] = "先写入当前缩进空格，再追加可选内容，返回 `this`。",
        ["StringBuilder.append_indent_line"] = "先写入当前缩进空格，再追加可选内容并换行，返回 `this`。",
        ["StringBuilder.indent"] = "增加缩进层级（默认 +1），返回 `this`。",
        ["StringBuilder.dedent"] = "减少缩进层级（默认 -1，不低于 0），返回 `this`。",
        ["StringBuilder.clear"] = "清空缓冲区并重置缩进层级为 0，返回 `this`。",
        ["StringBuilder.to_string"] = "归并输出最终字符串（带内部缓存）。",

        // 领域核心对象（舞台演出函数与 .erk 口上指令文档全部由 [EraKojoLibrary] / [EraKojoHook] 源生成器单点真源提供）
        ["Chara"] = "角色实体对象，包含属性（`name`/`call_name`/`favor`/`stamina`/`energy`）、素質袋 `talents`、标志袋 `flags` 与表情对话方法（如 `smile(...)`）。",
        ["World"] = "全局世界状态对象，包含 `day`、`dp`、`slot`、`location` 与全局标志袋 `flags`。",

        // build.ers Xmake DSL
        ["set_project"] = "【build.ers】设置当前工作台项目名，并重置作用域至根描述域。",
        ["set_version"] = "【build.ers】设置版本号（如 `\"0.2.0\"`）。",
        ["set_target_lua"] = "【build.ers】设置目标 Lua 标准（`lua51` / `luajit` / `lua52` / `lua53` / `lua54` / `luau`）。",
        ["set_outdir"] = "【build.ers】设置构建产物输出目录及是否落盘 `.lua` 文件。",
        ["add_rules"] = "【build.ers】启用内置或自定义编译规则（如 `era.strict_roles`、`era.emit_annotations`、`era.emit_meta`）。",
        ["add_defines"] = "【build.ers】注入编译期常量宏（供 `#assert` / `#run` 使用）。",
        ["add_files"] = "【build.ers】按 Glob 模式添加参与编译的 `.erc` / `.ers` / `.erk` 文件。",
        ["remove_files"] = "【build.ers】从已添加的文件集合中排除匹配 Glob 的文件。",
        ["add_generators"] = "【build.ers】为当前目标启用源代码生成器（如 `era.auto_summary`、`era.erc_catalog` 或自定义生成器）。",
        ["add_i18n"] = "【build.ers】启用多格式本地化导出（`json` / `po` / `csv` / `tsv` / `godot_csv`）。",
        ["includes"] = "【build.ers】引入其他工作台或生成器脚本。",
        ["target"] = "【build.ers】开启一个构建目标作用域（与 `target_end()` 配对）。",
        ["target_end"] = "【build.ers】结束当前 `target(...)` 作用域。",
        ["option"] = "【build.ers】声明一个可配置的构建开关选项（与 `option_end()` 配对）。",
        ["option_end"] = "【build.ers】结束当前 `option(...)` 作用域。",
        ["rule"] = "【build.ers】声明一个可复用的构建规则（与 `rule_end()` 配对）。",
        ["rule_end"] = "【build.ers】结束当前 `rule(...)` 作用域。",
        ["generator"] = "【build.ers】声明一个自定义纯 EraScript 源代码生成器（与 `generator_end()` 配对）。",
        ["generator_end"] = "【build.ers】结束当前 `generator(...)` 作用域。",
        ["on_generate"] = "【build.ers】注册源代码生成回调 `ctx => { ... }`，读取项目 AST 并调用 `ctx.add_source(...)` 产出强类型源码。",
        ["has_config"] = "【build.ers】判断某 `option(...)` 开关是否为真。",
        ["get_config"] = "【build.ers】读取某 `option(...)` 的当前配置值。",
        ["set_default"] = "【build.ers】设置构建选项的默认值。",
    };

    internal static string? ResolveSymbolDocumentation(HostTypeCatalog catalog, string symbolName)
    {
        if (BuiltInDocs.TryGetValue(symbolName, out var doc)) return doc;
        if (catalog.KojoCatalog.CommandsByFunction.TryGetValue(symbolName, out var cmd)) return cmd.Documentation;
        return null;
    }

    internal static readonly (string Name, string Detail, string Snippet)[] GeneratorDecorators =
    [
        ("@AutoSummary", "内置源代码生成器：为 partial class 自动生成 `public describe(): string`", "@AutoSummary"),
        ("@AutoSnapshot", "自定义源代码生成器：为 partial class 自动生成 `to_snapshot()` 与 `snapshot_fields()`", "@AutoSnapshot"),
    ];
}
