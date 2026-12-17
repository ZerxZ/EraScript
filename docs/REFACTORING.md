# EraScript 重构计划

目标是让修改一条语言规则只改一个实现，并能用脚本、工作台、热重载和编辑器测试验证。保留现有仓库、公开入口、包名和脚本格式，按功能逐步替换内部实现。版本里程碑见[路线图](ROADMAP.md)。

## 设计优先级

**单一职责、可读性、模块化**是各阶段共同的验收标准。

1. **单一职责**。为模块写出一个明确的变化原因。例如，改变循环导入的判定只影响编译排序。改变哪些文件需要一起重编只影响失效传播。两者都涉及依赖关系，规则和测试各自独立。
2. **可读性**。入口按执行顺序组织步骤，参数名能区分宿主目录、源文件路径和 VFS 边界。让错误路径尽早返回，注释解释时序、状态归属和兼容性约束。若一次普通修改需要反复跳转、追踪多处共享状态，就重新审视边界。
3. **模块化**。将一起变化的规则放在同一目录，用小范围的输入和结果连接模块。保留现有程序集和公开 API。具体类足够时直接调用，需要多个实现时再考虑接口。

评审时用一个真实修改检验拆分。例如要新增一条跨实体引用校验，先在字段声明 `[EraReference]`，再用 [ConfigRuleTests](../tests/EraScript.Tests/ConfigRuleTests.cs) 验证工作台和编辑器。这个变化应当可以独立于构建队列、缓存格式和编辑器协议完成。

## 先保住什么

基线提交为 `cabf45d`。当时 `src/` 有 122 个受版本控制的 C# 文件、45,437 行（含空行和注释），上游通过 205 项测试。先解决能产生不同结果的重复实现。文件长度只用于定位阅读成本。

| 使用方 | 兼容面 | 验证方式 |
| --- | --- | --- |
| EgoPro | `[EraConfig]`、自定义动词、`ConfigDecl`、目录注册、`EraRuntime`、`@TEXT` 和演出 | 编译整个解决方案，运行内容与游戏测试及结构检查 |
| YGOProSharp | 词法单元和 AST、`EraCompiler`、`HostTypeCatalog`、`EraEngine`、NLua | 打开 `EnableLocalEraScript` 编译并运行 EgoOcg 测试 |
| 作者与编辑器 | 文件分层、诊断码与位置、中文标识符、源码映射、本地化键、补全和悬停 | 对照同一份脚本在不同入口的结果，运行示例、CLI 和 LSP 测试 |
| 嵌入式宿主 | 显式按组注册、实例所有权、零 Lua 标准库、模块边界、协程取消 | 四种 VM 后端测试，NuLua 分别检查 Lua 5.4 和 Luau |

下游只用于验证。上游测试用最小独立样例重现问题，不引用游戏程序集。保持 .NET 10 和生成器的 `netstandard2.0` 目标。暂不拆 NuGet 包，也不引入第二份 AST 或长期并存的旧版编译器。

## 当前改造进度

第一阶段已落地。第二阶段已统一工作台、热重载和 LSP 的导入候选顺序与依赖传播算法。编辑器单独维护打开的文本、挂载上下文和文档缓存，支持脚本新增、更新、删除、关闭与更换导入目标。第三阶段已移除 LSP 在同一次分析中为收集导入而产生的重复解析。

第二阶段已覆盖热重载中的删除、重命名、恢复和宿主目录变更。管理器跟踪配置注册表、角色、素質和标志的隐式依赖，宿主可以在一次提交中完成路径调整并更新引用。使用方法见[增量热重载](MODDING_AND_SECURITY.md)。

第三阶段已拆开配置、口上和脚本查询。编辑器从当前文档的目录选择描述符，保留用户输入的别名和钩子参数说明。自定义配置实体按类型和键索引，跳转和重命名使用去糖前的键位置。影响全局目录的变更仍会重建索引。

