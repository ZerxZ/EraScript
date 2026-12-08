# EraScript 项目库演进路线图与文档总规划（v0.1 → v1.0）

本文档规划独立开源库 **`EraScript`（`.ers` / `.erc` / `.erk`）** 从已完成的核心与工具链基线（`v0.1` + `v0.2` ✅）演进至生产级稳定版（`v1.0`）的阶段目标、架构里程碑、文档体系规划、包拆分矩阵、验收标准（DoD）以及与下游宿主项目（如 `EgoPro` / Godot / 独立 .NET 游戏引擎）的解耦协作节奏。

> **核心原则**：`EraScript` 始终保持 **100% 引擎无关、零 Lua 标准库沙箱、零反射单点真源、`.erc`/`.erk`/`.ers` 纯文本唯一真源、动态书写体验与静态类型提示并重**，绝不向核心库渗入任何特定游戏或引擎（Godot/Unity）的业务逻辑。

---

## 一、演进总览

```mermaid
flowchart LR
    V01["v0.1 ✅<br/>编译器内核 + 渐进推导<br/>6 Lua目标 + 多VM后端<br/>三文件分层 + Lua/.luarc"] --> V02["v0.2 ✅<br/>模块图 + 沙箱配额 + 跨后端生成<br/>Studio S1 + SRP模块化<br/>多错误恢复 + 单源对齐"]
    V02 --> V03["v0.3 ✅<br/>协程调度 + 零反射双向序列化<br/>增量热重载 + ers CLI<br/>Studio 素材与协议挂载"]
    V03 --> V04["v0.4 ✅<br/>IDE 工具链 (LSP + Formatter)<br/>References / Rename / Formatting<br/>Studio 真VM试玩 + 翻译台 + 覆盖率"]
    V04 --> V05["v0.5 ✅<br/>源码级调试器 EraDebugger + DAP<br/>离线预编译 EraBundle (.g.cs)<br/>O(1)跳表 / 200-local溢出"]
    V05 --> V10["v1.0 ✅<br/>契约稳定 + NuGet 多包配置<br/>三平台 GitHub Actions CI<br/>全套 10 份官方文档齐备"]
```

---

## 二、版本里程碑规划

### v0.1：编译器内核、三文件分层与多后端 MVP（已完成 ✅）

**定位**：验证语言表达力、类型推导、多目标 Lua 代码生成、多 VM 零标准库沙箱、原生 Lua 互操作与 Roslyn 源生成器全链路跑通。

- **已交付能力**：
  - 两段式 `ReadOnlySpan<char>` `EraLexer` + `Pidgin` `EraParser` + 不可变 `sealed record` AST；
  - 融合语法：现代 C# 12–14（`@Attribute` 装饰器、主构造 `class`、`record` + `with`、`interface`、`enum`、空安全 `?.`/`??`/`??=` 与流窄化、切片 `[^1]`/`[a..b]`）、Jai（`defer`、`using`、增强 `for`、`#assert`/`#run`、`#complete`/`#through`）、JS/TS & YueScript（`|>`、链式比较、零分配 `in`、列表推导、解构/展开）；
  - **渐进式全自动类型推导 + 零类型体操护栏（`ERA223`）**：类型标注完全非强制、无标注多态函数调用点特化、对象字面量（含属性简写）动态扩展形状与 `ERA214` 提示、内建 `Map<K, V>` 与 `Result<T, E>`、`InferredTypeHint` 元数据，并由 `ERA223` 拦截自定义泛型 `<T>` 与底层元表操作以保障可读性；
  - **6 大 `LuaTarget`**：`Lua51`、`LuaJIT`、`Lua52`、`Lua53`、`Lua54`（`<const>`）、`Luau`（原生 `continue`/复合赋值/内联三元）；
  - **4 大零 Lua 标准库沙箱后端**：`EraScript.Runtime`（`LuaCSharp`，支持脚本零 `await` 异步挂起）、`EraScript.Runtime.NuLua`（原生 Lua 5.4 & Luau 异步挂起）、`EraScript.Runtime.NLua`（C Lua 5.4）、`EraScript.Runtime.MoonSharp`（`CoreModules.None`），共享 `IEraLuaBackend` + `EraEngine`；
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
   - 通过 `EraModuleExports` 跨文件传递导出符号表（函数、`record`/`partial class`/`interface`、`enum` 与常量类型）；
   - 循环依赖静态检测（`ERA220`）与未解析导出项检测（`ERA221`）；
   - `.erc` 纯 Xmake 风格声明式配置（彻底废除旧式关键字+花括号配置块）、`includes("...")` 与多级 `_defaults.erc` / `defaults("kind")` / `no_auto_defaults()` / `extends(...)` 静态合并，`data/chara/` 角色目录规范落地。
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
7. **内建辅助函数单源对齐（`EraRuntimeBootstrap` & `EraRuntimeHelpers`）**：
   - 确立 `PureLuaIntrinsicNames` + `HostBridgeIntrinsicNames` 单点真源清单；
   - `EraRuntime` 与 `EraEngine`（`LuaCSharp` / `NLua` / `MoonSharp` / `NuLua`）共享 `EraRuntimeBootstrap.PureLuaIntrinsicsChunk` 与 `EraRuntimeHelpers`。
