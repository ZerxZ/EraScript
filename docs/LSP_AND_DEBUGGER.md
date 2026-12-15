# IDE 工具链（LSP / Formatter）、源码级 DAP 调试器与离线预编译打包指南

以下命令从仓库根执行。已安装本地工具时可用 `ers` 简写，否则用 `dotnet run --project src/EraScript.Cli --` 代替命令开头的 `ers`。命令和选项以 [EraCliRunner](../src/EraScript.Cli/EraCliRunner.cs) 与[扩展命令](../src/EraScript.Cli/EraCliRunner.Extended.cs) 为准。

```powershell
dotnet run --project src/EraScript.Cli -- --help
dotnet run --project src/EraScript.Cli -- check example/content/data --json
```

| 命令 | 输入与行为 |
| --- | --- |
| `ers check <dir> [--strict] [--json]` | 递归检查目录。`--strict` 同时启用严格文件分层和警告视作错误 |
| `ers build <dir> --out dist` | 优先执行目录中的 `build.ers`。直接扫描目录时可用 `--no-build-script --target lua52 --i18n json,po` |
| `ers run <file.ers> --backend luacsharp` | 单文件运行，另可选 `nlua`、`moonsharp`、`nulua-lua54`、`nulua-luau` |
| `ers i18n extract <dir> --out strings.po` | 按目录提取词条，`convert <input> <output>` 转换格式，`validate <译文> [原文]` 检查译文 |

`check`、`pack` 和 `i18n extract` 直接收集目录里的 `.erc`、`.ers` 和 `.erk`。这些命令不会执行 `build.ers` 的文件筛选或注册游戏宿主。对星光咖啡馆示例，用 `example/content/data` 做目录检查，用[示例程序](../example/README.md)验证完整项目。

## 1. 语言服务器 `EraScript.Lsp` 与三端高亮

