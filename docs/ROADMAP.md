# EraScript 项目库演进路线图（v0.1 → v1.0）

本文档规划独立开源库 **`EraScript`（`.ers`）** 从当前可用核心（`v0.1`）演进至生产级稳定版（`v1.0`）的阶段目标、架构里程碑、包拆分规划、验收标准（DoD）以及与下游宿主项目（如 `EgoPro` / Godot / 独立 .NET 游戏引擎）的解耦协作节奏。

> **核心原则**：`EraScript` 始终保持 **100% 引擎无关、零 Lua 标准库沙箱、零反射单点真源、动态书写体验与静态类型提示并重**，绝不向核心库渗入任何特定游戏或引擎（Godot/Unity）的业务逻辑。

---

## 演进总览

```mermaid
flowchart LR
    V01["v0.1 ✅<br/>编译器内核 + 泛型推导<br/>6 Lua目标 + 3 VM后端"] --> V02["v0.2<br/>跨文件模块图 + 错误恢复<br/>沙箱配额 + 跨后端生成器"]
    V02 --> V03["v0.3<br/>协程调度 + 双向序列化<br/>增量热重载 + CLI 工具"]
    V03 --> V04["v0.4<br/>IDE 工具链<br/>LSP + 高亮 + Formatter"]
    V04 --> V05["v0.5<br/>源码级调试器 DAP<br/>AOT/字节码 + 性能基准"]
    V05 --> V10["v1.0<br/>契约冻结 + NuGet 矩阵<br/>跨平台 CI + 官方文档站"]
```

---

## v0.1：编译器内核与多后端 MVP（已完成 ✅）

**定位**：验证语言表达力、类型推导、多目标 Lua 代码生成、多 VM 零标准库沙箱与 Roslyn 源生成器全链路跑通。

