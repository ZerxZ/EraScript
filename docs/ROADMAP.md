# EraScript 项目库演进路线图与文档总规划（v0.1 → v1.0）

本文档规划独立开源库 **`EraScript`（`.ers` / `.erc` / `.erk`）** 从已完成的核心与工具链基线（`v0.1` + `v0.2` ✅）演进至生产级稳定版（`v1.0`）的阶段目标、架构里程碑、文档体系规划、包拆分矩阵、验收标准（DoD）以及与下游宿主项目（如 `EgoPro` / Godot / 独立 .NET 游戏引擎）的解耦协作节奏。

> **核心原则**：`EraScript` 始终保持 **100% 引擎无关、零 Lua 标准库沙箱、零反射单点真源、`.erc`/`.erk`/`.ers` 纯文本唯一真源、动态书写体验与静态类型提示并重**，绝不向核心库渗入任何特定游戏或引擎（Godot/Unity）的业务逻辑。

---

## 一、演进总览

```mermaid
flowchart LR
    V01["v0.1 ✅<br/>编译器内核 + 泛型推导<br/>6 Lua目标 + 3 VM后端<br/>三文件分层 + Lua/.luarc"] --> V02["v0.2 ✅<br/>模块图 + 沙箱配额 + 跨后端生成<br/>Studio S1 MVP (React+HeroUI v3)<br/>多错误恢复 + __era_* 单源对齐"]
    V02 --> V03["v0.3 🎯 (下一阶段)<br/>协程调度 + 零反射双向序列化<br/>增量热重载 + ers CLI<br/>Studio S2 (素材/拖拽/状态模拟)"]
    V03 --> V04["v0.4<br/>IDE 工具链 (LSP + Formatter)<br/>VS Code / Rider 扩展<br/>Studio S3 (真VM试玩 + 翻译台)"]
    V04 --> V05["v0.5<br/>源码级调试器 DAP<br/>AOT/字节码 + 性能基准<br/>Studio S4 (IDE/引擎桥接)"]
    V05 --> V10["v1.0<br/>契约冻结 + NuGet 矩阵<br/>跨平台 CI + 官方文档站"]
```

---

## 二、版本里程碑规划

### v0.1：编译器内核、三文件分层与多后端 MVP（已完成 ✅）

**定位**：验证语言表达力、类型推导、多目标 Lua 代码生成、多 VM 零标准库沙箱、原生 Lua 互操作与 Roslyn 源生成器全链路跑通。

- **已交付能力**：
  - 两段式 `ReadOnlySpan<char>` `EraLexer` + `Pidgin` `EraParser` + 不可变 `sealed record` AST；
  - 融合语法：现代 C# 12–14（`@Attribute` 装饰器、主构造 `class`、`record` + `with`、`interface`、`enum`、空安全 `?.`/`??`/`??=` 与流窄化、切片 `[^1]`/`[a..b]`）、Jai（`defer`、`using`、增强 `for`、`#assert`/`#run`、`#complete`/`#through`）、JS/TS & YueScript（`|>`、链式比较、零分配 `in`、列表推导、解构/展开）；
  - **渐进式全自动类型推导 + 一等公民擦除泛型**：类型标注完全非强制、无标注多态函数调用点特化、对象字面量动态扩展形状与 `ERA214` 提示、泛型函数/记录/类/方法/接口/约束（`ERA215`/`ERA216`）、内建 `Map<K, V>`、`InferredTypeHint` 元数据；
  - **6 大 `LuaTarget`**：`Lua51`、`LuaJIT`、`Lua52`、`Lua53`、`Lua54`（`<const>`）、`Luau`（原生 `continue`/复合赋值/内联三元）；
  - **3 大零 Lua 标准库沙箱后端**：`EraScript.Runtime`（`LuaCSharp`，支持脚本零 `await` 异步挂起）、`EraScript.Runtime.NLua`（C Lua 5.4）、`EraScript.Runtime.MoonSharp`（`CoreModules.None`），共享 `IEraLuaBackend` + `EraEngine`；
  - **Roslyn 零反射增量源生成器**（`EraScript.Generators`）：类级 `[EraModule]`/`[EraGlobal]`/`[EraHostType]` 自动转 `snake_case` 与剥离 `Async`；
  - **`EraWorkspace` + `build.ers`** 元编程工作台与 **5 种多格式本地化编解码**（ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot `.csv`）及占位符/标签校验（`ERA302`/`ERA303`）；
  - **三文件独立分层架构（`.erc` / `.erk` / `.ers`）**：`data/chara/*.erc` 角色分文件与静态配置（`ERA217`）、`kojo/<chara>/*.erk` 角色口上与路径自动绑定（`ERA218` + `kojo.<chara>` ParaTranz 上下文）、`.ers` 通用脚本与可选严格分离（`ERA219`）；
  - **原生 Lua 生态双向融合（零 `.d.ers`）**：原生解析 `.luarc.json`（`LuaRcConfig`）、自动推导 EmmyLua/LuaLS `---@meta` 与纯无注解 `.lua` 模块（`LuaAnnotationLoader`）、按需加载 Lua 标准内置库签名（`LuaStdLibCatalog`），支持导出内联注解 `.lua`、`---@meta` 与 `.luarc.json`（`LuaAnnotationEmitter`），并提供完整 Lua + `.ers` 双向混用示例（`example/content/lua_interop/`）；
  - **`.ers` 原生 Lua 兼容（`ERA401` Info）与 `.erc`/`.erk` 领域多语种关键字归一化**：特定游戏配置块、钩子特性与文本函数均通过 `HostTypeCatalog` 外部按需注册，零业务耦合。