8. **大规模工程底座、LSP/三端单源高亮与 SRP 模块化升级**：
   - 语言与运行时：`match` 上下文语法与 O(1) 常量跳表、可变参数 `...args: T[]`、`static let`、Lua 200 局部变量自动溢出、SourceMap Unicode 反向还原、一等 `Result<T, E>`、`EraFlowController`（`Flow.suspend`/`transition`/`RunStageLoopAsync`）、`EraWorkspace.CheckAsync()`；
   - `.erc` 与 `.erk` 深度完善：移除全部 `.erc` 词法关键字（零变量/DSL 冲突）、目录级 `_defaults.erc`/`defaults.erc` 自动继承与 `defaults("kind")`/`no_auto_defaults()`、实体 `extends`、工作区重复键/ID（`ERA228`）与断链引用（`ERA229`）校验；`.erk` 切换为 `aria.smile:`/`.smile:` 点号表情、目录自动绑定 `self`、`@RANDOM`/`@MATCH`/`@WHILE`/`@CALL`/`@JUMP`、`${expr}` 插值、`>` 旁白转义与 `/* */` 注释；
   - `EraScript.Lsp`（含 `EraGrammarSpec` 单源驱动 TextMate / CodeMirror / highlight.js）与 `EraScript.Runtime.NuLua`（Lua 5.4 / Luau）已落地；
   - 核心编译器与工具链按单一职责（SRP）完成全面拆分，消除多处重复实现。

#### 验收达成情况（DoD ✅）
- 全仓库 **142 项 xUnit 测试全绿**，`.NET 10` 全解 **0 警告 0 错误**，四段式 `EraScript.Example` 与跨 4 大 VM 后端全链路验证通过。

---

### v0.3：协程调度、零反射双向序列化、热重载与 `ers` CLI（已完成 ✅）

**定位**：补齐叙事/RPG 宿主最关键的运行期基础设施与独立命令行工程化体验。

#### 已交付能力 ✅
1. **一等协程挂起与调度器（[EraCoroutineScheduler.cs](../src/EraScript/Runtime/EraCoroutineScheduler.cs)）**：
   - `Suspend()` / `Suspend<T>()` → One-Shot `EraContinuation` / `EraContinuation<T>`（原子 CAS 单次结算，先摘除挂起槽再结算 `TaskCompletionSource`，杜绝重挂竞态）；
   - `DisposalToken` 与按 `tag` 精确取消（`CancelAll(tagFilter)`），已接入 `EraRuntime.Coroutines` 与 `EraEngine.Coroutines` 并在 `Dispose()` 自动安全取消全部挂起协程；
   - 零闭包 `AwaitAsync<TState, TResult>` 热路径重载。
2. **零反射双向序列化器（AOT / Trim 友好）**：
   - [EraSerialization.cs](../src/EraScript/Serialization/EraSerialization.cs) + [EraSerializerGenerator.cs](../src/EraScript.Generators/EraSerializerGenerator.cs)：扫描 `[EraSerializable]` 生成零反射 `IEraFormatter<T>` 并经由 `[ModuleInitializer]` 自动注册，跨 4 大 VM 后端无损往返。
3. **增量编译与热重载管理器（[EraHotReloadManager.cs](../src/EraScript/Workspace/EraHotReloadManager.cs)）**：
   - 依赖 DAG 最小脏子图重编、SHA-256 持久化磁盘缓存（`.lua` + `.map.json`）、`UnregisterBySourceFile` + `Coroutines.CancelAll` 无痕热替换钩子。
4. **独立命令行工具 `EraScript.Cli`（`ers`，[src/EraScript.Cli/](../src/EraScript.Cli/)）**：
   - 完整提供 `ers check`、`ers build`、`ers fmt`、`ers pack`、`ers run`、`ers i18n`、`ers dap`、`ers studio`。