- **已交付能力**：
  - 两段式 `ReadOnlySpan<char>` `EraLexer` + `Pidgin` `EraParser` + 不可变 `sealed record` AST；
  - 融合语法：现代 C# 12–14（`[Attribute]`、主构造 `class`、`record` + `with`、`interface`、`enum`、空安全 `?.`/`??`/`??=` 与流窄化、切片 `[^1]`/`[a..b]`）、Jai（`defer`、`using`、增强 `for`、`#assert`/`#run`、`#complete`/`#through`）、JS/TS & YueScript（`|>`、链式比较、零分配 `in`、列表推导、解构/展开）；
  - **渐进式全自动类型推导 + 一等公民擦除泛型**：类型标注完全非强制、无标注多态函数调用点特化、对象字面量动态扩展形状与 `ERA214` 提示、泛型函数/记录/类/方法/接口/约束（`ERA215`/`ERA216`）、内建 `Map<K, V>`、`InferredTypeHint` 元数据；
  - **6 大 `LuaTarget`**：`Lua51`、`LuaJIT`、`Lua52`、`Lua53`、`Lua54`（`<const>`）、`Luau`（原生 `continue`/复合赋值/内联三元）；
  - **3 大零 Lua 标准库沙箱后端**：`EraScript.Runtime`（`LuaCSharp`，支持脚本零 `await` 异步挂起）、`EraScript.Runtime.NLua`（C Lua 5.4）、`EraScript.Runtime.MoonSharp`（`CoreModules.None`），共享 `IEraLuaBackend` + `EraEngine`；
  - **Roslyn 零反射增量源生成器**（`EraScript.Generators`）：类级 `[EraModule]`/`[EraGlobal]`/`[EraHostType]` 自动转 `snake_case` 与剥离 `Async`；
  - **`EraWorkspace` + `build.ers`** 元编程工作台与 **5 种多格式本地化编解码**（ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot `.csv`）及占位符/标签校验（`ERA302`/`ERA303`）；
  - **三文件独立分层架构（`.erc` / `.erk` / `.ers`）**：`.erc` 角色/静态配置（`ERA217`）、`.erk` 角色口上与路径自动绑定（`ERA218` + `kojo.<chara>` ParaTranz 上下文）、`.ers` 通用脚本与可选严格分离（`ERA219`）；`EraWorkspace` 自动按 `.erc → .ers → .erk` 分层编译并将 `.erc` 的 `trait`/`chara` 同步注入编译器白名单；
  - **原生 Lua 生态双向融合（零 `.d.ers`）**：原生解析 `.luarc.json`（`LuaRcConfig`）、自动推导 EmmyLua/LuaLS `---@meta` 与纯无注解 `.lua` 模块（`LuaAnnotationLoader`）、按需加载 Lua 标准内置库签名（`LuaStdLibCatalog`），并支持导出标准 `---@meta` Lua、`.luarc.json` 与内联 EmmyLua/LuaLS 注解的 `.lua` 产物（`LuaAnnotationEmitter`）；
  - **`.ers` 原生 Lua 兼容（合法但不推荐）、`.erc`/`.erk` 领域中日关键字归一化与零业务耦合宿主扩展**：`.ers` 兼容标准 Lua 语法（`local`/`then...end`/`for ... do ... end`/`repeat...until`/`obj:m()`/`..`/`#`/`--` 等），编译 0 Error/0 Warning 且跨三端 VM 运行，但通过非阻塞 `ERA401 (Info)` 提示推荐优先使用 EraScript 现代语法；`.erc`（通用 Era 领域配置块与字段名）与 `.erk` 原生支持中文/日语关键字并最终全部编译归一化为英文主规范键、英文钩子名与合法 ASCII Lua 标识符（通用编程关键字 `defaults`/`include`/`import`/`from`/`enum`/`const`/`true`/`false`/`null` 统一使用英文），特定游戏配置块、钩子特性与文本函数全部通过 `HostTypeCatalog.RegisterConfigKindAliases` / `RegisterHookAttribute` / `RegisterLocalizationFunction` 由下游宿主外部按需注册；
  - **60 项 xUnit 测试全绿**，全局 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` 0 警告构建。

---

## v0.2：模块化工程完备性与运行期安全加固（下一阶段 🎯）

**定位**：让 `EraScript` 真正支撑中大型多文件脚本工程与不受信任的社区 Mod 运行。

### 核心任务
1. **完整跨文件 `import` / `export` 模块图与类型链接（已实现 ✅）**：
   - 在 `EraWorkspace` 与 `EraCompiler` 中构建模块依赖 DAG（拓扑排序编译）；
   - 通过 `EraModuleExports` 跨文件传递导出符号表（导出函数、泛型 `record`/`class`/`interface`、`enum` 与常量类型）；
   - 循环依赖静态检测（`ERA220`）与未解析导出项检测（`ERA221`）；
   - 落地 `.erc` 配置模板 `include "..."` 与多级 `defaults { ... }` 静态合并。
2. **多错误恢复（Error Recovery）**：
   - 增强 `EraParser` 在语句块与顶层声明边界的同步恢复，一次编译列出全部语法与语义错误，而不在首个 `ERA100` 处即截断。
3. **沙箱执行配额与防死循环保护（已实现 ✅）**：
   - 为 `EraRuntime` / `EraEngine` 引入 `EraSandboxLimits`（最大步数预算 `MaxSteps` 与单次执行超时 `ExecutionTimeout`）及 `EraSandboxLimitException`，配合编译器插桩在 3 大 VM 后端上安全中止死循环与无限递归并精准还原 `.ers` 文件名与行号；同时封堵 `NLuaBackend` 字符串元表逃逸。
4. **Roslyn 源生成器升级（跨后端 + 双向写回代理已实现 ✅）**：
   - 支持同时扫描 `partial class` 与 `partial record`，并按需生成通用 `InstallToBackend(IEraLuaBackend)` / `ToBackendTable(IEraLuaBackend)`，不再强耦合 `LuaCSharp` 的 `LuaState`；
   - 支持 `[EraHostType]` 双向写回元表代理（脚本内修改 `profile.level += 1` 直接同步回 C# 实例属性，C# 方法改值脚本侧立即可见）；
   - 源生成器与工作台直接产出标准 EmmyLua / LuaLS `---@meta` Lua 声明文件与 `.luarc.json`（彻底消除专有 `.d.ers`），方便外部工具与 Mod 开发者查阅签名。
5. **诊断与规范收口**：
   - 消除 `EraRuntime` 与 `EraRuntimeBootstrap` 之间 `__era_*` 内建辅助函数的双份维护风险（抽公共单源清单与一致性测试）；
   - 已修复 `ParaTranzExtractor` 仅提取角色对话（不误提 `Str`/`Math` 等宿主模块）并去重重复词条 Key，且 `EraCompiler` 缓存已纳入 `HostTypeCatalog.Version`。

### 阶段验收标准（DoD）
- 多文件 Mod 目录（含跨文件泛型 `record` 导入、配置 `include` 与故意制造的循环依赖）可被 `EraWorkspace` 精准解析与报错；
- 死循环 `.ers` 脚本在 3 大 VM 后端上均能于配置配额内安全中止并抛出可还原 `.ers` 行号的沙箱超限异常，宿主进程零泄漏；
- 单元测试规模提升至 **80+ 项**，覆盖所有新增边界与错误恢复路径。

---

## v0.3：协程调度、零反射双向序列化、热重载与 CLI 工具

**定位**：补齐叙事/RPG 宿主最关键的运行期基础设施与命令行构建体验。

### 核心任务
1. **一等协程挂起与调度器（`EraCoroutineScheduler`）**：
   - 提供 `Suspend()` → One-Shot `EraContinuation`（原子结算 `Resume`/`Cancel`/`Fault`，杜绝先恢复后挂起竞态与双挂起）；
   - 引入 `DisposalToken`：切场景、重载剧本或销毁运行时自动安全取消全部挂起协程；
   - 零闭包 `Await<TState>` 热路径重载，减少高频演出/交互挂起的 GC 分配。
2. **零反射双向序列化器（AOT / Trim 友好）**：
   - 扩展 `EraScript.Generators`，自动为标记 DTO/`record`/`struct` 生成 `LuaTable ↔ C#` 零反射 `IEraFormatter<T>`（支持嵌套集合、可空值、枚举与自定义 `CompositeResolver`），通过 `[ModuleInitializer]` 自动注册。
