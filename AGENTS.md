# EraScript — 独立仓库开发协作规范

本仓库是 **EraScript（`.ers`）** 语言编译器、Roslyn 源生成器与零 Lua 标准库裸机运行时的独立上游库（供 `EgoPro` 等 .NET / Godot 项目单向引用）。

## 核心铁律

1. **零引擎耦合**：严禁引用 `Godot.*`、`UnityEngine.*` 或特定游戏（如 `EgoPro.*`）业务命名空间，保持纯 .NET 10 / `netstandard2.0` 独立可测试。
2. **零 Lua 内置库暴露**：`EraRuntime` 默认使用裸机 `LuaState.Create()`，严禁开启 Lua 原生 `os`/`io`/`debug`/`package`/`string`/`table`/`math` 标准库；所有能力通过 C# Opt-In + `[EraModule]` 源生成器注入。
3. **零反射单点真源**：新增宿主模块、类型绑定、`.erc` 配置块或 `.erk` 口上钩子/演出指令优先使用 `EraScript.Generators`（`[EraModule]` / `[EraGlobal]` / `[EraHostType]` / `[EraSerializable]` / `[EraConfig]` / `[EraKojoHook]` / `[EraKojoLibrary]`），禁止手写重复的 LuaFunction 胶水、去糖规则表、LSP 指令表与类型目录副本。
4. **0 警告 0 错误**：`Directory.Build.props` 全局开启 `<Nullable>enable</Nullable>` 与 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`，所有改动必须通过 `dotnet test tests/EraScript.Tests/EraScript.Tests.csproj`。

## 设计原则

以单一职责、可读性和模块化为主。先说明一项改动由哪个模块负责，再写实现。

- 按变化原因组织代码。让调用者从入口读出主要步骤，领域规则放在对应模块。示例见[编译、工作台与语言服务职责表](docs/REFACTORING.md)。
- 优先使用能表达业务含义的名称、明确的参数和顺序直观的控制流。注释说明这样处理的原因及边界条件。
- 模块通过清晰的输入和结果协作。默认使用程序集内的具体类型，在确实需要独立替换或存在多个实现时提取接口。保持稳定的公开入口。
- 用行为测试验证边界。行数、文件数和接口数量不作为重构验收指标。示例见[工作台模块测试](tests/EraScript.Tests/WorkspaceModuleTests.cs)。

## 文档索引

- 完整语言、Jai 特性、工作台与本地化规范：[docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md)
- C# 与 `.ers`、`.erc`、`.erk` 双向交互指南：[docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md)
- 多 Lua 标准目标与可插拔 VM 后端指南：[docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md)
- Roslyn 源生成器、工作台与多格式本地化：[docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md)
- Lua / `.luarc.json` / EmmyLua 双向互操作实战：[docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md)
- 传统 EraBasic 迁移至现代 `.erc`/`.erk`/`.ers` 指南：[docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md)
- 社区 Mod 架构、四层沙箱安全与热重载规范：[docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md)
- LSP、统一格式化器、源码级 DAP 调试与 `EraBundle` 预编译：[docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md)
- 项目库演进路线图与文档总规划（v0.1 → v1.0）：[docs/ROADMAP.md](docs/ROADMAP.md)

## 配置与口上变更的验证入口

- `.erc` 的内置定义见 [EraBuiltInConfigs.cs](src/EraScript/Config/EraBuiltInConfigs.cs)，`mod.erc` 清单见 [EraModSystem.cs](src/EraScript/Modding/EraModSystem.cs)。字段、复合动词和映射动词的端到端用例见 [XmakeDslTests.cs](tests/EraScript.Tests/XmakeDslTests.cs)。
- `.erk` 的钩子、命令、元数据与节奏标签见 [EraBuiltInKojo.cs](src/EraScript/Kojo/EraBuiltInKojo.cs)。检查 `SchemaOnly`、本地化、别名、命令安装与非默认后端，见 [ErkKojoTests.cs](tests/EraScript.Tests/ErkKojoTests.cs)。
- 界面和角色台词用 `.erk` 顶层 `@TEXT` 或 `@KOJO` 演出。修改静态文本时检查 [KojoTextTests.cs](tests/EraScript.Tests/KojoTextTests.cs) 的无执行读取、本地化、可视化往返和打包兼容性。
- 演出按[人物、场景与动作、字幕、节奏、声音](src/EraScript/Kojo/Stage/)拆分，由宿主按需安装。先复用 `ArgumentStyle` 和 `StageEffect`。用 [KojoSectionTests](tests/EraScript.Tests/KojoSectionTests.cs) 验证段尾、提前返回与分发，用 [KojoStageTests](tests/EraScript.Tests/KojoStageTests.cs) 验证参数、绑定与预览。
- 发言块及行末选项见 [ErkKojoParser.Dialogue](src/EraScript/Parsing/ErkKojoParser.Dialogue.cs) 和 [台词参数](src/EraScript/Parsing/ErkKojoParser.DialogueOptions.cs)。用 [KojoSpeakerTests](tests/EraScript.Tests/KojoSpeakerTests.cs) 和 [KojoDialoguePlaybackTests](tests/EraScript.Tests/KojoDialoguePlaybackTests.cs) 检查缩进、句内节奏、稳定翻译键和跨后端播放。
- 修改本地段落绑定、发言人别名、随机池或配音时，分别检查 [KojoSectionBindingTests](tests/EraScript.Tests/KojoSectionBindingTests.cs)、[补全](tests/EraScript.Tests/LspDescriptorTests.cs)、[KojoRandomPoolTests](tests/EraScript.Tests/KojoRandomPoolTests.cs)和 [KojoVoiceTests](tests/EraScript.Tests/KojoVoiceTests.cs)。静态预览复用参数绑定与分支头解析。语言回退由上游处理，音频文件和播放设备由宿主管理。
- `@LABEL` 与 `@JUMP #name` 保留段内作用域，`@FRAGMENT` 复用段落参数规则。行内命令通过 `AllowInline` 单独开放。验证[段内跳转](tests/EraScript.Tests/KojoLabelTests.cs)、[行内演出](tests/EraScript.Tests/KojoInlineActionTests.cs)和标签的定义、引用与重命名。
- 跨文件复用用 `@IMPORT` 和独立片段库。检查[签名、预览与 ERAB v3](tests/EraScript.Tests/KojoFragmentLibraryTests.cs)及 LSP 依赖失效。并行只调度呈现回调，用[舞台测试](tests/EraScript.Tests/KojoStageTimelineTests.cs)验证冲突、取消、整句回退与 `Seal()`。
- 场景切换与动作共用 [EraStageCue](src/EraScript/Kojo/Playback/EraStageCue.cs)。改动时用[演出测试](tests/EraScript.Tests/KojoSceneTests.cs)验证独立指令、行内分组、书签边界和 `ers preview --timeline`。静态预览复用台词规划器。
- 参数化演出预设复用 `@FRAGMENT`。镜头、多人走位与 `--resources` 的资源检查见[走位测试](tests/EraScript.Tests/KojoBlockingTests.cs)。检查未选分支和已绑定的片段参数，保持资源文件读取在宿主侧。
- 用[外观测试](tests/EraScript.Tests/KojoAppearanceTests.cs)验证 `@LOOK`、`@FACE`、资源键和书签。用[分支测试](tests/EraScript.Tests/KojoBranchTraceTests.cs)验证 `ers preview --branches`。记录试走结果时避免重复计算条件或再次抽取随机数。
- `@LET` 和 `@SET` 由[局部作用域](src/EraScript/Parsing/ErkKojoParser.Variables.cs)管理。检查[布尔诊断和跨后端循环](tests/EraScript.Tests/KojoVariableTests.cs)以及同名变量的补全与重命名。`@PRESET` 复用行内命令校验，见[预设测试](tests/EraScript.Tests/KojoPresetTests.cs)。CLI 和宿主的语言回退共用 [EraResourceResolver](src/EraScript/Kojo/Playback/EraResourceResolver.cs)，用[多语言清单测试](tests/EraScript.Tests/KojoResourceTests.cs)检查每种语言。
- `@STATE` 把声明和读写分开处理。修改[声明](src/EraScript/Parsing/ErkKojoParser.State.cs)或[存档](src/EraScript/Runtime/EraStoryState.cs)后，验证[四个后端、快照和 CLI](tests/EraScript.Tests/KojoStoryStateTests.cs)以及跨章引用与重命名。预设组合复用 `@CALL` 绑定。[语义检查](src/EraScript/Semantics/EraTypeChecker.StoryFlow.cs)负责校验目标与调用环，标签降级前检查不可达语句。参考[流程测试](tests/EraScript.Tests/KojoFlowTests.cs)。
- `RegisterToCatalog` 配置静态目录。运行时安装和嵌入式 `EraLspWorkspace.ConfigureCatalog` 分别接入。改动内置高亮元数据后，从仓库根运行 `dotnet run --project src/EraScript.Lsp -- --generate-grammars . --format all` 并检查产物差异。
- 变更编辑器查询时，检查[描述符用例](tests/EraScript.Tests/LspDescriptorTests.cs)和[客户端协议](tests/EraScript.Tests/LspServerTests.cs)。配置、口上、脚本与 C# 兼容推断的职责见[重构指南](docs/REFACTORING.md)。
- 剧本导航按解析器记录的名称位置和实际导入路径绑定。资源类别复用 [ResourceSlots](src/EraScript/Visual/ErkStageResources.cs)，清单读取走工作区 VFS。修改补全、快速修复或 `actorConfigKinds` 后运行[剧本编辑测试](tests/EraScript.Tests/LspStoryEditingTests.cs)并核对客户端协议。
- 示例和工具链分别参考 [星光咖啡馆](example/README.md) 与 [VS Code 扩展](tooling/vscode-erascript/README.md)。

