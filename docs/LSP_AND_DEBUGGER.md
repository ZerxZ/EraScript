# IDE 工具链（LSP / Formatter）、源码级 DAP 调试器与离线预编译打包指南

本指南介绍如何在 VS Code / JetBrains Rider 中接入 `EraScript.Lsp`、统一格式化源码、使用 `EraDebugger` / DAP 进行源码级断点调试，以及使用 `EraBundle` 构建发布期零解析预编译包。

---

## 1. 语言服务器 `EraScript.Lsp` 与三端高亮

### 1.1 支持的 LSP 3.17 能力
- 实时语法 + 语义诊断（`ERA001`–`ERA401`）；
- 上下文补全（宿主 C# `[EraModule]`/`[EraHostType]` 成员、`.erc` 素質/物品/地点/标志键、`.erk` 角色专属表情白名单与 `@` 指令、`build.ers` DSL）；
- 自动推导类型 **Inlay Hints**、Hover 文档卡片、Signature Help；
- 跨文件 **Go to Definition**、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）、Document Symbols 大纲与 Semantic Tokens；
- **Document Formatting**（`textDocument/formatting`，底层与 `ers fmt` 共享 `EraFormatter`）。

### 1.2 同步生成三端语法高亮
当修改词法关键字、内置模块或 `.erk` 指令后，运行以下命令一键同步生成 VS Code/Shiki TextMate、CodeMirror 6 与 highlight.js 语法文件：

```powershell
dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars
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

通过 CLI 启动本地 TCP 或 Stdio DAP 适配器：

```powershell
ers dap --port 4711
```

---

## 4. 发布期离线预编译与零 IO 嵌入（`EraBundle` / `ers pack`）

发布游戏时无需携带源码或在启动时重复执行词法/语法/类型分析：

```powershell
# 1) 打包为紧凑二进制包 (.erabundle，零 JSON、零反射)
ers pack content/ --out dist/game.erabundle --target lua54

# 2) 或直接生成可编译进主程序 PE .rdata 段的 C# ReadOnlySpan<byte> 源码（100% NativeAOT 友好）
ers pack content/ --out Generated/EmbeddedContent.g.cs --namespace MyGame.Content --class EmbeddedContent
```

宿主侧一行代码即可零解析、零磁盘 IO 完成加载（且依然完整保留运行期报错的 `EraSourceMap` 行号还原）：

```csharp
var bundle = EmbeddedContent.Load(); // EraBundle.FromBytes(EmbeddedContent.Data)
await runtime.LoadBundleAsync(bundle);
```