3. **增量编译与热重载管理器（`EraHotReloadManager`）**：
   - 基于文件依赖图的脏节点追踪：修改单个 `.ers` 文件仅重编受影响子图；
   - 持久化磁盘缓存（SHA-256 索引 `.lua` + `SourceMap` 缓存），冷启动秒级加载；
   - 支持热替换导出函数与 `[Attribute]` 钩子，同时保留运行期外部状态。
4. **独立命令行工具 `EraScript.Cli`（`ers`）**：
   - `ers check <dir>`：全项目静态检查与诊断输出（支持 `--strict` 与 SARIF/JSON 供 CI 消费）；
   - `ers build <dir> --target lua54 --out dist/`：执行工作台或 `build.ers` 构建；
   - `ers run <file.ers> --backend luacsharp|nlua|moonsharp`：独立沙箱运行脚本；
   - `ers i18n extract|validate|convert`：一键提取、校验与互转 ParaTranz / PO / CSV / TSV / Godot CSV。

### 阶段验收标准（DoD）
- `dotnet tool` 形态的 `ers` CLI 可脱离任何宿主工程独立检查、构建、运行 `.ers` 与校验翻译包；
- 修改被引用的模块文件可毫秒级增量重编并热更新挂钩函数，且挂起中的旧协程按 `DisposalToken` 安全退出无异常。

---

## v0.4：IDE 工具链（TextMate + LSP 语言服务器 + 官方格式化器）