- 内置配置与口上清单由 `[EraRegistry(BuiltInOnly = true)]` 自动收集。按领域划分时使用 `[EraRegistryGroup]`。新增导出需检查 [Roslyn 诊断和增量测试](tests/EraScript.Tests/GeneratorDriverTests.cs) 与[跨后端契约](tests/EraScript.Tests/GeneratedContractsTests.cs)。

## 仓库 Skills（`skills/` 与 `.agents/skills/` 同步维护）

顶层 [`skills/`](skills/README.md) 目录存放供其他 AI 编程助手（Claude Code / Codex / Cursor / Windsurf / Antigravity）与下游游戏仓库直接复制或安装的完整 EraScript Skills，并与 `.agents/skills/` 保持一致：

- `skills/erascript/`（同步 `.agents/skills/erascript/`）：编写 `.ers` / `.erc` / `.erk`、Roslyn 宿主绑定、`EraWorkspace`、4 大 VM 后端与多格式本地化指南。
- `skills/xmake-dsl-design/`（同步 `.agents/skills/xmake-dsl-design/`）：Xmake 风格声明式 DSL 规范（描述域/脚本域分离、隐式作用域栈、`set_`/`add_`/`remove_` 动词代数），指导 `build.ers`、纯 Xmake 风格 `.erc` 与 `mod.erc`（注：旧式关键字+花括号 `.erc` 语法已彻底废除）。
- `skills/era-game-architecture/`（同步 `.agents/skills/era-game-architecture/`）：反绿皮现代 Era 游戏架构、精简 6 块对象优先 `.erc` 与三形态 `talent` 规范。
- `skills/erascript-modding-and-tooling/`（同步 `.agents/skills/erascript-modding-and-tooling/`）：社区 Mod 系统（`mod.erc`/`mod.json`、`@base` 与 `@<mod>` VFS 四层沙箱、`EraHotReloadManager`）、`ers` CLI、LSP/DAP 源码调试、`EraBundle` 与 `.luarc.json`/Lua 双向混用指南。
- [`skills/erascript-dev/`](skills/erascript-dev/SKILL.md)（同步 `.agents/skills/erascript-dev/`，用于上游开发）：维护与扩展 `EraScript` 编译器、类型推导、多 Lua 目标、源生成器与沙箱 VM 后端。