### 1.1 支持的 LSP 3.17 能力
- `.erk` 输入 `@TEXT` 可补全键与缩进正文，悬停查看语义。文档大纲以常量列出各键。静态正文没有可执行 Lua 行，断点应设在演出段落中。
- 单行写 `@TEXT reply: 在店里等你`，多项短文案用 `texts` 片段。台词输入 `{#` 补全本文件的键。悬停查看原文，跳转、查找引用和重命名以完整的点分键为单位。重命名会影响翻译键和宿主按名称读取的代码，请同步核对。
- 在行首选择 `mei:` 片段可以插入连续发言。缩进块内输入 `.` 时，补全和悬停按外层角色查找表情，嵌套条件里也有效。断点可设在实际台词行。
- 输入 `mei,lin.` 或在合说块内输入 `.`，补全只列出两人都支持的表情。`@CALL` 和 `@JUMP` 可以补全同文件后文声明的段落。
- 在角色台词后输入空格和 `[` 会同时提供节奏标签和 `ID`、`VOICE`、`SPEED`、`AUTO`、`AS`、`LOG` 等参数。输入逗号后过滤已经写过的键。`@CHOICE` 仍只列出选项元数据。
- `[-]` 和 `[PAUSE]` 等待玩家输入，`[WAIT 0.3]` 等待 0.3 秒。正文末尾的 `[>]` 省略默认确认，例如 `好。[>] [ID: cafe.ok]`。旧稿替换顺序见[句内节奏](ERASCRIPT_SPEC.md#台词-id配音与句内节奏)。
- 演出段落里补全 `@RETURN` 可提前结束，写到段尾即可省略。`@SHOW aria smile left` 按空白切换参数提示，`@CAPTION 三天后，旧车站。` 将整行当作正文。紧接指令的括号可以传表达式，如 `@CAPTION(message)`。补全来自目录，运行时由宿主分别[安装舞台组件](CSHARP_INTEROP.md)。
- 实时语法 + 语义诊断（`ERA001`–`ERA401`）；
- 上下文补全（宿主 C# `[EraModule]`/`[EraHostType]` 成员、`.erc` 素質/物品/地点/标志键、`.erk` 角色专属表情白名单与 `@` 指令、`build.ers` DSL）；
- 自动推导类型 **Inlay Hints**、Hover 文档卡片、Signature Help；
- 跨文件 **Go to Definition**、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）、Document Symbols 大纲与 Semantic Tokens；
- **Document Formatting**（`textDocument/formatting`，底层与 `ers fmt` 共享 `EraFormatter`）。

### 1.2 让自定义声明出现在语言服务中

[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.Catalog.cs) 为文档构建 `HostTypeCatalog`，为 `mod.erc` 注册 `EraModManifest`，并补齐未被宿主定义的通用舞台签名。要支持[生成器指南](GENERATORS_AND_LOCALIZATION.md)中的自定义类型，可在嵌入式语言服务中配置同一组声明。

```csharp
var workspace = new EraLspWorkspace
{
    ConfigureCatalog = catalog =>
    {
        RecipeConfig.RegisterToCatalog(catalog);
        Configure(catalog); // 注册 DuelTurnContext、DuelTurnHook 和 DuelStageCommands
    }
};
```

在编辑器中打开下面两份文档即可检查配方目录。新建文档还没有写入磁盘时也可以测试。

```erc
// base.erc
配方("latte")
    set_name("拿铁")
    set_ingredient("milk", 2)
```

```erc
// iced.erc
recipe("iced")
    extends("latte")
```

- 输入 `配` 可选择别名片段。悬停 `set_ingredient` 和输入第二个参数时会看到同一份字段说明。`defaults("配方")` 使用 `recipe` 的动词，并提示 `defaults_end()`。
- 在 `extends` 的第一个参数中补全 `latte`，跳转到 `base.erc` 的键名。在这个键名上重命名会更新同类配置的声明和 `extends` / `inherit`。同名的 `item` 和普通字符串保持原样。对于宿主自己约定的跨类型字符串引用，仍需单独检查。
- 在 `.erk` 中输入 `@` 查看公开指令。输入动作别名时，签名保留该拼写。`@CUTIN "标题", ` 和 `@CUTIN("标题", ` 都会选中第二个参数。钩子的具名参数可以改变顺序，提示使用当前钩子的说明。在 `@CHOICE` 的 `[` 后可以检查 `COST`。
- 在 `.ers` 中检查 `Result<int, string>` 的 `unwrap_or`，其 `fallback` 参数应为 `int`。数组和 `Result` 的成员类型与编译器共享。`params` 在签名和悬停里均显示 `...`。
- 角色显式指定 `set_expressions` 后，`.erk` 的发言片段和 `.ers` 的成员补全使用该角色的表情集合。`world.flags` 的成员会显示配置中声明的类型。
- 在 `build.ers` 中输入 `add_rules(` 查看 `EraRule` 常量，输入 `add_rules("` 查看相应字符串。两种写法共用运行时的构建常量表。

自定义目录属于所在进程。使用 [VS Code 扩展](../tooling/vscode-erascript/README.md)时可通过 `erascript.lsp.serverPath` 指向已接入这些注册逻辑的服务器。也可以在打开首个文档前调用生成的 `ContentRegistry.ConfigureLsp(workspace)` 追加注册回调。配置字段别名沿用原字段的类型、必填和范围说明。

### 1.3 同步生成三端语法高亮
当修改词法关键字、内置模块或 `.erk` 指令后，运行以下命令一键同步生成 VS Code/Shiki TextMate、CodeMirror 6 与 highlight.js 语法文件：

```powershell
dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars . --format all
```

[EraGrammarSpec](../src/EraScript.Lsp/Grammars/EraGrammarSpec.cs) 使用内置目录生成静态语法。`ConfigureCatalog` 影响文档分析，不会重写编辑器安装包中的语法文件。

### 1.4 首次打开文件时诊断迟迟未返回

请先确认编辑器打开的是项目目录。客户端未指定根目录时，[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.cs) 从首个文件的目录开始，最多检查五层，寻找 `build.ers`、`.luarc.json` 或 `*.sln`。没有匹配项时就索引文件所在目录。打开大型临时目录中的孤立文件可能导致首次索引耗时较长。

[目录扫描](../src/EraScript.Lsp/Services/LspWorkspaceScanner.cs)跳过重解析点和 `bin`、`obj`、`node_modules` 等输出或依赖目录。`dist` 下仅收集 `meta` 顶层的 `*.meta.lua` 声明。显式打开但尚未保存的 Era 文件也会参与查找引用。

[OmniSharp 端到端用例](../tests/EraScript.Tests/LspServerTests.cs) 在示例项目的 `content/scripts` 下打开虚拟文件，并在 5 秒内等待首条诊断。新增用例时选择小型项目根目录，或使用独立的虚拟子目录，避免索引共享临时目录。若仍然超时，检查 `DidOpen`、工作区索引和 `PublishDiagnostics` 的执行顺序。

### 1.5 跨文件更新与路径解析

在同一项目中打开下面两个文件。保持 `main.ers` 不动，只编辑 `library.ers`。

```ers
// library.ers
export const score = 1
```

```ers
// main.ers
import { score } from "./library"
export const total = score
```

把 `score` 改名为 `points`，引用方会收到 `ERA221`。把名字改回来，诊断会清空。新建但尚未保存的文件也可用于导入补全和跳转。关闭文件后恢复磁盘内容。若磁盘上没有这个文件，语言服务会重新查找其他候选。

- [候选规则](../src/EraScript/FileSystem/ImportCandidates.cs)先尝试原路径，再依次尝试 `.ers`、`.lua`、`.erc` 和 `.erk`。`./`、`../` 只相对于当前文件解析。无前缀路径先查工作区根，再查同目录。`@alias/path` 需要可用的挂载，挂载内部的相对导入留在该挂载内。
- [文件查询](../src/EraScript.Lsp/Services/Modules/LspProjectFiles.cs)通过 VFS 检查路径。补全、路径跳转和分析遵守同一边界。VS Code 扩展只同步三种 Era 文档的编辑缓冲区。原生 Lua 文件保存后通过文件监听通知刷新。嵌入式宿主也可通过 `OpenDocument`、`UpdateDocument`、`CloseDocument` 管理 Lua 缓冲区，对外部磁盘变更调用 `OnFileChangedOnDisk`。
- [缓存](../src/EraScript.Lsp/Services/Modules/LspDocumentCache.cs)记录选中的目标和它之前未命中的候选。改动普通脚本时，失效范围沿反向依赖传播。编辑 `.erc`、变更宿主声明或 Lua 元数据可能影响全局符号，需要重建工作区索引。更新工作区根、外部挂载或宿主目录回调也会重置分析缓存。

可以用以下命令验证[模块同步](../tests/EraScript.Tests/LspModuleTests.cs)、[描述符查询](../tests/EraScript.Tests/LspDescriptorTests.cs)与[客户端协议](../tests/EraScript.Tests/LspServerTests.cs)。

```powershell
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj --filter "FullyQualifiedName~LspModuleTests|FullyQualifiedName~LspDescriptorTests|FullyQualifiedName~LspServerTests"
```

---

## 2. 统一源码格式化器（`ers fmt`）

```powershell
# 格式化整个目录（保留 //、--、/* */ 注释与空行节奏，严格幂等）
ers fmt content/

# CI 模式：仅检查是否存在未格式化文件（有差异返回退出码 1）
ers fmt content/ --check
```

---

## 3. 源码级断点调试器（`EraDebugger` & `EraDapSession`）

`EraScript.Debugging` 提供协议无关的 [EraDebugger.cs](../src/EraScript/Debugging/EraDebugger.cs) 与标准 DAP 协议会话 [EraDapServer.cs](../src/EraScript/Debugging/EraDapServer.cs)：

- **真实 `.ers` / `.erk` 行号与变量反混淆**：依托 `EraSourceMap` 自动将 Lua 行号映射回源文件行号，并将 `_u_xxxx` 还原为中文/Unicode 变量名；
- **完整步进与条件断点**：支持行断点、`ConditionEvaluator` 条件断点、`Continue`、`StepIn`、`StepOver`、`StepOut`、`Pause` 与多帧调用栈检视；
- **IDE 断连防死锁保护**：若 VS Code / Rider 异常断开连接，`DetachClient()` 会立即唤醒被挂起的虚拟机线程并将后续断点自动降级为无开销 no-op，绝不卡死游戏主循环。

宿主需把 `EraDapSession` 与执行端接到同一个 `EraDebugger`。注册 `RegisterSourceMap`，在函数出入时调用 `PushFrame` / `PopFrame`，执行到行时等待 `OnLineAsync(filePath, line, isLuaLine: true, currentLocals: locals)`。若提供的是源文件行号，使用 `isLuaLine: false`。条件表达式求值由宿主的 `ConditionEvaluator` 实现。可对照 [DAP 测试](../tests/EraScript.Tests/RoadmapV04ToV10Tests.cs)。

CLI 省略 `--port` 时使用标准输入输出。指定端口后在本机回环地址接受一次 TCP 会话。该命令只启动协议会话，运行中的游戏还需自行上报执行位置和变量。

```powershell
ers dap --port 4711
```

---

## 4. 打包和加载 EraBundle

以下示例打包数据目录，使用与 `EraRuntime` 匹配的 Lua 5.2。`--out` 以 `.cs` 结尾时生成 C#，其他扩展名输出二进制。

```powershell
ers pack example/content/data --out dist/data.erabundle --target lua52
ers pack example/content/data --out dist/CafeData.g.cs --target lua52 --namespace Cafe.Content --class CafeData
```

将生成的 C# 文件包含在宿主工程中，或直接读取二进制文件。两种路径最终都把 `EraBundle` 传给 `LoadBundleAsync`。

```csharp
using var runtime = new EraRuntime();
var bundle = Cafe.Content.CafeData.Load();
// 读取文件时改用 EraBundle.FromBytes(File.ReadAllBytes("dist/data.erabundle"))
await runtime.LoadBundleAsync(bundle);
```

需要自定义目录、依赖或脚本生成器时，先用工作台构建，检查 `build.Success`，再调用 `EraBundle.FromBuildResult(build, ws.Options.TargetLua)`。包内按单元保存虚拟路径、文件类型、Lua 源码与 SourceMap。含 `@TEXT` 的包使用 ERAB v2，额外保存每个单元的 `EraBundleEntry.KojoTexts`（键、原文和段头位置），可在加载 VM 前读取。无静态台词时仍输出 v1。新版读取器同时接受 v1 和 v2，发布 v2 前请先升级宿主读取器。加载会跳过 EraScript 前端，VM 仍会执行 Lua。翻译、媒体和宿主函数需单独提供。详见 [EraBundle.cs](../src/EraScript/Packaging/EraBundle.cs)。