**定位**：把 `EraScript` 的「动态书写 + 静态提示」潜力在 VS Code / JetBrains Rider 中彻底释放出来。

### 核心任务
1. **语法高亮与编辑器扩展骨架（`tooling/vscode-erascript`）**：
   - TextMate 语法定义（`.tmLanguage.json`）、括号配对与折叠规则、代码片段（`chara`/`trait`/`[Talk]`/`switch #complete`/`defer`）。
2. **纯 C# 语言服务器 `EraScript.Lsp`**：
   - 直接复用 `EraCompiler` 与 `TypeCheckResult.TypeInfo`（`TopLevelSymbols` / `Functions` / `ExprTypes` / `TypeHints`），零重复实现语义引擎；
   - 实时诊断推送（语法、类型、空安全、`#complete`、`ERA214` 拼写提示、i18n 标签校验）；
   - **Inlay Hints**：直接展示自动推导出的变量、函数返回值与泛型实参类型；
   - **悬停（Hover）与智能补全（Completion）**：基于 `HostTypeCatalog`、`.luarc.json` 与 `---@meta` Lua 声明自动补全 C# 宿主模块、Lua 库成员、角色属性、立绘表情白名单、素質 `TraitKey` 与泛型成员；
   - 跳转定义（Go to Definition）、查找引用（Find References）与文档大纲（Document Symbols）。
3. **AST 驱动格式化器 `EraScript.Formatter`（`ers fmt`）**：
   - 保留注释与 Trivia 的统一代码风格格式化，同时集成进 LSP `textDocument/formatting`。

### 阶段验收标准（DoD）
- 在 VS Code 与 Rider（通过 LSP4IJ）打开 `.ers` 文件即可获得零延迟高亮、实时红线报错、自动推导类型 Inlay Hints 与宿主 API 自动补全。

---

## v0.5：源码级断点调试器（DAP）、性能基准与 AOT 深化

**定位**：完善高阶开发调试体验与发布期极限性能。

### 核心任务
1. **协议无关调试内核 `EraDebugger` + 本地 TCP `EraScript.Debugger.Dap`**：
   - 依托 `EraSourceMap` 实现 `.ers` 源文件行号断点、条件断点、Step Over/In/Out、调用栈还原与局部变量/表结构检视；
   - 内建断连防卡死保护（IDE 断开时自动唤醒阻塞队列并将 `debugger` 语句降级为 no-op）。
2. **离线预编译与嵌入式产物支持**：
   - 支持将核心 `.ers` 预编译为嵌入式 C# `ReadOnlySpan<byte>`（`.g.cs`）或目标 Lua 字节码包，实现发布版启动零解析、零磁盘 IO。
3. **性能基准与热路径优化（`tests/EraScript.Benchmarks`）**：
   - 基于 `BenchmarkDotNet` 建立 Lexer / Parser / TypeChecker / Emitter / 3 大 VM 运行吞吐基准；
   - Emitter 级优化：链式 `arr.filter(...).map(...)` 循环融合、常量传播、热路径表分配缩减；
   - 全项目 NativeAOT & IL Trimming 兼容性验证（`PublishAot=true` 无警告通过）。
4. **扩展后端评估（按需）**：
   - 评估补充 `EraScript.Runtime.Laylua` 或原生 `Luau` 运行时适配器。

### 阶段验收标准（DoD）
- VS Code / Rider 可附加本地 TCP DAP 对运行中的 `.ers` 剧本命中真实 `.ers` 行号断点并单步查看变量；
- `EraScript` + `EraScript.Runtime`（`LuaCSharp`）通过独立 NativeAOT 发布冒烟测试。

---

## v1.0：契约冻结、NuGet 多包发布与开源生态

**定位**：稳定 API 承诺、自动化发布与完善的社区文档。

### 目标包矩阵（NuGet）