---

### v0.2：模块化工程完备性、沙箱加固与 Studio MVP（已完成 ✅）

**定位**：支撑中大型多文件 Mod 工程、不受信任的社区脚本安全运行，并交付 `.erk`/`.erc` 可视化创作工作台最小闭环。

#### 已交付能力 ✅
1. **完整跨文件 `import` / `export` 模块图与类型链接**：
   - `EraWorkspace` 与 `EraCompiler` 构建模块依赖 DAG（拓扑排序编译）；
   - 通过 `EraModuleExports` 跨文件传递导出符号表（函数、泛型 `record`/`class`/`interface`、`enum` 与常量类型）；
   - 循环依赖静态检测（`ERA220`）与未解析导出项检测（`ERA221`）；
   - `.erc` 配置模板 `include "..."` 与多级 `defaults { ... }` 静态合并，`data/chara/` 角色目录规范落地。
2. **沙箱执行配额与防逃逸加固**：
   - 为 `EraRuntime` / `EraEngine` 引入 `EraSandboxLimits`（`MaxSteps` 步数预算与 `ExecutionTimeout` 执行超时）及 `EraSandboxLimitException`，在 3 大 VM 后端上安全中止死循环并还原 `.ers` 文件名与行号；
   - 封堵 `NLuaBackend` 与 `LuaCSharp` 字符串元表逃逸。
3. **Roslyn 源生成器升级（跨后端 + 双向实时写回代理）**：
   - 同时扫描 `partial class` 与 `partial record`，生成通用 `InstallToBackend(IEraLuaBackend)` / `ToBackendTable(IEraLuaBackend)`；
   - `[EraHostType]` 双向写回元表代理（脚本内修改属性直接回写 C# 实例）；
   - 直接产出标准 EmmyLua / LuaLS `---@meta` Lua 声明与 `.luarc.json`。
4. **本地化与缓存修复**：
   - `ParaTranzExtractor` 语义过滤（仅提取角色对话/注册文本函数，不误提 `Str`/`Math` 等宿主模块）并去重词条 Key；
   - `EraCompiler` 编译缓存纳入 `HostTypeCatalog.Version`。
5. **EraScript Studio S1 MVP（可视化 `.erk` / `.erc` 编辑器）**：
   - 纯 C# 双向 Visual IR：`src/EraScript/Visual/`（`ErkVisualCodec`、`ErcVisualCodec`、`VisualFlowGraph`、`ErkStageSnapshot`）；
   - 本地 ASP.NET Core 10 宿主：`src/EraScript.Studio/`（REST API + 静态资源托管，零引擎耦合）；
   - **React 19 + TypeScript + HeroUI v3 + Tailwind CSS v4** 现代化三栏响应式前端（桌面三栏 / 移动端流式）：WebGAL 风格 `.erk` 积木块编辑器、SVG 分支流程图、`.erc` 角色/素質可视化表单、右侧实时舞台预览与诊断/Lua 5.4 检查器。
