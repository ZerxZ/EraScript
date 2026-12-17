# EraScript 项目库演进路线图与文档总规划（v0.1 → v1.0）

本文记录 v0.1 至 v1.0 的里程碑、当前实现和下一步方向。版本号取自 [Directory.Build.props](../Directory.Build.props)，各项验证范围以[仓库 CI](../.github/workflows/ci.yml) 和测试为准。

[重构计划与兼容性验收](REFACTORING.md)记录五个阶段的实现、模块职责和下游验证范围。修改语法、类型推导或生成器时，可直接查看[第五阶段的代码导航](REFACTORING.md#5-解析语义与生成器内部)。下文保留 v0.1 至 v1.0 的历史记录。

五阶段重构后的首轮性能优化已覆盖热重载编译顺序、LSP 配置索引和按组生成的注册表。第二轮已覆盖配置编辑后的语义缓存失效、编译缓存键分配和大型剧本解析。第三轮已覆盖大型配置集的批量登记与增量更新、LSP 首次索引和[单文件缓存容量](ERASCRIPT_SPEC.md#单文件编译缓存)。第四轮已加入[后台索引与取消](LSP_AND_DEBUGGER.md#后台索引与取消)、跨文件引用索引与编译缓存字节预算。见[增量编辑性能](REFACTORING.md#增量编辑性能)中的复现命令和缓存失效条件。

> **核心原则**：`EraScript` 始终保持 **100% 引擎无关、零 Lua 标准库沙箱、零反射单点真源、`.erc`/`.erk`/`.ers` 纯文本唯一真源、动态书写体验与静态类型提示并重**，绝不向核心库渗入任何特定游戏或引擎（Godot/Unity）的业务逻辑。

---

## 一、演进总览

```mermaid
flowchart LR
    V01["v0.1 ✅<br/>编译器内核 + 渐进推导<br/>6 Lua目标 + 多VM后端<br/>三文件分层 + Lua/.luarc"] --> V02["v0.2 ✅<br/>模块图 + 沙箱配额 + 跨后端生成<br/>SRP模块化<br/>多错误恢复 + 单源对齐"]
    V02 --> V03["v0.3 ✅<br/>协程调度 + 零反射双向序列化<br/>增量热重载 + ers CLI<br/>多格式本地化"]
    V03 --> V04["v0.4 ✅<br/>IDE 工具链 (LSP + Formatter)<br/>References / Rename / Formatting<br/>跨文件补全"]
    V04 --> V05["v0.5 ✅<br/>源码级调试器 EraDebugger + DAP<br/>离线预编译 EraBundle (.g.cs)<br/>O(1)跳表 / 200-local溢出"]
    V05 --> V10["v1.0 ✅<br/>契约稳定 + NuGet 多包配置<br/>三平台 GitHub Actions CI<br/>全套 9 份官方文档齐备"]
```

---

## 二、版本里程碑规划

### v0.1：编译器内核、三文件分层与多后端 MVP（已完成 ✅）

**定位**：验证语言表达力、类型推导、多目标 Lua 代码生成、多 VM 零标准库沙箱、原生 Lua 互操作与 Roslyn 源生成器全链路跑通。

- **已交付能力**：
  - 两段式 `ReadOnlySpan<char>` `EraLexer` + `Pidgin` `EraParser` + 不可变 `sealed record` AST；
  - 融合语法：现代 C# 12–14（`@Attribute` 装饰器、主构造 `class`、`record` + `with`、`interface`、`enum`、空安全 `?.`/`??`/`??=` 与流窄化、切片 `[^1]`/`[a..b]`）、Jai（`defer`、`using`、增强 `for`、`#assert`/`#run`、`#complete`/`#through`）、JS/TS & YueScript（`|>`、链式比较、常量列表 `in` 展开、列表推导、解构/展开）；
  - **渐进式全自动类型推导 + 零类型体操护栏（`ERA223`）**：类型标注完全非强制、无标注多态函数调用点特化、对象字面量（含属性简写）动态扩展形状与 `ERA214` 提示、内建 `Map<K, V>` 与 `Result<T, E>`、`InferredTypeHint` 元数据，并由 `ERA223` 拦截自定义泛型 `<T>` 与底层元表操作以保障可读性；
  - **6 大 `LuaTarget`**：`Lua51`、`LuaJIT`、`Lua52`、`Lua53`、`Lua54`（`<const>`）、`Luau`（原生 `continue`/复合赋值/内联三元）；
  - **4 大零 Lua 标准库沙箱后端**：`EraScript.Runtime`（`LuaCSharp`，支持脚本零 `await` 异步挂起）、`EraScript.Runtime.NuLua`（原生 Lua 5.4 & Luau 异步挂起）、`EraScript.Runtime.NLua`（C Lua 5.4）、`EraScript.Runtime.MoonSharp`（`CoreModules.None`），共享 `IEraLuaBackend` + `EraEngine`；
  - **Roslyn 零反射增量源生成器**（`EraScript.Generators`）：类级 `[EraModule]`/`[EraGlobal]`/`[EraHostType]` 自动转 `snake_case` 与剥离 `Async`；
  - **`EraWorkspace` + `build.ers`** 元编程工作台与 **5 种多格式本地化编解码**（ParaTranz JSON / GNU Gettext `.po` / `.csv` / `.tsv` / Godot `.csv`）及占位符/标签校验（`ERA302`/`ERA303`）；
  - **三文件独立分层架构（`.erc` / `.erk` / `.ers`）**：`data/chara/*.erc` 角色分文件与静态配置（`ERA217`）、`kojo/<chara>/*.erk` 角色口上与路径自动绑定（`ERA218` + `kojo.<chara>` ParaTranz 上下文）、`.ers` 通用脚本与可选严格分离（`ERA219`）；
  - **具名静态台词**。`.erk` 中的 `@TEXT` 可由宿主直接读取。已覆盖成组文案、`{#key}` 文件内引用、重命名、多行本地化、文档大纲、高亮与 [EraBundle 新旧格式](LSP_AND_DEBUGGER.md)。
  - **原生 Lua 生态双向融合（零 `.d.ers`）**：原生解析 `.luarc.json`（`LuaRcConfig`）、自动推导 EmmyLua/LuaLS `---@meta` 与纯无注解 `.lua` 模块（`LuaAnnotationLoader`）、按需加载 Lua 标准内置库签名（`LuaStdLibCatalog`），支持导出内联注解 `.lua`、`---@meta` 与 `.luarc.json`（`LuaAnnotationEmitter`），并提供完整 Lua + `.ers` 双向混用示例（`example/content/lua_interop/`）；
  - **`.ers` 原生 Lua 兼容（`ERA401` Info）与 `.erc`/`.erk` 领域名称和别名归一化**：特定游戏配置块、钩子特性与文本函数均通过 `HostTypeCatalog` 外部按需注册，零业务耦合。

---

### v0.2：模块化工程完备性、沙箱加固与文本编解码（已完成 ✅）

**定位**：支撑中大型多文件 Mod 工程、不受信任的社区脚本安全运行，并交付 `.erk`/`.erc` 可视化创作工作台最小闭环。

#### 已交付能力 ✅
1. **完整跨文件 `import` / `export` 模块图与类型链接**：
   - `EraWorkspace` 与 `EraCompiler` 构建模块依赖 DAG（拓扑排序编译）；
   - 通过 `EraModuleExports` 跨文件传递导出符号表（函数、`record`/`partial class`/`interface`、`enum` 与常量类型）；
   - 循环依赖静态检测（`ERA220`）与未解析导出项检测（`ERA221`）；
   - `.erc` 纯 Xmake 风格声明式配置（彻底废除旧式关键字+花括号配置块）、`includes("...")` 与多级 `_defaults.erc` / `defaults("kind")` / `no_auto_defaults()` / `extends(...)` 静态合并，`data/chara/` 角色目录规范落地。
2. **沙箱执行配额与防逃逸加固**：
   - 为 `EraRuntime` / `EraEngine` 引入 `EraSandboxLimits`（`MaxSteps` 步数预算与 `ExecutionTimeout` 执行超时）及 `EraSandboxLimitException`，通过编译期检查点计算步数、检查超时并还原行号，适用范围见[执行配额](MODDING_AND_SECURITY.md)；
   - 封堵 `NLuaBackend` 与 `LuaCSharp` 字符串元表逃逸。
3. **Roslyn 源生成器升级（跨后端 + 双向实时写回代理）**：
   - 同时扫描 `partial class` 与 `partial record`，生成通用 `InstallToBackend(IEraLuaBackend)` / `ToBackendTable(IEraLuaBackend)`；
   - `[EraHostType]` 双向写回元表代理（脚本内修改属性直接回写 C# 实例）；
   - 由工作台按选项产出标准 EmmyLua / LuaLS `---@meta` Lua 声明与 `.luarc.json`。
4. **本地化与缓存修复**：
   - `ParaTranzExtractor` 语义过滤（仅提取角色对话/注册文本函数，不误提 `Str`/`Math` 等宿主模块）并去重词条 Key；
   - `EraCompiler` 编译缓存纳入 `HostTypeCatalog.Version`。
5. **独立的文本编解码 API**
   - 纯 C# 双向 Visual IR：`src/EraScript/Visual/`（`ErkVisualCodec`、`ErcVisualCodec`、`VisualFlowGraph`、`ErkStageSnapshot`）；
6. **双层多错误恢复（Error Recovery）**：
   - `EraParser` 新增顶层声明 + 函数语句块双层同步恢复路径（合法文件保持零开销快速路径，出错时保留有效部分 AST 并一次性收集全部 `ERA100`）；
   - `EraCompiler` 与 `ErkKojoParser` 对部分恢复的 AST 继续执行 `EraTypeChecker`，单次编译同时按行号排序输出全部语法与语义错误（如 `ERA100` + `ERA204`/`ERA206`/`ERA218`）。
7. **内建辅助函数单源对齐（`EraRuntimeBootstrap` & `EraRuntimeHelpers`）**：
   - 确立 `PureLuaIntrinsicNames` + `HostBridgeIntrinsicNames` 单点真源清单；
   - `EraRuntime` 与 `EraEngine`（`LuaCSharp` / `NLua` / `MoonSharp` / `NuLua`）共享 `EraRuntimeBootstrap.PureLuaIntrinsicsChunk` 与 `EraRuntimeHelpers`。
8. **大规模工程底座、LSP/三端单源高亮与 SRP 模块化升级**：
   - 语言与运行时：`match` 上下文语法与 O(1) 常量跳表、可变参数 `...args: T[]`、`static let`、Lua 200 局部变量自动溢出、SourceMap Unicode 反向还原、一等 `Result<T, E>`、`EraFlowController`（`Flow.suspend`/`transition`/`RunStageLoopAsync`）、`EraWorkspace.CheckAsync()`；
   - `.erc` 与 `.erk` 深度完善：移除全部 `.erc` 词法关键字（零变量/DSL 冲突）、目录级 `_defaults.erc`/`defaults.erc` 自动继承与 `defaults("kind")`/`no_auto_defaults()`、实体 `extends`、工作区重复键/ID（`ERA228`）与断链引用（`ERA229`）校验；`.erk` 切换为 `aria.smile:`/`.smile:` 点号表情、目录自动绑定 `self`、`@RANDOM`/`@MATCH`/`@WHILE`/`@CALL`/`@JUMP`、`${expr}` 插值、`>` 旁白转义与 `/* */` 注释；
   - `EraScript.Lsp`（含 `EraGrammarSpec` 单源驱动 TextMate / CodeMirror / highlight.js）与 `EraScript.Runtime.NuLua`（Lua 5.4 / Luau）已落地；
   - 核心编译器与工具链按单一职责（SRP）完成全面拆分，消除多处重复实现。

#### 验收达成情况（DoD ✅）
- 当前示例已扩展为[五个环节](../example/README.md)，包含四个 VM 后端、Lua 互操作与双 Mod 联动。

---

### v0.3：协程调度、零反射双向序列化、热重载与 `ers` CLI（已完成 ✅）

**定位**：补齐叙事/RPG 宿主最关键的运行期基础设施与独立命令行工程化体验。

#### 已交付能力 ✅
1. **一等协程挂起与调度器（[EraCoroutineScheduler.cs](../src/EraScript/Runtime/EraCoroutineScheduler.cs)）**：
   - `Suspend()` / `Suspend<T>()` → One-Shot `EraContinuation` / `EraContinuation<T>`（原子 CAS 单次结算，先摘除挂起槽再结算 `TaskCompletionSource`，杜绝重挂竞态）；
   - `DisposalToken` 与按 `tag` 精确取消（`CancelAll(tagFilter)`），已接入 `EraRuntime.Coroutines` 与 `EraEngine.Coroutines` 并在 `Dispose()` 自动安全取消全部挂起协程；
   - 零闭包 `AwaitAsync<TState, TResult>` 热路径重载。
2. **零反射双向序列化器（AOT / Trim 友好）**：
   - [EraSerialization.cs](../src/EraScript/Serialization/EraSerialization.cs) + [EraSerializerGenerator.cs](../src/EraScript.Generators/Serialization/EraSerializerGenerator.cs)：扫描 `[EraSerializable]` 生成零反射 `IEraFormatter<T>` 并经由 `[ModuleInitializer]` 自动注册，跨 4 大 VM 后端无损往返。
3. **增量编译与热重载管理器（[EraHotReloadManager.cs](../src/EraScript/Workspace/EraHotReloadManager.cs)）**：
   - 按文件依赖关系重编受影响单元、SHA-256 持久化磁盘缓存（`.lua` + `.map.json`）、宿主可在回调中通过 `UnregisterBySourceFile` 和 `Coroutines.CancelAll` 清理旧钩子与挂起任务。
4. **独立命令行工具 `EraScript.Cli`（`ers`，[src/EraScript.Cli/](../src/EraScript.Cli/)）**：
   - 完整提供 `ers check`、`ers build`、`ers fmt`、`ers pack`、`ers run`、`ers i18n`、`ers dap`。

---

### v0.4：IDE 工具链（三端语法 + LSP + Formatter）（已完成 ✅）

VS Code 和其他 LSP 客户端可直接使用源码补全、悬停、引用和格式化功能。语言服务会跟踪未保存的 Era 文件，沿导入关系更新其他已打开文件的诊断。详见[跨文件验证示例](LSP_AND_DEBUGGER.md)。 配置、口上和脚本的查询职责见[语言服务模块表](REFACTORING.md)。

#### 已交付能力 ✅
1. **三端单源语法高亮与 VS Code 扩展（`tooling/vscode-erascript` & `tooling/grammars`）**：
   - 由 [EraGrammarSpec.cs](../src/EraScript.Lsp/Grammars/EraGrammarSpec.cs) 单点真源一键派生 TextMate、CodeMirror 6 与 highlight.js。
2. **纯 C# 语言服务器 `EraScript.Lsp`**：
   - 完整实现 Diagnostics、Completion、Hover、Signature Help、Inlay Hints、Document Symbols、Semantic Tokens、Go to Definition、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）与 **Document Formatting**（`textDocument/formatting`）。
3. **统一源码格式化器 `EraFormatter`（[EraFormatter.cs](../src/EraScript/Formatting/EraFormatter.cs)）**：
   - 保留 `//`、`--`、`/* */` 注释与空行节奏，统一格式化 `.ers` / `.erc` / `.erk` 并严格保证幂等性，同时服务 `ers fmt`（含 `--check`）与 LSP。

---

### v0.5：源码级断点调试器（DAP）、离线预编译包与编译优化（已完成 ✅）

**定位**：完善源码级断点调试，支持预编译和嵌入式分发，减少发布后加载脚本的开销。

#### 已交付能力 ✅
1. **协议无关调试内核 `EraDebugger` + 标准 DAP 会话 `EraDapSession`（[src/EraScript/Debugging/](../src/EraScript/Debugging/)）**：
   - 依托 `EraSourceMap` 还原 `.ers`/`.erk` 真实行号并反混淆 Unicode 变量名，支持行断点、条件断点、Step In/Over/Out、Pause、调用栈变量检视与 `ers dap [--port 4711]`；
   - 内建 IDE 断连防死锁保护（`DetachClient()` 自动唤醒挂起线程并降级为 no-op）。
2. **离线预编译二进制包与嵌入式 C# 生成（[EraBundle.cs](../src/EraScript/Packaging/EraBundle.cs)）**：
   - 零 JSON、零反射紧凑二进制格式 `.erabundle` 与 `ReadOnlySpan<byte>` C# `.g.cs` 源码生成（`ers pack`），配合 `EraRuntime.LoadBundleAsync` / `EraEngine.LoadBundleAsync` 从内存加载 Lua 源码与 SourceMap，跳过 EraScript 前端。
3. **发射器与 VM 深化**：
   - `switch`/`match` O(1) 常量分发表优化、Lua 200 局部变量自动溢出保护（`LocalSpillThreshold`）以及 `NuLuaBackend`（原生 Lua 5.4 + Luau）。

---

### v1.0：契约稳定、NuGet 矩阵、跨平台 CI 与全套文档（已完成 ✅）

**定位**：稳定 API 与诊断码语义、三平台自动化 CI 校验与完整 9 份官方文档矩阵。

#### 已交付清单 ✅
- `Directory.Build.props` 统一 `Version=1.0.0`、MIT 许可与确定性构建（`<Nullable>enable</Nullable>` + `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`）；
- 配置跨平台 GitHub Actions CI 与 NuGet 打包流水线（[.github/workflows/ci.yml](../.github/workflows/ci.yml)：Ubuntu / Windows / macOS 执行构建、测试与 `ers check`，Ubuntu 另执行 8 包 `dotnet pack`）；
- 补齐全部 9 份规划文档（见下表）。

---

## 三、文档体系总规划（Documentation Roadmap）

为确保文档随代码同步演进、既服务引擎集成者也服务 Mod/口上创作者，本仓库文档按 **核心规范 / 宿主集成 / 工具链 / 创作实战** 四个象限规划：

| 文档路径 | 面向读者 | 覆盖主题 | 当前状态 | 目标版本 |
| :--- | :--- | :--- | :--- | :--- |
| [docs/ERASCRIPT_SPEC.md](ERASCRIPT_SPEC.md) | 全部开发者 | `.ers`/`.erc`（纯 Xmake DSL）/`.erk` 完整语法、渐进推导与 `ERA223` 规范、Jai 特性、常用诊断码与编译规范 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/CSHARP_INTEROP.md](CSHARP_INTEROP.md) | .NET 宿主开发者 | C# ↔ `.ers`/`.erc` 双向调用、异步零 `await` 挂起、对象写回代理、事件钩子与错误处理 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/BACKENDS_AND_TARGETS.md](BACKENDS_AND_TARGETS.md) | 宿主/架构师 | 6 大 `LuaTarget` 差异、4 大零标准库 VM 后端（含 `NuLua`）对比、`EraSandboxLimits` 与自定义 `IEraLuaBackend` | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/GENERATORS_AND_LOCALIZATION.md](GENERATORS_AND_LOCALIZATION.md) | 宿主/翻译团队 | Roslyn 宿主绑定、`[EraConfig]`、`[EraKojoHook]`、`[EraKojoLibrary]`、工作台和 5 种本地化格式 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/ROADMAP.md](ROADMAP.md) | 维护者/社区 | v0.1 → v1.0 版本演进、文档规划、NuGet 矩阵与下游联动 | ✅ 已更新 | 全周期 |
| [docs/COOKBOOK_LUA_INTEROP.md](COOKBOOK_LUA_INTEROP.md) | Lua / Mod 开发者 | `.ers` 与现有 `.lua` 库混用实战、`.luarc.json` 与 EmmyLua 双向互操作 | ✅ 已就绪 | v0.3 |
| [docs/MIGRATION_FROM_ERABASIC.md](MIGRATION_FROM_ERABASIC.md) | 传统 Era 创作者 | 从传统 `*.ERB` / `*.csv` 迁移到分域 `.erc`、`_defaults.erc` 与现代 `.erk` 的速查手册 | ✅ 已就绪 | v0.3 |
| [docs/MODDING_AND_SECURITY.md](MODDING_AND_SECURITY.md) | 宿主安全负责人 | 四层沙箱安全边界、`EraModManager` 加载拓扑与 `EraHotReloadManager` 增量热重载规范 | ✅ 已就绪 | v0.3 |
| [docs/LSP_AND_DEBUGGER.md](LSP_AND_DEBUGGER.md) | IDE / 高阶创作者 | LSP 3.17、`ers fmt`、`EraDebugger` + DAP 断点调试与 `EraBundle` 离线预编译嵌入指南 | ✅ 已就绪 | v0.4 / v0.5 |

---

## 四、与下游宿主项目（以 `EgoPro` 为例）的里程碑联动表

`EraScript` 保持单向向上游演进、零下游耦合；下游宿主可按版本节奏按需接入：

| `EraScript` 版本 | 解锁的关键能力 | 对接下游宿主里程碑 |
| :--- | :--- | :--- |
| **`v0.1` ✅** | 核心编译器、渐进类型推导、`LuaCSharp` 零 `await` 沙箱、Roslyn 源生成器、`EraWorkspace`、多格式本地化 | 跨库冒烟、基础 `.ers`/`.erc`/`.erk` 剧本与配置接入 |
| **`v0.2` ✅** | 跨文件模块图、配置默认值、沙箱配额、跨后端绑定、多错误恢复与编解码 API | 分文件编写角色和社区内容 |
| **`v0.3` ✅** | 协程调度、序列化、热重载与 `ers` CLI | 切场取消、存档与配置热重载 |
| **`v0.4` ✅** | 三端高亮、LSP 引用与重命名、`ers fmt` | 编辑器和命令行共享源码格式 |
| **`v0.5` / `v1.0` ✅** | `EraDebugger` + TCP DAP 源码断点、`EraBundle` 预编译嵌入产物、`NuLuaBackend`、社区双 Mod 沙箱示例（`example/mods/`）、可分发 `skills/` 与 NuGet 1.0 稳定矩阵 | Mod 断点调试、发布期打包 Lua 与源码映射、多 AI 协同创作与多宿主稳定分发 |

---

## 五、当前基线状态与持续演进方向（v1.0+）

### 当前基线

单文件、工作台和热重载共用[文件分析](../src/EraScript/Compilation/FileAnalyzer.cs)和 [Lua 发射](../src/EraScript/Compilation/FileAnalysis.cs)。工作台和热重载共用模块排序、分部合并和目录默认值处理。详见[入口对照测试](../tests/EraScript.Tests/CompilationPipelineTests.cs)。

热重载支持批量增删改名、撤销旧路径和宿主目录变更。对配置的隐式读取参与重编范围和缓存键计算。见[重载对照测试](../tests/EraScript.Tests/ReloadConsistencyTests.cs)和[宿主接入示例](MODDING_AND_SECURITY.md)。

| 领域 | 维护入口 | 可验证行为 |
| --- | --- | --- |
| 配置扩展 | [配置生成器](../src/EraScript.Generators/Config/) 与 [内置配置](../src/EraScript/Config/EraBuiltInConfigs.cs) | [XmakeDslTests](../tests/EraScript.Tests/XmakeDslTests.cs) 覆盖配方别名、集合合并、工作台注册表、可视化与 LSP |
| 口上扩展 | [剧本生成器](../src/EraScript.Generators/Kojo/) 与 [内置口上](../src/EraScript/Kojo/EraBuiltInKojo.cs) | [ErkKojoTests](../tests/EraScript.Tests/ErkKojoTests.cs) 覆盖钩子参数、命令安装、本地化、舞台快照、格式化与 LSP |
| 剧本演出 | [人物、字幕、节奏与声音](../src/EraScript/Kojo/Stage/)由宿主按需安装，支持整行正文与空白分隔的名称 | [段落收尾](../tests/EraScript.Tests/KojoSectionTests.cs)和[组件测试](../tests/EraScript.Tests/KojoStageTests.cs)覆盖提前退出、分发、跨后端执行与预览 |
| 连续对白 | [角色发言块](ERASCRIPT_SPEC.md)与[可选的逐段播放](CSHARP_INTEROP.md) | [控制台示例](../example/CafeDialogue.cs)演示配音键和停顿，四种后端共同验证翻译、顺序与取消 |
| 合说、复用与回看 | [合说与条件分支](ERASCRIPT_SPEC.md)、[宿主回看](CSHARP_INTEROP.md) | [场景测试](../tests/EraScript.Tests/KojoScenarioTests.cs)覆盖前向调用、无可选分支、锁定项拦截和回看容量 |
| 续读与分支预览 | [播放书签](CSHARP_INTEROP.md)、[命令行预览](LSP_AND_DEBUGGER.md) | [游标](../tests/EraScript.Tests/KojoCursorTests.cs)和[路线](../tests/EraScript.Tests/KojoPreviewTests.cs)分别验证自动模式、已读判断和无执行预览 |
| 剧情复用和配音 | [段落参数与发言人别名](ERASCRIPT_SPEC.md)、[语音查找](CSHARP_INTEROP.md) | [参数绑定](../tests/EraScript.Tests/KojoSectionBindingTests.cs)、[随机池](../tests/EraScript.Tests/KojoRandomPoolTests.cs)和[语音回退](../tests/EraScript.Tests/KojoVoiceTests.cs)覆盖四个后端 |
| 段内跳转与行内演出 | [标签、片段与默认表情](ERASCRIPT_SPEC.md)、[宿主演出](CSHARP_INTEROP.md) | [跨后端跳转](../tests/EraScript.Tests/KojoLabelTests.cs)、[行内动作](../tests/EraScript.Tests/KojoInlineActionTests.cs)覆盖循环、选项、片段和播放顺序 |
| 跨文件剧本与舞台回退 | [独立片段库](ERASCRIPT_SPEC.md)、[整句快照](CSHARP_INTEROP.md)与[离线包](LSP_AND_DEBUGGER.md) | [模块测试](../tests/EraScript.Tests/KojoFragmentLibraryTests.cs)检查命名传参、包内同名库和路径范围。[时间线测试](../tests/EraScript.Tests/KojoStageTimelineTests.cs)检查并发等待、取消与回退边界 |
| 场景切换、角色动作与续读 | [舞台指令](ERASCRIPT_SPEC.md)、[整句存档](CSHARP_INTEROP.md)与[离线时间线](LSP_AND_DEBUGGER.md) | [后端、快照和导出测试](../tests/EraScript.Tests/KojoSceneTests.cs) |
| 剧本变量和条件 | [块作用域与布尔诊断](ERASCRIPT_SPEC.md#剧本局部变量和条件)、循环试走和局部变量导航 | [四后端与试走](../tests/EraScript.Tests/KojoVariableTests.cs)、[编辑器](../tests/EraScript.Tests/LspDescriptorTests.cs) |
| 声明式演出与语言资源 | `@PRESET` 复用演出指令，`Locales` 和宿主查找共用回退规则 | [导入与约束](../tests/EraScript.Tests/KojoPresetTests.cs)、[多语言清单](../tests/EraScript.Tests/KojoResourceTests.cs)、[译文合并](../tests/EraScript.Tests/TranslationCatalogTests.cs) |
| 配置字段翻译 | [生成器声明与回填](GENERATORS_AND_LOCALIZATION.md#声明可翻译的配置字段) | [标量、列表、映射和别名](../tests/EraScript.Tests/ConfigLocalizationTests.cs)，下游按卡片效果序号、活动 ID 和角色 ID 寻址 |
| 译文增量维护 | [覆盖率、差异、同步和发布检查](GENERATORS_AND_LOCALIZATION.md#增量维护译文) | [比较与复核](../tests/EraScript.Tests/TranslationComparisonTests.cs)、[多格式 CLI](../tests/EraScript.Tests/TranslationCliTests.cs)，CI 检查咖啡馆日英部分译文 |
| 下游文本译文 | [按演出计划分段](GENERATORS_AND_LOCALIZATION.md#宿主在演出计划生成后翻译) | EgoPro 工作台分包导出和预览，游戏在内容加载时按语言回退。续读使用原始台词版本 |
| 演出预设、镜头和多人走位 | [片段与镜头](ERASCRIPT_SPEC.md)、[资源检查](LSP_AND_DEBUGGER.md) | [跨后端、资源与回退](../tests/EraScript.Tests/KojoBlockingTests.cs) |
| 外观、表情与分支报告 | [外观指令](ERASCRIPT_SPEC.md)、[离线判定](LSP_AND_DEBUGGER.md) | [立绘状态](../tests/EraScript.Tests/KojoAppearanceTests.cs)、[试走判定](../tests/EraScript.Tests/KojoBranchTraceTests.cs) |
| 工具链 | [LSP、DAP 和打包](LSP_AND_DEBUGGER.md) | 静态语法使用内置描述符，嵌入式 LSP 可配置宿主目录。调试会话需要宿主上报执行位置 |
| 内容创作 | [Skills](../skills/README.md) | 五份 Skill 与参考资料在两套目录中同步 |

从仓库根执行 `dotnet build EraScript.sln`、`dotnet test tests/EraScript.Tests/EraScript.Tests.csproj` 和 `dotnet run --project example/EraScript.Example.csproj` 可复核当前基线。

### 生成器升级

- [生成器专项测试](../tests/EraScript.Tests/GeneratorDriverTests.cs) 覆盖源文件诊断与增量缓存。宿主绑定和口上命令共用签名与调用发射逻辑。
- [运行时契约测试](../tests/EraScript.Tests/GeneratedContractsTests.cs) 覆盖按领域注册、配置继承后的约束、字段别名与跨后端不可变存档。

### v1.x 工作顺序

| 阶段 | 进度与下一项验收 |
|---|---|
| P1 多语言管理 | 已实现。`status`、`diff`、`sync`、`check` 共用比较结果，改动原文后可取回旧译并复核 |
| P2 生成器 | 已实现。[字段规则](GENERATORS_AND_LOCALIZATION.md#跨实体引用与配置手册)驱动取值与引用校验、LSP 和 `ers schema` 导出 |
| P3 ERK 创作 | 已实现。[跨章节状态](ERASCRIPT_SPEC.md#跨章节状态)支持四种 VM 和试走快照，预设可组合，[流程诊断](ERASCRIPT_SPEC.md#流程诊断)覆盖无条件调用环、标签跳转环和不可达正文 |
| P4 编辑器 | 已实现。[剧本导航与快速修复](LSP_AND_DEBUGGER.md#剧本导航与快速修复)覆盖显式导入、别名、角色和演出资源。验证[编辑行为](../tests/EraScript.Tests/LspStoryEditingTests.cs)与真实客户端协议 |
| P5 运行时 | 已实现。[共享运行时](REFACTORING.md#4-运行时与后端)覆盖钩子、模块缓存、热重载与错误映射；[兼容边界测试](../tests/EraScript.Tests/SaveCompatibilityTests.cs)覆盖旧版剧本快照、缺字段舞台书签、ERAB v1–v4 离线包及 `[EraSerializable]` 演进；[长周期稳定性测试](../tests/EraScript.Tests/StabilityAndStressTests.cs)验证缓存驻留、故障恢复与全后端一致 |
| P6 宿主与 Mod | 上游已完成。[脚本、配置和 Mod](ERASCRIPT_SPEC.md#脚本配置和-mod-的内容标签)与剧本共用标签开关，[茶会示例](../example/README.md#试用事件开关)验证依赖过滤、道具注册和事件触发；8 包 NuGet（含 `buildTransitive` 原生库隔离、`EraScript.Generators` 分析器布局与 `ers` 独立工具）已完成独立打包与 `PackageReference` 消费端验收，下游按需验收日程与地图事件 |

### 后续生态扩展方向（v1.x）

   - 下游游戏引擎（Godot 4 / Unity / 自研 .NET 宿主）独立桥接模板仓库与创意工坊打包脚手架。