5. **Studio S2 素材与宿主扩展清单协议（[StudioWorkbenchService.cs](../src/EraScript.Studio/StudioWorkbenchService.cs)）**：
   - 自动挂载 `/assets`（`bg`/`chara`/`bgm`/`se`）静态预览与 `studio.manifest.json` 宿主扩展发现（`/api/assets`）。

---

### v0.4：IDE 工具链（三端语法 + LSP + Formatter）与 Studio S3（已完成 ✅）

**定位**：在 VS Code / JetBrains Rider 与浏览器 Studio 中全面释放「动态书写 + 静态提示 + 真运行时试玩 + 双语翻译台」生产力。

#### 已交付能力 ✅
1. **三端单源语法高亮与 VS Code 扩展（`tooling/vscode-erascript` & `tooling/grammars`）**：
   - 由 [EraGrammarSpec.cs](../src/EraScript.Lsp/Grammars/EraGrammarSpec.cs) 单点真源一键派生 TextMate、CodeMirror 6 与 highlight.js。
2. **纯 C# 语言服务器 `EraScript.Lsp`**：
   - 完整实现 Diagnostics、Completion、Hover、Signature Help、Inlay Hints、Document Symbols、Semantic Tokens、Go to Definition、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）与 **Document Formatting**（`textDocument/formatting`）。
3. **统一源码格式化器 `EraFormatter`（[EraFormatter.cs](../src/EraScript/Formatting/EraFormatter.cs)）**：
   - 保留 `//`、`--`、`/* */` 注释与空行节奏，统一格式化 `.ers` / `.erc` / `.erk` 并严格保证幂等性，同时服务 `ers fmt`（含 `--check`）与 LSP。
4. **EraScript Studio S3 工作台后端能力（[StudioWorkbenchService.cs](../src/EraScript.Studio/StudioWorkbenchService.cs)）**：
   - 真 `EraRuntime` + `EraSandboxLimits` 交互试玩与前后变量 Diff（`POST /api/playtest/run`）；
   - 多格式双语翻译台读写与 `ERA302`/`ERA303` 实时校验（`GET /api/i18n/load`、`POST /api/i18n/save`）；
   - 角色-口上覆盖率矩阵（`GET /api/analytics/coverage`）与全局符号引用反查（`GET /api/analytics/references`）。

---

### v0.5：源码级断点调试器（DAP）、离线预编译包与编译优化（已完成 ✅）

**定位**：完善源码级断点调试、发布期零解析零磁盘 IO 启动与大规模脚本执行性能。

#### 已交付能力 ✅
1. **协议无关调试内核 `EraDebugger` + 标准 DAP 会话 `EraDapSession`（[src/EraScript/Debugging/](../src/EraScript/Debugging/)）**：
   - 依托 `EraSourceMap` 还原 `.ers`/`.erk` 真实行号并反混淆 Unicode 变量名，支持行断点、条件断点、Step In/Over/Out、Pause、调用栈变量检视与 `ers dap [--port 4711]`；
   - 内建 IDE 断连防死锁保护（`DetachClient()` 自动唤醒挂起线程并降级为 no-op）。
2. **离线预编译二进制包与嵌入式 C# 生成（[EraBundle.cs](../src/EraScript/Packaging/EraBundle.cs)）**：
   - 零 JSON、零反射紧凑二进制格式 `.erabundle` 与 `ReadOnlySpan<byte>` C# `.g.cs` 源码生成（`ers pack`），配合 `EraRuntime.LoadBundleAsync` / `EraEngine.LoadBundleAsync` 实现发布版零解析、零磁盘 IO 启动。
3. **发射器与 VM 深化**：
   - `switch`/`match` O(1) 常量分发表优化、Lua 200 局部变量自动溢出保护（`LocalSpillThreshold`）以及 `NuLuaBackend`（原生 Lua 5.4 + Luau）。

---

### v1.0：契约稳定、NuGet 矩阵、跨平台 CI 与全套文档（已完成 ✅）

**定位**：稳定 API 与诊断码语义、三平台自动化 CI 校验与完整 10 份官方文档矩阵。

#### 已交付清单 ✅
- `Directory.Build.props` 统一 `Version=1.0.0`、MIT 许可与确定性构建（`<Nullable>enable</Nullable>` + `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`）；
- 配置跨平台 GitHub Actions CI 与 NuGet 打包流水线（[.github/workflows/ci.yml](../.github/workflows/ci.yml)：Ubuntu / Windows / macOS 全矩阵构建、xUnit 测试、`ers check`、Studio 前端构建与 8 包 `dotnet pack`）；
- 补齐全部 10 份规划文档（见下表）。

---

## 三、文档体系总规划（Documentation Roadmap）