| 包名 | 目标框架 | 职责 |
| :--- | :--- | :--- |
| `EraScript` | `net10.0` | 编译器、AST、类型推导/泛型、Comptime、6 Lua 目标、Workspace、多格式 i18n、`IEraLuaBackend` / `EraEngine` |
| `EraScript.Generators` | `netstandard2.0` | Roslyn 零反射增量源生成器（模块/全局/宿主类型/双向序列化/EmmyLua & LuaLS `---@meta` 对接） |
| `EraScript.Runtime` | `net10.0` | 纯 C# `LuaCSharp` 默认裸机运行时、`CoreStd`、`Workspace` 模块与协程调度器 |
| `EraScript.Runtime.NLua` | `net10.0` | 原生 C Lua 5.4 沙箱后端 |
| `EraScript.Runtime.MoonSharp` | `net10.0` | 纯 C# MoonSharp 裸机沙箱后端 |
| `EraScript.Cli` | `net10.0` (`dotnet tool`) | `ers` 命令行构建/检查/运行/i18n/格式化工具 |
| `EraScript.Lsp` | `net10.0` | 纯 C# LSP 语言服务器（含 Formatter） |
| `EraScript.Debugger.Dap` | `net10.0` | 源码级 DAP 调试器服务 |

### 发布清单
- 冻结 `.ers` v1.0 语法规范、`ERA001`–`ERA399` 诊断码稳定语义与 `IEraLuaBackend` 公共接口；
- 配置 GitHub Actions CI（Windows / Linux / macOS 三平台矩阵 `dotnet test` + AOT 验证 + SemVer Tag 自动发布 NuGet）；
- 提供 `samples/` 最小示例集（控制台宿主、多后端对比、`build.ers` 元编程、多语言翻译工作流、Godot 接入模板）。

---

## 与下游宿主项目（以 `EgoPro` 为例）的里程碑联动表

`EraScript` 保持单向向上游演进、零下游耦合；下游宿主可按版本节奏按需接入：

| `EraScript` 版本 | 解锁的关键能力 | 对接 `EgoPro` 里程碑 |
| :--- | :--- | :--- |
| **`v0.1`（当前）** | 核心编译器、泛型推导、`LuaCSharp` 零 `await` 沙箱、Roslyn 源生成器、`EraWorkspace`、多格式本地化 | **M0（跨库冒烟）**、**M2 启动（Era 核心与基础 `.ers` 剧本/配置）** |
| **`v0.2`** | 跨文件 `import`/`export` 模块图、`include` 模板、多错误恢复、沙箱配额、跨后端源生成 | **M2 完成（完整 Era 养成循环与配置系统）**、**M3（`EraDuelBridge` 联动）** |
| **`v0.3`** | `EraCoroutineScheduler` + `DisposalToken`、零反射双向序列化、增量热重载、`ers` CLI | **M3/M4（安全切场取消协程、存档与卡包配置热重载）** |
| **`v0.4`** | TextMate 语法高亮、`EraScript.Lsp`（Inlay Hints + 表情/素質补全）、`ers fmt` | **M5（Mod 创作者生态与工具链）** |
| **`v0.5` / `v1.0`** | `EraDebugger` + TCP DAP 源码断点、预编译嵌入产物、NativeAOT 与 NuGet 稳定版 | **M5/M6（Mod 断点调试、发布期打包与性能调优）** |

---

## 推荐推进策略

1. **继续完成 `v0.2` 剩余收口项**：`EraParser` 语句级多错误恢复、以及 `EraRuntime` 与 `EraRuntimeBootstrap` 内建原语的单源对齐，同时将测试规模推升至 80+ 项。
2. **保持清晰 Git 基线**：当前已通过 69 项测试并包含三文件分层、Lua/`.luarc` 互操作与 `v0.2` 核心底座，可随时按特性切分或打基线提交并推送至 `origin/main`。
3. **测试驱动防回归**：任何新语法或优化都坚持「单测 + 3 大 Lua VM 一致性回归」，确保 `LuaCSharp` / `NLua (5.4)` / `MoonSharp (5.1/5.2)` 行为永远一致。
