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
- 实时语法 + 语义诊断（`ERA001`–`ERA401`）；
- 上下文补全（宿主 C# `[EraModule]`/`[EraHostType]` 成员、`.erc` 素質/物品/地点/标志键、`.erk` 角色专属表情白名单与 `@` 指令、`build.ers` DSL）；
- 自动推导类型 **Inlay Hints**、Hover 文档卡片、Signature Help；
- 跨文件 **Go to Definition**、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）、Document Symbols 大纲与 Semantic Tokens；
- **Document Formatting**（`textDocument/formatting`，底层与 `ers fmt` 共享 `EraFormatter`）。

### 1.2 让自定义声明出现在语言服务中

[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.Analysis.cs) 为文档构建 `HostTypeCatalog`，为 `mod.erc` 注册 `EraModManifest`，并补齐未被宿主定义的通用舞台签名。要支持[生成器指南](GENERATORS_AND_LOCALIZATION.md)中的自定义类型，可在嵌入式语言服务中配置同一组声明。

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

在 `recipe("latte")` 下检查 `set_ingredient` 签名。在 `.erk` 中输入 `@` 查看钩子与命令，输入 `@CUTIN "标题", ` 查看第二个参数，在 `@CHOICE` 的 `[` 后检查 `COST`。自定义目录属于所在进程。使用 [VS Code 扩展](../tooling/vscode-erascript/README.md)时可通过 `erascript.lsp.serverPath` 指向已接入这些注册逻辑的服务器。

### 1.3 同步生成三端语法高亮
当修改词法关键字、内置模块或 `.erk` 指令后，运行以下命令一键同步生成 VS Code/Shiki TextMate、CodeMirror 6 与 highlight.js 语法文件：

```powershell
dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars . --format all
```

[EraGrammarSpec](../src/EraScript.Lsp/Grammars/EraGrammarSpec.cs) 使用内置目录生成静态语法。`ConfigureCatalog` 影响文档分析，不会重写编辑器安装包中的语法文件。

如果声明注册入口的项目引用了 `EraScript.Lsp`，可以在打开首个文档之前调用生成的 `ContentRegistry.ConfigureLsp(workspace)`。它追加注册回调，保留已有回调。配置字段别名沿用原字段的类型、必填和范围说明。`params` 函数的悬停签名带有 `...` 标记。

### 1.4 首次打开文件时诊断迟迟未返回

请先确认编辑器打开的是项目目录。客户端未指定根目录时，[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.cs) 从首个文件的目录开始，最多检查五层，寻找 `build.ers`、`.luarc.json` 或 `*.sln`。没有匹配项时就索引文件所在目录。打开大型临时目录中的孤立文件可能导致首次索引耗时较长。

[OmniSharp 端到端用例](../tests/EraScript.Tests/LspServerTests.cs) 在示例项目的 `content/scripts` 下打开虚拟文件，并在 5 秒内等待首条诊断。新增用例时选择小型项目根目录，或使用独立的虚拟子目录，避免索引共享临时目录。若仍然超时，检查 `DidOpen`、工作区索引和 `PublishDiagnostics` 的执行顺序。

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

需要自定义目录、依赖或脚本生成器时，先用工作台构建，检查 `build.Success`，再调用 `EraBundle.FromBuildResult(build, ws.Options.TargetLua)`。包内按单元保存虚拟路径、文件类型、Lua 源码与 SourceMap。加载会跳过 EraScript 前端，VM 仍会执行 Lua。翻译、媒体和宿主函数需单独提供。详见 [EraBundle.cs](../src/EraScript/Packaging/EraBundle.cs)。