为确保文档随代码同步演进、既服务引擎集成者也服务 Mod/口上创作者，本仓库文档按 **核心规范 / 宿主集成 / 工具链 / 创作实战** 四个象限规划：

| 文档路径 | 面向读者 | 覆盖主题 | 当前状态 | 目标版本 |
| :--- | :--- | :--- | :--- | :--- |
| [docs/ERASCRIPT_SPEC.md](ERASCRIPT_SPEC.md) | 全部开发者 | `.ers`/`.erc`（纯 Xmake DSL）/`.erk` 完整语法、渐进推导与 `ERA223` 规范、Jai 特性、诊断码（`ERA001`–`ERA401`）与编译规范 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/CSHARP_INTEROP.md](CSHARP_INTEROP.md) | .NET 宿主开发者 | C# ↔ `.ers`/`.erc` 双向调用、异步零 `await` 挂起、对象写回代理、事件钩子与错误处理 | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/BACKENDS_AND_TARGETS.md](BACKENDS_AND_TARGETS.md) | 宿主/架构师 | 6 大 `LuaTarget` 差异、4 大零标准库 VM 后端（含 `NuLua`）对比、`EraSandboxLimits` 与自定义 `IEraLuaBackend` | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/GENERATORS_AND_LOCALIZATION.md](GENERATORS_AND_LOCALIZATION.md) | 宿主/翻译团队 | Roslyn 源生成器、`EraWorkspace`/`build.ers`、EmmyLua/LuaLS `.luarc.json` 双向互操作与 5 格式 i18n | ✅ 已就绪（持续同步） | v0.1 → v1.0 |
| [docs/STUDIO_AND_VISUAL_EDITOR.md](STUDIO_AND_VISUAL_EDITOR.md) | 剧作者/工具开发者 | `EraScript.Studio`（React + HeroUI v3）架构、双向 Visual IR、REST API 契约与 S1→S4 路线 | ✅ 已新建 | v0.2 → v1.0 |
| [docs/ROADMAP.md](ROADMAP.md) | 维护者/社区 | v0.1 → v1.0 版本演进、Studio 路线、文档规划、NuGet 矩阵与下游联动 | ✅ 已更新 | 全周期 |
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
| **`v0.2` ✅** | 跨文件 `import`/`export` 模块图、Xmake `.erc` + `_defaults.erc` 模板、`EraSandboxLimits`、跨后端源生成、**Studio S1 MVP**、多错误恢复与 `__era_*` 单源对齐 | 完整角色养成循环、可视化口上/角色初版创作流与安全 Mod 执行 |
| **`v0.3` ✅** | `EraCoroutineScheduler` + `DisposalToken`、零反射双向序列化、增量热重载、`ers` CLI、**Studio S2（素材/`studio.manifest.json`）** | 安全切场取消协程、存档与配置热重载、带静态素材挂载的口上编写 |
| **`v0.4` ✅** | 三端单源语法高亮、`EraScript.Lsp`（References/Rename/Inlay Hints/Xmake `.erc` 补全）、`ers fmt`、**Studio S3（真 VM 试玩 + 翻译台 + 覆盖率）** | Mod 创作者完整 IDE 工具链与社区众包翻译闭环 |
| **`v0.5` / `v1.0` ✅** | `EraDebugger` + TCP DAP 源码断点、`EraBundle` 预编译嵌入产物、`NuLuaBackend`、社区双 Mod 沙箱示例（`example/mods/`）、可分发 `skills/` 与 NuGet 1.0 稳定矩阵 | Mod 断点调试、发布期零解析打包、多 AI 协同创作与多宿主稳定分发 |

---

## 五、当前基线状态与持续演进方向（v1.0+）

1. **`v0.1` → `v1.0` 全部里程碑已交付 ✅**：
   - 全仓库 **152+ 项 xUnit 测试全绿**，`.NET 10` 全解决方案 **0 警告 0 错误**；
   - `.erc` 已全面收敛为无词法关键字冲突的 **纯 Xmake 声明式 DSL**，并与 `EraScript.Lsp`、三端语法生成器（TextMate / CodeMirror 6 / highlight.js）、`EraFormatter`、`ErcVisualCodec` 单源同步；
   - 五段式 `example/`（含 `lua_interop/` 与 `mods/` 双社区 Mod 沙箱）及顶层 [`skills/`](../skills/README.md) AI Agent Skills 合集开箱即用。
2. **后续生态扩展方向（v1.x）**：
   - VS Code Custom Editor 内嵌 `EraScript.Studio` Webview 分栏编辑；
   - 下游游戏引擎（Godot 4 / Unity / 自研 .NET 宿主）独立桥接模板仓库与创意工坊打包脚手架。