第四阶段已统一钩子分发、按文件卸载、导入缓存、预编译包加载、错误映射和嵌套执行配额。[运行时契约测试](../tests/EraScript.Tests/RuntimeContractTests.cs)用同一组输入覆盖 `EraRuntime` 和 `EraEngine`。热重载保留显式的宿主回调，见[卸载与安装](MODDING_AND_SECURITY.md#卸载与安装)。

第五阶段已拆分解析器、类型检查器、配置生成器和剧本生成器。五个阶段的主要改造均已落地。下文记录各模块的修改入口和回归测试。后续根据具体的脚本行为或重复转换决定是否继续拆分。

### 代码导航

从 [EraCompiler](../src/EraScript/EraCompiler.cs)、[EraWorkspace](../src/EraScript/Workspace/EraWorkspace.cs) 或 [EraHotReloadManager](../src/EraScript/Workspace/EraHotReloadManager.cs) 开始阅读。后两个入口通过 [SourceBatch](../src/EraScript/Workspace/SourceBatch.cs) 共享本批次的语法树、已解析的引用、编译顺序和诊断。

| 需要修改的行为 | 主要实现 | 边界 |
| --- | --- | --- |
| 文件分析 | [FileAnalyzer](../src/EraScript/Compilation/FileAnalyzer.cs) | 负责类型检查、诊断、配置约束和文本提取，保留编辑器恢复的语法树 |
| 发射条件与结果 | [FileAnalysis](../src/EraScript/Compilation/FileAnalysis.cs) | 使用同一份配置上下文生成 Lua，保留失败单元的类型和词条 |
| 文件入队与构建消息 | [BuildQueue](../src/EraScript/Workspace/Build/BuildQueue.cs)、[BuildSession](../src/EraScript/Workspace/Build/BuildSession.cs) | 队列随工作台存在，每次运行单独收集消息、生成结果与导出 |
| 输入输出 | [WorkspaceModules](../src/EraScript/Workspace/Build/WorkspaceModules.cs)、[WorkspaceOutput](../src/EraScript/Workspace/Build/WorkspaceOutput.cs) | 外部模块走 VFS。检查模式保留内存事件并禁用文件输出 |
| 导入路径 | [ImportCandidates](../src/EraScript/FileSystem/ImportCandidates.cs) | 依次探测原路径及扩展名。VFS 先校验路径，工作台按已登记文件查找 |
| 引用解析与绑定 | [SourcePaths](../src/EraScript/Workspace/Dependencies/SourcePaths.cs)、[ModuleReferences](../src/EraScript/Workspace/Dependencies/ModuleReferences.cs) | 排序和导入绑定共享同一次路径选择 |
| 编译顺序 | [CompilationOrder](../src/EraScript/Workspace/Dependencies/CompilationOrder.cs) | 层次优先级、循环位置、同优先级的稳定顺序 |
| 重编范围 | [InvalidationGraph](../src/EraScript/Workspace/Dependencies/InvalidationGraph.cs)、[ReloadPlanner](../src/EraScript/Workspace/HotReload/ReloadPlanner.cs) | 沿新旧关系传播变化，分部声明可以双向关联，失败路径留待重试 |
| 批次复用 | [ReloadLayout](../src/EraScript/Workspace/HotReload/ReloadLayout.cs) | 比较合并前的语法树和导入路径。整批改动都满足条件后替换有变化的文件，保留编译顺序 |
| 默认值与目录登记 | [ConfigDefaults](../src/EraScript/Workspace/Configuration/ConfigDefaults.cs)、[ConfigIndex](../src/EraScript/Workspace/Configuration/ConfigIndex.cs) | 目录继承、显式 includes、基类字段，单独处理声明顺序 |
| 完整性校验 | [ConfigIntegrityValidator](../src/EraScript/Workspace/Configuration/ConfigIntegrityValidator.cs) | 只读目录，重复键、重复 ID 和悬空引用按原始位置报告 |
| 字段规则 | [生成器](../src/EraScript.Generators/Config/EraConfigGenerator.Rules.cs)、[字段校验](../src/EraScript/Config/EraConfigValidation.cs)、[引用](../src/EraScript/Config/EraConfigReferences.cs) | 生成器检查声明。编译器和工作台检查合并值。编辑器另行索引原始键跨度 |
| 配置手册 | [动词](../src/EraScript/Config/EraConfigVerbs.cs)、[导出](../src/EraScript/Config/EraConfigDocumentation.cs) | 字段与动词的说明、Markdown 和 JSON 使用同一批已注册的描述符 |
| 剧本状态 | [声明](../src/EraScript/Parsing/ErkKojoParser.State.cs)、[运行时](../src/EraScript/Runtime/EraStoryState.cs)、[快照格式](../src/EraScript/Runtime/EraStorySnapshot.cs) | 工作台比较同名初值。每个 VM 隔离进度。静态试走复制标量，文件读写归宿主和 CLI |
| 剧本流程 | [语义分析](../src/EraScript/Semantics/EraTypeChecker.StoryFlow.cs)、[语句块](../src/EraScript/Parsing/ErkKojoParser.Statements.cs) | 名称绑定后检查预设目标与调用环。标签降级前检查跳转环和不可达语句。两种循环复用[流程图](../src/EraScript/Kojo/KojoFlowGraph.cs)。预览与 LSP 直接复用编译诊断 |
| 热重载源码 | [ReloadSources](../src/EraScript/Workspace/HotReload/ReloadSources.cs) | 维护当前路径、解析结果和待撤销的已发布路径。管理器在宿主回调成功后确认交付 |
| 项目符号 | [HostTypeCatalog.Symbols](../src/EraScript/Semantics/HostTypeCatalog.Symbols.cs) | 以宿主声明为起点重建项目视图。空配置集也能撤销旧声明 |
| 隐式配置依赖 | [CatalogReads](../src/EraScript/Semantics/CatalogReads.cs)、[ConfigDependencies](../src/EraScript/Workspace/HotReload/ConfigDependencies.cs) | 类型检查时记录查找的全局名和访问的标志、素質集合。只将这些引用用于失效传播和缓存键 |
| 磁盘缓存 | [LuaOutputCache](../src/EraScript/Workspace/HotReload/LuaOutputCache.cs) | 只读写 Lua 和源码映射，输入文件集合由依赖图计算 |
| 工作区扫描 | [LspWorkspaceScanner](../src/EraScript.Lsp/Services/LspWorkspaceScanner.cs) | 索引与查找引用共享目录过滤，跳过目录链接，保留 `dist/meta/*.meta.lua` 声明 |
| 项目索引 | [LspProjectIndex](../src/EraScript.Lsp/Services/LspProjectIndex.cs) 和[工作区调度](../src/EraScript.Lsp/Services/EraLspWorkspace.Indexing.cs) | 由扫描器准备配置、宿主与元数据。工作区检查请求及输入版本后发布，取消保留原结果 |
| 引用查询 | [LspReferenceIndex](../src/EraScript.Lsp/Services/LspReferenceIndex.cs) 和[工作区查询](../src/EraScript.Lsp/Services/EraLspWorkspace.References.cs) | 维护名称与文件的双向关系。具体作用域、导入路径和编辑位置由各语言查询确定 |
| 编辑器文件访问 | [LspProjectFiles](../src/EraScript.Lsp/Services/Modules/LspProjectFiles.cs) | 同一个根目录及挂载表用于整条导入链。物理路径标识缓冲区，虚拟路径决定相对导入位置 |
| 编辑器模块分析 | [LspModuleAnalyzer](../src/EraScript.Lsp/Services/Modules/LspModuleAnalyzer.cs) | 用同一棵语法树收集导入并调用 `FileAnalyzer`。导入的脚本只做分析，直接请求的文档才发射 Lua |
| 文档失效与通知 | [LspDocumentCache](../src/EraScript.Lsp/Services/Modules/LspDocumentCache.cs)、[EraDiagnosticPublisher](../src/EraScript.Lsp/Handlers/EraDiagnosticPublisher.cs) | 根据依赖图清理缓存，只向受影响且打开的文档推送诊断，关闭时清除原文档的诊断 |

[语言服务测试](../tests/EraScript.Tests/LspModuleTests.cs)覆盖内存文件、同名模块优先级、循环、Lua、挂载隔离和越界。OmniSharp 客户端按打开、修改、关闭和磁盘通知的顺序，验证引用方诊断的产生与清除。

[模块测试](../tests/EraScript.Tests/WorkspaceModuleTests.cs)验证排序、循环位置、生成输入去重、配置诊断和导入目标变更。

[入口对照测试](../tests/EraScript.Tests/CompilationPipelineTests.cs)用同一脚本比较单文件、工作台与热重载。热重载只对受影响的文件重新做语义分析和发射。宿主注册或诊断策略变化会重新检查全部单元。

[热重载对照测试](../tests/EraScript.Tests/ReloadConsistencyTests.cs)用同一组当前源码启动新的管理器，逐文件比较成功状态、诊断、导出值类型、Lua 和源码映射。另有用例检查未修改单元复用、注册表缓存、同名宿主值恢复、取消和卸载重试。运行时状态的清理仍由宿主处理。

### 增量编辑性能

在仓库根执行 `dotnet run -c Release --project tests/EraScript.Performance`。这个[独立测量程序](../tests/EraScript.Performance/Program.cs)为每个场景预热 4 次，再分别报告 21 次操作的耗时中位数和当前线程分配字节数中位数。样本不计测试数据写入和清理。只有新建工作区场景计入项目索引和打开文档。首次引用查询另用一份已打开的工作区，计入创建引用索引的耗时。语言服务场景直接调用工作区 API，排除进程启动、客户端通信和界面渲染。操作系统可能已缓存测试文件。使用相同机器和构建配置比较结果，耗时不作为 CI 通过条件。

| 场景 | 复用范围 | 验证方式 |
|---|---|---|
| 1,000 个脚本导入同一个模块，编辑其中一个脚本 | 文件集、路径以及导入和包含关系不变时复用排序与依赖图。改动文件涉及类、接口、枚举、`@STATE` 或解析失败时重新准备批次。上次有批次诊断时也会重建 | 测量程序检查重编清单。[热重载对照测试](../tests/EraScript.Tests/ReloadConsistencyTests.cs)检查六种 Lua 目标、导入改向、改名和诊断恢复 |
| 热重载 1,000 份 `.erc` 中一件道具的名称和价格 | [ConfigValueEdits](../src/EraScript/Workspace/HotReload/ConfigValueEdits.cs) 比较声明及标量字段的类型。涉及跨文件约束时重建索引。[SchemaBatch](../src/EraScript/Semantics/HostTypeCatalog.Symbols.cs)在批次结束时为每个有改动的注册表生成一次快照 | 检查重编范围与输出值。对照全量构建验证越界值、继承、跨实体引用与旧快照 |
| 新建含 1,000 份配置的工作区并首次分析一份 `.erc` | [项目索引](../src/EraScript.Lsp/Services/LspProjectIndex.cs)在一次扫描中按目录复用清单查询。打开已索引的文件时直接接入编辑器文本 | 检查实体总数和首份文档的分析结果。[索引测试](../tests/EraScript.Tests/LspConfigInferenceTests.cs)还覆盖新出现的局部清单和关闭文档后的恢复 |
| 250 或 1,000 份配置中编辑一份已打开的 `.erc` | [ConfigFileIndex](../src/EraScript.Lsp/Services/Configuration/ConfigFileIndex.cs) 保存单文件结果。普通字段改动若保留键、引用位置和推断类型，[ConfigEntitySet](../src/EraScript.Lsp/Services/Configuration/ConfigEntitySet.cs)只替换生效的实体，保留原枚举顺序和旧查询结果 | 检查名称更新、同名覆盖和撤销覆盖。引用移动时恢复按路径汇总 |
| 修改道具价格，再请求这份配置和 48 个已打开的独立脚本 | 沿文件依赖图清理分析和导出。角色或素质改变全局目录时全部刷新。配置键的增删另行通知引用该类别的文件 | [协议测试](../tests/EraScript.Tests/LspModuleTests.cs)连续移除、恢复配置键，检查未编辑文档收到的 `ERA229` 及其清除 |
| 500 个脚本中定位声明、导入及使用共三处引用 | 分别测量第一次查找、重复查找和移动引用行后的查找。已建索引的普通编辑只更新改动文件的词条，再核对候选文件中的精确位置 | 检查命中总数和最后一处的位置。[引用测试](../tests/EraScript.Tests/LspReferenceIndexTests.cs)另查磁盘增删、编辑器覆盖、跨章冲突、取消及并发编辑 |
| 解析 2,000 行含发言人别名和旁白的 `.erk` | [逐行扫描](../src/EraScript/Parsing/ErkKojoParser.Scanning.cs)保留原始缩进。普通正文跳过指令匹配。单人发言直接查别名 | 检查段落和语句数量。[解析测试](../tests/EraScript.Tests/ParserContractTests.cs)覆盖混合换行、空格和不可达位置。[编辑测试](../tests/EraScript.Tests/LspStoryEditingTests.cs)检查别名重命名范围 |
| 再次编译同一份 2,000 行剧本 | [内存缓存](../src/EraScript/EraCompiler.cs)直接计算 UTF-16 码元的 SHA-256，避免分配整份转码文本。磁盘缓存格式保持不变 | 检查命中时复用同一结果。[编译测试](../tests/EraScript.Tests/CompilationPipelineTests.cs)区分未完成的代理对与替换字符，并验证路径、选项和清空缓存 |

[注册表生成器](../src/EraScript.Generators/Registry/EraRegistryGenerator.cs)的缓存用 Roslyn 的输出步骤单独验证。运行 `dotnet test tests/EraScript.Tests/EraScript.Tests.csproj --filter FullyQualifiedName~GeneratorDriverTests`，检查受影响组重新生成、无关组命中缓存和冲突位置更新。

[后台扫描测试](../tests/EraScript.Tests/LspIndexingTests.cs)用宿主注册回调暂停扫描，验证取消、覆盖请求、异常和连续输入。扫描期间普通 `.ers` 与 `.erk` 编辑只影响文档和引用。配置、挂载或宿主目录变更会使未发布的项目索引过期。嵌入方式见[后台索引与取消](LSP_AND_DEBUGGER.md#后台索引与取消)。

[CompilationCache](../src/EraScript/Compilation/CompilationCache.cs) 按最近访问顺序管理成功的单文件结果。默认上限为 256 条和估算 64 MiB，同时受两个上限约束。超大结果绕过缓存。测量时分别记录 `CacheEntryCount` 和 `EstimatedCacheBytes`，估值与进程内存分开解读。见[计量规则](ERASCRIPT_SPEC.md#单文件编译缓存)和[并发、缩容和绕过缓存测试](../tests/EraScript.Tests/CompilationCacheTests.cs)。

## 顺序与验收

### 1. 编译核心与工作台

原实现有三处独立的类型检查、Lua 发射和失败结果组装。热重载缺少配置约束和文本提取，工作台对同一批默认值计算两次，`CheckAsync` 会暂时改写调用方的输出设置。

- 单文件入口负责缓存和语法恢复。工作台负责批次、生成源码、跨文件分部合并和模块解析。热重载负责失效范围、缓存和宿主回调。
- 分析阶段接收已解析的 AST、目录、导入、诊断选项、默认值与继承结果。输出类型、诊断、本地化词条和发射需要的上下文。Lua 发射只接收通过检查的结果。
- 工作台每次运行创建独立会话，按顺序发布消息。检查模式保留内存里的 `CodeEmitted` 消息，禁用工作台文件写入。输入队列仍由同一个工作台消费。
- 验收包括六种 Lua 目标、三种文件、错误不发射、警告升级、回调追加源码、缓存与配置约束。允许的差异包括单文件的语法恢复、工作台和热重载的严格相对导入与跨文件检查。

### 2. 模块图与增量失效

把工作台、热重载和 LSP 的模块解析统一到同一份项目视图。输入包含虚拟路径、源文本版本、挂载、目录版本和编译选项。将读取文件与计算依赖边分开。先覆盖 import、显式 includes、祖先默认文件，再覆盖跨文件 extends、partial 和生成源码。

验收时从干净构建开始，依次修改、删除、恢复文件，分别比较增量结果与全量结果的诊断、导出、Lua 和源码映射。更改无关文件不能触发全量重编。失败后重复提交不能报告成功。越界路径仍由 VFS 拒绝。

### 3. 语言服务与描述符

[EraLspFeatures](../src/EraScript.Lsp/Services/EraLspFeatures.cs) 保留原有公开方法。请求先确定文档、光标和调用位置，再交给下列模块。

| 变化原因 | 负责模块 | 验证要点 |
| --- | --- | --- |
| 配置作用域与动词 | [ConfigScope](../src/EraScript.Lsp/Services/Configuration/ConfigScope.cs)、[ConfigSymbols](../src/EraScript.Lsp/Services/Configuration/ConfigSymbols.cs)、[ConfigArguments](../src/EraScript.Lsp/Services/Configuration/ConfigArguments.cs) | 目标类型决定可用字段。`defaults` 自己决定结束符。宿主的同名字段不会继承内置游戏预设 |
| 独立编辑器的配置识别 | [EraConfigSchema](../src/EraScript/Config/EraConfigSchema.cs)、[工作区清单](../src/EraScript.Lsp/Services/EraLspWorkspace.Resources.cs)、[ConfigKindInference](../src/EraScript.Lsp/Services/Configuration/ConfigKindInference.cs) | 宿主导出数据，工作区从 VFS 读取最近的目录。没有显式目录时才按文件推断带缩进字段的块名。见[目录及推断测试](../tests/EraScript.Tests/LspConfigInferenceTests.cs) |
| 配置实体定位 | [ConfigEntityIndex](../src/EraScript.Lsp/Services/Configuration/ConfigEntityIndex.cs) | 使用 AST 中的键跨度，区分同名的不同类型。宿主自定义实体的引用范围包括声明、显式继承和 `[EraReference]` 指向的键 |
| 静态台词 | [正文解析](../src/EraScript/Parsing/ErkKojoParser.Text.cs)、[翻译提取](../src/EraScript/Localization/ParaTranzExtractor.cs)、[打包](../src/EraScript/Packaging/EraBundle.cs) | 宿主按路径和键读取，不执行 Lua。见 [KojoTextTests](../tests/EraScript.Tests/KojoTextTests.cs) |
| 文案引用 | [模板扫描](../src/EraScript/Kojo/KojoTextTemplate.cs)、[插值解析](../src/EraScript/Parsing/ErkKojoParser.Interpolation.cs)、[编辑器](../src/EraScript.Lsp/Services/Kojo/KojoTextSymbols.cs) | 解析后统一检查键。提取器保留模板，预览和 Lua 发射使用本文件的正文。见[共用文案测试](../tests/EraScript.Tests/KojoManagedTextTests.cs) |
| 连续发言 | [对白解析](../src/EraScript/Parsing/ErkKojoParser.Dialogue.cs)、[编辑器](../src/EraScript.Lsp/Services/Kojo/KojoSymbols.cs)与[预览](../src/EraScript/Visual/ErkVisualCodec.StageAndGraph.cs) | 共享角色前缀和缩进规则，每句按原始行生成调用。见 [KojoSpeakerTests](../tests/EraScript.Tests/KojoSpeakerTests.cs) |
| 台词呈现 | [行末参数](../src/EraScript/Parsing/ErkKojoParser.DialogueOptions.cs)、[节奏描述](../src/EraScript/Kojo/Stage/EraDialogueCues.cs)、[播放计划](../src/EraScript/Kojo/Playback/) | 编译时分离字面量参数和正文。运行时每句只产生一次回调。宿主按需逐段播放。见[契约测试](../tests/EraScript.Tests/KojoDialoguePlaybackTests.cs) |
| 剧本收尾 | [段落解析](../src/EraScript/Parsing/ErkKojoParser.cs)、[指令解析](../src/EraScript/Parsing/ErkKojoParser.Directives.cs) | 仅在段落边界补默认返回，保留显式结果与跳转。见 [KojoSectionTests](../tests/EraScript.Tests/KojoSectionTests.cs) |
| 演出指令 | [组件](../src/EraScript/Kojo/Stage/)、[命令描述](../src/EraScript/Kojo/EraKojoDescriptors.cs)、[舞台预览](../src/EraScript/Visual/ErkVisualCodec.StageActions.cs) | 组件声明参数写法与预览效果，生成器提供绑定，宿主选择安装。见 [KojoStageTests](../tests/EraScript.Tests/KojoStageTests.cs) |
| 口上指令与嵌入表达式 | [KojoSymbols](../src/EraScript.Lsp/Services/Kojo/KojoSymbols.cs)、[KojoCompletions](../src/EraScript.Lsp/Services/Kojo/KojoCompletions.cs) | 名称、特性参数、动作别名与片段取自当前目录。表达式交给脚本模块 |
| 脚本类型和成员 | [ScriptTypeResolver](../src/EraScript.Lsp/Services/Scripting/ScriptTypeResolver.cs)、[ScriptMembers](../src/EraScript.Lsp/Services/Scripting/ScriptMembers.cs)、[ScriptSymbols](../src/EraScript.Lsp/Services/Scripting/ScriptSymbols.cs) | `using`、补全和成员查询共享类型。数组与 `Result` 的类型规则由编译器和 LSP 共用的 [BuiltInMembers](../src/EraScript/Semantics/BuiltInMembers.cs) 提供 |
| 参数位置和展示 | [CallContext](../src/EraScript.Lsp/Services/CallContext.cs)、[CallSignature](../src/EraScript.Lsp/Services/CallSignature.cs) | 输入未闭合字符串时保留参数位置。嵌套调用、可变参数和乱序具名参数分别测试 |
| C# 文本兼容推断 | [CSharpHostIndex](../src/EraScript.Lsp/Services/Compatibility/CSharpHostIndex.cs) | 每份源码读一次，收齐类型后再解析实例。显式注册优先 |

[描述符用例](../tests/EraScript.Tests/LspDescriptorTests.cs)用同一组配方与决斗声明验证诊断、补全、悬停、签名、未保存的文档、关闭、跳转和重命名。[协议用例](../tests/EraScript.Tests/LspServerTests.cs)检查客户端能读到参数文档。变更内置高亮元数据后按[三端生成步骤](LSP_AND_DEBUGGER.md)检查产物。

剧本导航使用解析器记录的原始列。[段落绑定](../src/EraScript.Lsp/Services/Kojo/KojoSectionSymbols.cs)按声明路径选择跨文件引用，[片段库查找](../src/EraScript.Lsp/Services/EraLspWorkspace.Fragments.cs)先经过工作区 VFS，再读取未保存内容。[快速修复](../src/EraScript.Lsp/Services/Kojo/KojoQuickFixes.cs)只构造文本编辑，应用权交给客户端。

[资源补全](../src/EraScript.Lsp/Services/Kojo/KojoStageCompletions.cs)从生成的命令描述符读取 `StageEffect`，不用维护第二份命令名表。[清单查找](../src/EraScript.Lsp/Services/EraLspWorkspace.Resources.cs)限制在最近的项目根内。改动后验证[剧本编辑用例](../tests/EraScript.Tests/LspStoryEditingTests.cs)，包括同名库、项目边界、角色类型优先级与清单失效。

### 4. 运行时与后端

两套入口保留原生对象、宿主绑定和公开异常类型。以下模块位于核心程序集，`EraScript.Runtime` 通过内部可见性复用它们。每个实例单独持有偏好、缓存和执行状态。

| 修改目标 | 负责模块 | 验收行为 |
| --- | --- | --- |
| 注册顺序与触发资格 | [HookDispatcher](../src/EraScript/Runtime/HookDispatcher.cs) | 优先级降序，同级按注册顺序。每轮复制候选列表，每次调用前重查开关。已取消的调用不消耗 `ONCE` |
| 模块路径与导出 | [RuntimeModules](../src/EraScript/Runtime/RuntimeModules.cs) | 导入成功才缓存，包含文件每次执行。包内按导入方目录找到同名脚本。失效时只移除目标导出和仍指向它的别名 |
| 错误与控制流 | [RuntimeExecution](../src/EraScript/Runtime/RuntimeExecution.cs) | 入口选择原生调用与异常类型。嵌套导入共用外层步数和时间配额。控制流跳转与沙箱异常保持可辨识 |
| 文件与行号 | [RuntimeSources](../src/EraScript/Runtime/RuntimeSources.cs) | 执行结束或抛错时恢复调用方。先按文件名映射，缺少文件名时才回退到当前源码 |

运行 `dotnet test tests/EraScript.Tests/EraScript.Tests.csproj --filter FullyQualifiedName~RuntimeContractTests` 验证脚本挂起、恢复、按标签取消、重复加载、宿主异常、空值、零基数组及沙箱。异步宿主回调只在声明 `SupportsAsyncHostCalls` 的后端上验证，所有后端都检查调度器的取消与释放。跨版本存档、书签、ERAB v1–v4 离线包与 `[EraSerializable]` 字段演进见[兼容边界测试](../tests/EraScript.Tests/SaveCompatibilityTests.cs)；连续热重载故障恢复、大规模并发查询与全后端一致压测见[稳定性测试](../tests/EraScript.Tests/StabilityAndStressTests.cs)。

#### 对白的编译与播放边界

参考 [Naninovel 的剧本编写指南](https://naninovel.com/guide/scenario-scripting)和[语音关联方式](https://naninovel.com/guide/voicing)。本地包 1.21 的 `GenericLineCompiler` 处理发言人和行内指令，`CommandCompiler` 解析参数，`ScriptTextIdentifier` 负责文本标识，`PrintText` 处理呈现和语音。EraScript 将这些职责分给现有前端、生成的描述符、翻译提取器和独立的播放组件。

[多人发言](https://naninovel.com/guide/scenario-scripting)、[选项](https://naninovel.com/guide/choices)和[回看](https://naninovel.com/guide/text-printers)分别落在三个模块。解析器把合说保留为一次发言，`AS` 和 `LOG` 由[生成目录](../src/EraScript/Kojo/Stage/EraDialogueCues.cs)声明。[Lua 发射器](../src/EraScript/CodeGen/LuaEmitter.Kojo.cs)绑定后置段落，在调用宿主之前确定可选 ID。[回看列表](../src/EraScript/Kojo/Playback/EraDialogueBacklog.cs)由会话持有，接收宿主已展示的文字。改动时跑[四后端场景测试](../tests/EraScript.Tests/KojoScenarioTests.cs)。

参考 Naninovel 的[状态分层](https://naninovel.com/guide/state-management)和[自动播放及跳过设置](https://naninovel.com/guide/configuration)。[游标](../src/EraScript/Kojo/Playback/EraDialogueCursor.cs)只处理一条播放计划，存储位置与玩家档案属于宿主。[路线预览](../src/EraScript/Visual/ErkRoutePreview.cs)复用语法解析和常量求值器，遇到宿主行为即停止。编译和预览用同一选项头拆分规则，避免带引号的文案被当作 ID。

[段落参数](../src/EraScript/Parsing/ErkKojoParser.Sections.cs)负责匹配形参和实参，[发言解析](../src/EraScript/Parsing/ErkKojoParser.Dialogue.cs)还原角色 ID。[随机池](../src/EraScript/Parsing/ErkKojoParser.Random.cs)只在编译时生成一次条件和权重求值，[可视化层](../src/EraScript/Visual/ErkVisualCodec.Random.cs)复用分支头解析，用独立的随机源试走路线。[语言回退](../src/EraScript/Kojo/Playback/EraResourceResolver.cs)只定义查询顺序，宿主决定资源范围和播放时机。

[局部变量解析](../src/EraScript/Parsing/ErkKojoParser.Variables.cs)记录声明和可见范围，供[编辑器](../src/EraScript.Lsp/Services/Kojo/KojoLocalSymbols.cs)定位。只检查显式剧本条件的[语义模块](../src/EraScript/Semantics/EraTypeChecker.Kojo.cs)读取已推导类型。[静态试走](../src/EraScript/Visual/ErkRoutePreview.Variables.cs)保留外层赋值，退出时只恢复被遮蔽的绑定。含 `@CONTINUE` 的剧本循环用结构化控制流，避开 MoonSharp 跳转跨越局部变量的问题。

[段内标签](../src/EraScript/Parsing/ErkKojoParser.Labels.cs)把跳转降低为循环与分支，避免每次回跳增加调用栈。原始标签位置保留在 `EraScriptFile.KojoLabels`，供[编辑器查询](../src/EraScript.Lsp/Services/Kojo/KojoLabelSymbols.cs)使用。[行内命令](../src/EraScript/Kojo/Playback/EraInlineAction.cs)只读取已开放的命令名与字面量，宿主负责按时间顺序执行。

[片段链接](../src/EraScript/Semantics/EraTypeChecker.Fragments.cs)优先读取工作台或语言服务提供的签名，直接运行源码时通过宿主解析。绑定后的实参写入本次类型检查结果，避免修改编辑器缓存的语法树。[独立库测试](../tests/EraScript.Tests/KojoFragmentLibraryTests.cs)覆盖工作台、预览、后端和离线包。

[舞台状态](../src/EraScript/Kojo/Playback/EraStageState.cs)只做数据投影，[时间线](../src/EraScript/Kojo/Playback/EraStageTimeline.cs)在整句完成后提交有界历史。并行组由播放步骤等待全部呈现回调，VM 保持顺序执行。业务结算和回退边界由宿主管理。

[演出描述符](../src/EraScript/Kojo/Stage/EraSceneCommands.cs)生成绑定，[动作数据](../src/EraScript/Kojo/Playback/EraStageCue.cs)统一校验名称、预设与秒数。[台词规划器](../src/EraScript/Kojo/Playback/EraDialoguePlanner.cs)只读标量，VM 回调与静态路线分别提供字段值。[离线报告](../src/EraScript.Cli/PreviewTimeline.cs)只负责 HTML 输出。[书签](../src/EraScript/Kojo/Playback/EraStageBookmark.cs)使用源生成的 JSON 上下文，恢复时不执行剧本。

[资源扫描器](../src/EraScript/Visual/ErkStageResources.cs)遍历全部演出分支，使用描述符的 `StageEffect` 区分资源类型。[清单解析](../src/EraScript/Visual/ErkResourceManifest.cs)供 CLI 与 LSP 共用。CLI 核对语言回退，编辑器按光标所在的参数位置列出可用键。镜头和走位只保留目标值，插值与屏幕布局由下游决定。

[分支统计](../src/EraScript/Visual/ErkBranchTrace.cs)读取试走器已有的判断和抽取结果，按源码块累计次数。条件、选项和随机池仍由各自的试走逻辑求值。[分支报告](../src/EraScript.Cli/PreviewBranches.cs)负责离线布局、筛选和 HTML 转义。

参考 [Naninovel 的 Managed Text](https://naninovel.com/guide/managed-text)。本地包的 `ManagedTextUtils` 区分单行和多行记录，`TextManager` 与 `TextManagerExtensions` 负责按文档和键查值。ERK 的作用域是单个文件。`{#key}` 在编译时绑定，运行时不需要全局文案服务，引用也不会引入新的 Lua 能力。

- 以一行作为一次发言。编译后仍然是一条调用。播放时根据译文分段，可以调整停顿位置而不改变历史条数。
- 显式 `ID` 对应文件内稳定的台词键。语音资源查找由宿主决定，跨文件需带上场景或文件名。
- `[-]` 参照 [Naninovel 的输入等待指令](https://naninovel.com/api/)，正文末尾的 `[>]` 省略默认确认。两者同时出现时保留显式确认。旧稿按[节奏标签迁移说明](ERASCRIPT_SPEC.md#台词-id配音与句内节奏)更新。
- [播放计划](../src/EraScript/Kojo/Playback/EraDialoguePlan.cs)描述文字、语音、等待、宿主标签和单个或并行的演出动作。它不会解释任意脚本，也不依赖引擎。同步 VM 可以先生成计划，稍后在游戏循环播放。


### 5. 解析、语义与生成器内部

| 修改目标 | 主要入口 | 需要保持的行为 |
| --- | --- | --- |
| 解析表达式 | [组合顺序](../src/EraScript/Parsing/EraParser.cs)、[基本表达式](../src/EraScript/Parsing/EraParser.Expressions.cs)、[后缀](../src/EraScript/Parsing/EraParser.Postfix.cs)、[优先级](../src/EraScript/Parsing/EraParser.Operators.cs) | 先构造主表达式，再应用后缀和运算符。模式与普通表达式共享标量字面量。泛型调用与小于号的区分留在后缀解析 |
| 声明和恢复 | [函数签名](../src/EraScript/Parsing/EraParser.Declarations.cs)、[类型声明](../src/EraScript/Parsing/EraParser.TypeDeclarations.cs)、[恢复](../src/EraScript/Parsing/EraParser.Recovery.cs)、[片段](../src/EraScript/Parsing/EraParser.Snippets.cs) | 函数体出错时用原始签名和恢复后的正文调用 `FunctionSignature.Bind`。保留函数范围、属性、标签和后续声明。剧本片段保留诊断行列 |
| 名称与调用 | [词法作用域](../src/EraScript/Semantics/EraTypeChecker.Scope.cs)、[类型引用](../src/EraScript/Semantics/EraTypeChecker.Types.cs)、[调用分发](../src/EraScript/Semantics/EraTypeChecker.Calls.cs)、[实参约束](../src/EraScript/Semantics/EraTypeChecker.Arguments.cs) | 全局查找记录工作台依赖。每层成员调用只检查一次接收对象。先推导普通实参，再向回调传递参数类型。选项检查复用已推导的类型 |
| 控制流与返回值 | [分支与窄化](../src/EraScript/Semantics/EraTypeChecker.ControlFlow.cs)、[返回类型](../src/EraScript/Semantics/EraTypeChecker.Returns.cs)、[模式覆盖](../src/EraScript/Semantics/EraTypeChecker.Patterns.cs) | 分支和循环共享返回上下文。函数、回调和块表达式独立收集返回类型，禁止从嵌套函数用 `#through` 穿透外层 `switch` |
| 配置生成 | [特性读取](../src/EraScript.Generators/Config/EraConfigGenerator.Extraction.cs)、[类型分类](../src/EraScript.Generators/Config/EraConfigGenerator.FieldTypes.cs)、[规则](../src/EraScript.Generators/Config/EraConfigGenerator.Rules.cs)、[描述符](../src/EraScript.Generators/Config/EraConfigGenerator.Descriptors.cs)、[赋值](../src/EraScript.Generators/Config/EraConfigGenerator.Hydration.cs) | 类型分类驱动约束校验和读取器选择。新增模型字段时核对相等性和增量失效 |
| 剧本生成 | [钩子读取](../src/EraScript.Generators/Kojo/EraKojoGenerator.Hooks.cs)、[指令读取](../src/EraScript.Generators/Kojo/EraKojoGenerator.Libraries.cs)、[钩子输出](../src/EraScript.Generators/Kojo/EraKojoGenerator.HookEmission.cs)、[库输出](../src/EraScript.Generators/Kojo/EraKojoGenerator.LibraryEmission.cs) | [特性与命名规则](../src/EraScript.Generators/Common/GeneratorSymbols.Attributes.cs)供描述符、源码诊断和注册表共用。空白名称按默认顺序回退 |

[解析契约](../tests/EraScript.Tests/ParserContractTests.cs)检查结合顺序和恢复后的源码位置。[语义作用域](../tests/EraScript.Tests/SemanticScopeTests.cs)检查闭包隔离、回调提示和诊断次数。[生成器驱动测试](../tests/EraScript.Tests/GeneratorDriverTests.cs)检查源码定位和无关编辑的缓存命中。[下游契约](../tests/EraScript.Tests/GeneratedContractsTests.cs)检查生成代码的实际安装和执行。六个 Lua 目标继续共用现有 AST，待多目标发射持续重复同一段转换时再评估专门的中间表示。

## 每次合入的约束

1. 先为旧入口写可观察行为测试。确认属于缺陷的差异单独记录旧结果和修复后预期。
2. 每次替换一条完整调用路径。新核心不得直接操作项目队列、磁盘输出、编辑器协议或游戏对象。保留外部构造函数和调用签名。
3. 运行 `dotnet build EraScript.sln -c Release`、`dotnet test tests/EraScript.Tests/EraScript.Tests.csproj`、`dotnet run --project src/EraScript.Cli -- check example/content/data` 和示例。涉及下游契约时按上表验证。诊断与包布局变更另做消费测试。
4. 单独提交可回退的改动。若下游只能靠更改业务代码才能通过，先查明破坏的契约，再决定是否需要独立的迁移版本。