6. **双层多错误恢复（Error Recovery）**：
   - `EraParser` 新增顶层声明 + 函数语句块双层同步恢复路径（合法文件保持零开销快速路径，出错时保留有效部分 AST 并一次性收集全部 `ERA100`）；
   - `EraCompiler` 与 `ErkKojoParser` 对部分恢复的 AST 继续执行 `EraTypeChecker`，单次编译同时按行号排序输出全部语法与语义错误（如 `ERA100` + `ERA204`/`ERA206`/`ERA218`）。
7. **内建辅助函数单源对齐（`EraRuntimeBootstrap`）**：
   - 确立 `PureLuaIntrinsicNames`（19 项）+ `HostBridgeIntrinsicNames`（9 项）= `AllIntrinsicNames`（28 项）单点真源清单；
   - `EraRuntime` 删除 ~400 行手工重复的 C# 内建副本，与 `EraEngine`（`LuaCSharp` / `NLua` / `MoonSharp`）共享同一份 `EraRuntimeBootstrap.PureLuaIntrinsicsChunk` 与 `LuaCSharpBackend.InstallMinimalSafePrimitives`，并保持 `LuaCSharp` 异步回调零 `await` 挂起。

#### 验收达成情况（DoD ✅）
- 全仓库 **87 项 xUnit 测试全绿**（超额达成 85+ 目标），`.NET 10` 全解 **0 警告 0 错误**，Studio 前端 `tsc -b && vite build` 0 错误通过。

---

### v0.3：协程调度、零反射双向序列化、热重载、CLI 与 Studio S2（下一阶段 🎯）

**定位**：补齐叙事/RPG 宿主最关键的运行期基础设施、命令行工程化体验，并将 Studio 升级为带真实素材与状态模拟的日常创作工具。

#### 核心任务
1. **一等协程挂起与调度器（`EraCoroutineScheduler`）**：
   - `Suspend()` → One-Shot `EraContinuation`（原子结算 `Resume`/`Cancel`/`Fault`，杜绝竞态与双挂起）；
   - `DisposalToken`：切场景、重载剧本或销毁运行时自动安全取消全部挂起协程；
   - 零闭包 `Await<TState>` 热路径重载，降低高频演出挂起 GC 分配。
2. **零反射双向序列化器（AOT / Trim 友好）**：
   - 扩展 `EraScript.Generators`，为标记 DTO/`record`/`struct` 生成 `LuaTable ↔ C#` 零反射 `IEraFormatter<T>`（嵌套集合、可空值、枚举与自定义 `CompositeResolver`），通过 `[ModuleInitializer]` 自动注册。
3. **增量编译与热重载管理器（`EraHotReloadManager`）**：
   - 基于依赖 DAG 的脏节点追踪：改单个 `.ers`/`.erk` 仅重编受影响子图；
   - SHA-256 持久化磁盘缓存（`.lua` + `SourceMap`），冷启动秒级加载；
   - 支持热替换导出函数与 `@Attribute` 钩子，同时保留运行期状态。
4. **独立命令行工具 `EraScript.Cli`（`ers`）**：
   - `ers check <dir>`：全项目静态检查（支持 `--strict` 与 SARIF/JSON 供 CI 消费）；
   - `ers build <dir> --target lua54 --out dist/`：执行工作台或 `build.ers` 构建；
   - `ers run <file.ers> --backend luacsharp|nlua|moonsharp`：独立沙箱运行脚本；
   - `ers i18n extract|validate|convert`：一键提取、校验与互转 ParaTranz / PO / CSV / TSV / Godot CSV；
   - `ers studio [dir] [--port 5270]`：一键启动内置 `EraScript.Studio` 可视化工作台。
5. **EraScript Studio S2（详见 [STUDIO_AND_VISUAL_EDITOR.md](STUDIO_AND_VISUAL_EDITOR.md)）**：
   - 真实静态素材目录挂载（背景图、角色表情立绘与 BGM/SE 网页试听）；
   - 撤销/重做栈、积木块拖拽排序、WebSocket 磁盘热同步与 CodeMirror 6 源码高亮；
   - 动态条件沙箱抽屉（拖动好感/素質滑块，实时高亮流程图命中分支与选项解锁状态）。

#### 阶段验收标准（DoD）
- `dotnet tool` 形态的 `ers` CLI 可脱离宿主工程独立检查、构建、运行脚本、校验翻译包并拉起 Studio；
- 修改被引用的模块可毫秒级增量重编并热更新钩子，挂起中的旧协程按 `DisposalToken` 安全退出无异常。

---

### v0.4：IDE 工具链（TextMate + LSP + Formatter）与 Studio S3

**定位**：在 VS Code / JetBrains Rider 与浏览器 Studio 中全面释放「动态书写 + 静态提示 + 真运行时试玩 + 双语翻译台」的完整生产力。

#### 核心任务
1. **语法高亮与编辑器扩展（`tooling/vscode-erascript`）**：
   - 覆盖 `.ers` / `.erc` / `.erk` 的 TextMate 语法（`.tmLanguage.json`）、括号配对、折叠与常用片段。
2. **纯 C# 语言服务器 `EraScript.Lsp`**：
   - 直接复用 `EraCompiler` 与 `TypeCheckResult.TypeInfo`，零重复语义引擎；
   - 实时诊断推送、自动推导类型 **Inlay Hints**、悬停（Hover）、基于 `HostTypeCatalog` / `.luarc.json` / `---@meta` 的智能补全（含表情白名单、素質 `TraitKey`、宿主模块与泛型成员）；
   - 跨文件跳转定义（Go to Definition）、查找引用（Find References）、重命名（Rename）与文档大纲。
3. **AST 驱动格式化器 `EraScript.Formatter`（`ers fmt`）**：
   - 保留注释与 Trivia 的统一 `.ers`/`.erc`/`.erk` 格式化器，同时集成进 LSP `textDocument/formatting`。
4. **EraScript Studio S3**：
   - 接入真 `EraRuntime` + `EraSandboxLimits` 交互试玩模式（点击舞台选项真实执行 `DO` 与 `scripts/*.ers` 逻辑并展示变量 Diff）；
   - 内置 ParaTranz / PO / Godot CSV 双语翻译工作台（高亮 `ERA302`/`ERA303` 与译文实时舞台预览）；
   - 角色-口上覆盖率热力图与全局素質/标志引用反查。

#### 阶段验收标准（DoD）
- VS Code 与 Rider（LSP4IJ）打开 `.ers`/`.erc`/`.erk` 即可获得实时诊断、Inlay Hints、跨文件跳转与宿主/表情/素質补全；
- Studio 内可直接跑通完整带变量变化的口上交互试玩与双语校对。

---

### v0.5：源码级断点调试器（DAP）、性能基准、AOT 深化与 Studio S4

**定位**：完善高阶开发调试体验、发布期极限性能与多宿主工具链嵌入能力。

#### 核心任务
1. **协议无关调试内核 `EraDebugger` + 本地 TCP `EraScript.Debugger.Dap`**：
   - 依托 `EraSourceMap` 实现 `.ers`/`.erk` 真实行号断点、条件断点、Step Over/In/Out、调用栈还原与变量检视；
   - 内建断连防卡死保护（IDE 断开自动唤醒阻塞队列并将 `debugger` 降级为 no-op）。
2. **离线预编译与嵌入式产物支持**：
   - 支持将核心脚本预编译为嵌入式 C# `ReadOnlySpan<byte>`（`.g.cs`）或目标 Lua 字节码包，发布版零解析、零磁盘 IO 启动。
3. **性能基准与热路径优化（`tests/EraScript.Benchmarks`）**：
   - 基于 `BenchmarkDotNet` 建立 Lexer / Parser / TypeChecker / Emitter / 3 大 VM 运行吞吐基准；
   - Emitter 级优化（链式 `filter().map()` 循环融合、常量传播、热路径表分配缩减）；
   - 全项目 NativeAOT & IL Trimming 兼容性验证（`PublishAot=true` 0 警告）。
4. **EraScript Studio S4**：
   - VS Code Custom Editor Webview 嵌入支持；
   - `studio.manifest.json` 宿主自定义演出积木与自定义 `.erc` 字段控件扩展协议；
   - 提供独立于核心库的 Godot 4 编辑器预览桥接参考模板。
5. **扩展后端评估（按需）**：
   - 评估补充 `EraScript.Runtime.Laylua` 或原生 `Luau` 沙箱适配器。

#### 阶段验收标准（DoD）
- VS Code / Rider 可附加本地 TCP DAP 在真实 `.ers`/`.erk` 行号命中断点并单步查看变量；
- `EraScript` + `EraScript.Runtime`（`LuaCSharp`）通过独立 NativeAOT 发布冒烟测试。

---

### v1.0：契约冻结、NuGet 多包发布与开源生态

**定位**：稳定 API 承诺、自动化跨平台发布与面向创作者/宿主的完整官方指南。

#### 目标包与工具矩阵

| 包 / 产物品名 | 目标框架 | 职责 |
| :--- | :--- | :--- |
| `EraScript` | `net10.0` | 编译器、AST、类型推导/泛型、Comptime、6 Lua 目标、Workspace、多格式 i18n、`EraScript.Visual` 双向 IR、`IEraLuaBackend` / `EraEngine` |
| `EraScript.Generators` | `netstandard2.0` | Roslyn 零反射增量源生成器（模块/全局/宿主类型/双向写回与序列化/EmmyLua & LuaLS `---@meta`） |
| `EraScript.Runtime` | `net10.0` | 纯 C# `LuaCSharp` 默认裸机运行时、`CoreStd`、`Workspace` 模块与协程调度器 |
| `EraScript.Runtime.NLua` | `net10.0` | 原生 C Lua 5.4 沙箱后端 |
| `EraScript.Runtime.MoonSharp` | `net10.0` | 纯 C# MoonSharp 裸机沙箱后端 |
| `EraScript.Studio` | `net10.0` + React/HeroUI | 零引擎耦合本地可视化口上/角色/流程图编辑器与舞台预览器 |
| `EraScript.Cli` | `net10.0` (`dotnet tool`) | `ers` 命令行构建/检查/运行/i18n/格式化/启动 Studio 工具 |
| `EraScript.Lsp` | `net10.0` | 纯 C# LSP 语言服务器（含 Formatter） |
| `EraScript.Debugger.Dap` | `net10.0` | 源码级 DAP 调试器服务 |

#### 发布清单
- 冻结 `.ers`/`.erc`/`.erk` v1.0 语法规范、`ERA001`–`ERA499` 诊断码稳定语义与 `IEraLuaBackend` 公共接口；
- 配置 GitHub Actions CI（Windows / Linux / macOS 三平台矩阵 `dotnet test` + Studio 前端构建检查 + AOT 验证 + SemVer Tag 自动发布 NuGet）；
- 完善可运行示例矩阵（控制台宿主、多后端对比、Lua + `.ers` 混用、`build.ers` 元编程、多语言翻译流水线、Studio 创作演示）。

---

## 三、文档体系总规划（Documentation Roadmap）

为确保文档随代码同步演进、既服务引擎集成者也服务 Mod/口上创作者，本仓库文档按 **核心规范 / 宿主集成 / 工具链 / 创作实战** 四个象限规划：

| 文档路径 | 面向读者 | 覆盖主题 | 当前状态 | 目标版本 |
| :--- | :--- | :--- | :--- | :--- |
| [docs/ERASCRIPT_SPEC.md](ERASCRIPT_SPEC.md) | 全部开发者 | `.ers`/`.erc`/`.erk` 完整语法、类型推导/泛型、Jai 特性、诊断码（`ERA001`–`ERA401`）与编译规范 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/CSHARP_INTEROP.md](CSHARP_INTEROP.md) | .NET 宿主开发者 | C# ↔ `.ers` 双向调用、异步零 `await` 挂起、对象写回代理、事件钩子与错误处理 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/BACKENDS_AND_TARGETS.md](BACKENDS_AND_TARGETS.md) | 宿主/架构师 | 6 大 `LuaTarget` 差异、3 大零标准库 VM 后端对比、`EraSandboxLimits` 与自定义 `IEraLuaBackend` | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/GENERATORS_AND_LOCALIZATION.md](GENERATORS_AND_LOCALIZATION.md) | 宿主/翻译团队 | Roslyn 源生成器、`EraWorkspace`/`build.ers`、EmmyLua/LuaLS `.luarc.json` 双向互操作与 5 格式 i18n | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/STUDIO_AND_VISUAL_EDITOR.md](STUDIO_AND_VISUAL_EDITOR.md) | 剧作者/工具开发者 | `EraScript.Studio`（React + HeroUI v3）架构、双向 Visual IR、REST API 契约与 S1→S4 路线 | ✅ 已新建 | v0.2 → v1.0 |
| [docs/ROADMAP.md](ROADMAP.md) | 维护者/社区 | v0.1 → v1.0 版本演进、Studio 路线、文档规划、NuGet 矩阵与下游联动 | ✅ 已更新 | 全周期 |
| `docs/COOKBOOK_LUA_INTEROP.md` | Lua / Mod 开发者 | `.ers` 与现有 `.lua` 库混用实战（`example/content/lua_interop/` 逐行拆解、`.luarc.json` 最佳实践） | 📋 规划中 | v0.2 收口 / v0.3 |
| `docs/MIGRATION_FROM_ERABASIC.md` | 传统 Era 创作者 | 从传统 `*.ERB` / `Chara*.csv` / `Talent.csv` / `KOJO_*.ERB` 平滑迁移到 `.ers`/`.erc`/`.erk` 与 Studio 的速查手册 | 📋 规划中 | v0.3 |
| `docs/MODDING_AND_SECURITY.md` | 宿主安全负责人 | 社区 Mod 加载拓扑、沙箱步数/超时配额设计、`NLua`/`MoonSharp`/`LuaCSharp` 逃逸防护边界与热重载规范 | 📋 规划中 | v0.3 |
| `docs/LSP_AND_DEBUGGER.md` | IDE / 高阶创作者 | VS Code / Rider LSP 接入、Inlay Hints、Formatter 配置、TCP DAP 断点调试与 NativeAOT 预编译指南 | 📋 规划中 | v0.4 / v0.5 |

---

## 四、与下游宿主项目（以 `EgoPro` 为例）的里程碑联动表

`EraScript` 保持单向向上游演进、零下游耦合；下游宿主可按版本节奏按需接入：

| `EraScript` 版本 | 解锁的关键能力 | 对接下游宿主里程碑 |
| :--- | :--- | :--- |
| **`v0.1` ✅** | 核心编译器、泛型推导、`LuaCSharp` 零 `await` 沙箱、Roslyn 源生成器、`EraWorkspace`、多格式本地化 | 跨库冒烟、基础 `.ers`/`.erc`/`.erk` 剧本与配置接入 |
| **`v0.2` ✅** | 跨文件 `import`/`export` 模块图、`include` 模板、`EraSandboxLimits`、跨后端源生成、**Studio S1 MVP**、多错误恢复与 `__era_*` 单源对齐 | 完整角色养成循环、可视化口上/角色初版创作流与安全 Mod 执行 |
| **`v0.3` 🎯** | `EraCoroutineScheduler` + `DisposalToken`、零反射双向序列化、增量热重载、`ers` CLI、**Studio S2（素材/拖拽/状态模拟）** | 安全切场取消协程、存档与卡包配置热重载、带真实立绘背景的口上编写 |
| **`v0.4`** | TextMate 高亮、`EraScript.Lsp`（Inlay Hints + 表情/素質补全）、`ers fmt`、**Studio S3（真 VM 试玩 + 翻译台）** | Mod 创作者完整 IDE 工具链与社区众包翻译闭环 |
| **`v0.5` / `v1.0`** | `EraDebugger` + TCP DAP 源码断点、预编译嵌入产物、NativeAOT、**Studio S4（VS Code/引擎桥接）**与 NuGet 稳定版 | Mod 断点调试、发布期零解析打包与多宿主稳定分发 |

---

## 五、近期执行建议（按优先级）

1. **整理 `v0.2` 里程碑基线提交**：当前 `v0.2` 全部目标已达成且 **87 项测试全绿**，可按特性整理基线提交。
2. **启动 `v0.3` 运行期基础设施与 CLI**：
   - `EraCoroutineScheduler` + `DisposalToken` + 零反射双向 `IEraFormatter<T>`；
   - `EraScript.Cli`（`ers check/build/run/i18n/studio`）。
3. **同步推进 Studio S2 与实战文档**：
   - Studio S2（真实背景/立绘/BGM 素材挂载 + Undo/Redo + 右侧变量沙箱滑块联动流程图/选项）；
   - 编写 `docs/COOKBOOK_LUA_INTEROP.md` 与 `docs/MIGRATION_FROM_ERABASIC.md`。
