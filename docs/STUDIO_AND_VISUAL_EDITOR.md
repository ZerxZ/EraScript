# EraScript Studio — 可视化口上/角色编辑器设计与演进规划

本文档定义 **`EraScript.Studio`**（以及内核模块 `EraScript.Visual`）的架构边界、功能规范、HTTP API 契约与 **S1 → S4 演进路线**。

> **核心理念**：借鉴 **WebGAL / WebGAL Terre** 的「积木块 + 右侧实时舞台预览」、**Konado / VoidNovelEngine** 的「对话树与条件分支可视化流程图」以及 **Godot Dialogue Manager** 的「纯文本单点真源 + 实时校验试玩」，同时严格坚守 `EraScript` 的 **零引擎耦合** 与 **`.erk` / `.erc` 纯文本唯一真源** 铁律。

---

## 1. 架构与设计原则

```mermaid
flowchart LR
    subgraph Disk["磁盘唯一真源（Git 友好）"]
        ERC["data/chara/*.erc<br/>角色 / 素質 / 物品 / 世界"]
        ERK["kojo/<chara>/*.erk<br/>口上 / 演出 / 分支 / 选项"]
        ERS["scripts/*.ers + *.lua<br/>系统逻辑 / 混用模块"]
    end

    subgraph Core["纯 C# 内核（src/EraScript/Visual/ · 零引擎耦合）"]
        ERKCodec["ErkVisualCodec<br/>双向积木块 + FlowGraph + StageSnapshot"]
        ERCCodec["ErcVisualCodec<br/>双向表单模型 + Include/Defaults"]
        Compiler["EraCompiler + TypeChecker<br/>实时诊断 + Lua 5.4 + ParaTranz 统计"]
    end

    subgraph Host["本地轻量宿主（src/EraScript.Studio/）"]
        API["ASP.NET Core 10 Minimal API<br/>http://127.0.0.1:5270"]
    end

    subgraph UI["现代 Web 前端（React 19 + HeroUI v3 + Tailwind v4）"]
        Blocks["WebGAL 风格积木块编辑器"]
        Flow["SVG 交互式分支流程图"]
        Form[".erc 角色/素質可视化表单"]
        Stage["右侧实时舞台预览 + 诊断/Lua 检查器"]
    end

    Disk <--> Core
    Core <--> API
    API <--> UI
```

### 四条架构铁律
1. **纯文本单点真源（Zero Vendor Lock-In）**：Studio 不生成任何专有二进制工程文件或 `.json` 剧情副产物；每一次可视化编辑均通过 `ErkVisualCodec.ToSource` / `ErcVisualCodec.ToSource` 无损回写为规范、可读、可 `git diff` 的 `.erk` 与 **纯 Xmake 风格 `.erc`（`includes(...)` / `defaults(...)` / `chara(...)` + `set_*`/`add_*`/`remove_*`）** 源码。
2. **编译器驱动的语义可视化**：下拉框中的角色列表、立绘表情白名单、素質芯片（`talents` / `add_talents`）、实时错误红线与 Lua 编译结果全部直接来自 `EraCompiler` + `HostTypeCatalog`，与游戏运行期 100% 一致，绝不维护双份元数据。
3. **内核引擎无关、界面可多端嵌入**：`src/EraScript/Visual/` 不依赖 ASP.NET Core、Godot 或任何 UI 框架；React + HeroUI v3 前端与 HTTP/JSON 协议解耦，未来可直接嵌入 **VS Code Webview**、**Godot 4 编辑器面板** 或打包为本地桌面壳。
4. **桌面与移动端一致的语义设计体系**：前端基于 **HeroUI v3（`@heroui/react` + `@heroui/styles`）+ Tailwind CSS v4** 语义化 Token 构建，原生支持明暗主题切换与桌面三栏 / 移动端流式自适应布局。

---

## 2. 开源生态调研与能力吸收对照

| 参考开源项目 | 核心参考点 | EraScript Studio 吸收与差异化设计 |
| :--- | :--- | :--- |
| **WebGAL / WebGAL Terre** | 左侧文件树 + 中间语句卡片积木块 + 右侧实时游戏舞台预览，积木块与脚本文本双向切换 | 复刻三栏创作心流，新增 **编译期静态诊断**（表情/素質/标签实时校验）与 **Lua 5.4 输出直览** |
| **Konado** | 面向 Godot 的视觉小说对话流与资源/人物状态可视化管理 | 吸收分支流程图与立绘/背景/BGM 状态帧推演，但不绑死 Godot 引擎，独立跑在纯 .NET 10 |
| **VoidNovelEngine** | 节点式演出编排与场景/镜头参数直观编辑 | 吸收 `DO` 动作预设（`trans` 转场、`bgm` 切歌、好感变更）与时间线动作轨检视 |
| **Godot Dialogue Manager** | 极简纯文本对话语法、实时语法校验、一键从当前行测试运行 | 保持 `.erk` 纯文本第一公民定位，并规划在 S3 接入真 `EraRuntime` 交互试玩 |
| **YukimiScript** | 面向叙事脚本的轻量扩展与变量表达式嵌入体验 | 结合 `.ers` 静态类型与 `IF` / `CHOICE [WHEN/LOCK/REASON]` 表达式可视化编辑 |

---

## 3. 当前已交付能力（S1–S3 + `ers studio` CLI ✅）

### 3.1 核心代码与测试
- **纯 C# 双向编解码与舞台推演**：
  - `src/EraScript/Visual/VisualModels.cs`：`ErkVisualDocument`、`ErkVisualSection`、`ErkVisualBlock`、`VisualFlowGraph`、`ErkStageSnapshot`、`ErcVisualDocument`、`StudioProjectMetadata`。
  - `src/EraScript/Visual/ErkVisualCodec.cs`：`FromSource`、`ToSource`、`BuildFlowGraph`、`BuildStageSnapshot`。
  - `src/EraScript/Visual/ErcVisualCodec.cs`：`FromSource`、`ToSource`（输出纯 Xmake 风格 `.erc` DSL，支持 `includes(...)`、`no_auto_defaults()`、`defaults(...)`、`extends(...)` 与 `set_*`/`add_*`/`remove_*` 无损往返）。
  - `tests/EraScript.Tests/VisualStudioCodecTests.cs` & `RoadmapV04ToV10Tests.cs`：`.erk`/`.erc` 往返无损、流程图拓扑、舞台帧推演、真运行时在线试玩与覆盖率分析单元测试。
- **后端宿主（`src/EraScript.Studio/` & `ers studio`）**：
  - `StudioProjectService.cs`、`StudioWorkbenchService.cs` & `Program.cs`：启动即扫描指定内容目录（默认 `example/content`），按 `kojo/`、`data/`、`scripts/` 分组，自动加载 `data/**/*.erc` 构建 `HostTypeCatalog` 与角色/素質目录，支持 `ers studio` CLI 一键唤起。
- **前端工作台（`src/EraScript.Studio/client/`）**：
  - React 19 + TypeScript + Vite 6 + Tailwind CSS v4 + HeroUI v3（构建产物直出 `src/EraScript.Studio/wwwroot/`）。
  - 4 个核心视图组件：`ErkBlockEditor.tsx`、`ErkFlowGraph.tsx`、`ErcFormEditor.tsx`、`StagePreviewPane.tsx`。

### 3.2 REST API 契约（v1）

| 方法与路径 | 说明 |
| :--- | :--- |
| `GET /api/project` | 扫描项目文件树（`kojo`/`data`/`scripts`）及全量 `.erc` 角色/素質/地点/物品/表情元数据 |
| `GET /api/file?path=...&blockId=...` | 读取指定文件并返回源码、结构化 Visual IR、流程图、指定帧舞台快照、编译诊断与 Lua 产物 |
| `POST /api/erk/parse` | 解析源码文本并返回最新 `.erk` Visual IR、流程图、舞台帧与诊断 |
| `POST /api/erk/serialize` | 将前端修改后的 `ErkVisualDocument` 序列化为规范 `.erk` 源码并重算诊断与舞台帧 |
| `POST /api/erc/parse` | 解析 `.erc` 源码并返回表单模型与诊断 |
| `POST /api/erc/serialize` | 将前端修改后的 `ErcVisualDocument` 序列化为规范 `.erc` 源码并重算诊断 |
| `POST /api/file/save` | 校验路径防穿越后落盘，自动刷新角色/素質元数据目录 |
| `POST /api/file/create` | 按标准模板新建 `.erk` 口上或 `data/chara/*.erc` 角色文件 |
| `GET /api/assets` | 扫描 `assets/`（`bg`/`chara`/`bgm`/`se`）静态素材与 `studio.manifest.json` 宿主扩展定义 |
| `POST /api/playtest/run` | 在受控 `EraRuntime` + `EraSandboxLimits` 沙箱中真实试玩口上并返回台词、选项与变量 Diff |
| `GET /api/i18n/load` | 提取全项目 AST 词条并合并现有翻译包，实时返回 `ERA302`/`ERA303` 校验结果 |
| `POST /api/i18n/save` | 保存多格式翻译文件（ParaTranz JSON / PO / CSV / TSV / Godot CSV）并返回校验结果 |
| `GET /api/analytics/coverage` | 构建全项目角色 × 口上钩子（`TALK`/`EVENT`/`COMMAND`）覆盖率矩阵 |
| `GET /api/analytics/references` | 全局反查指定素質/标志/地点/角色符号在 `.erc`/`.ers`/`.erk` 中的全部引用位置 |

### 3.3 本地启动与开发命令

```powershell
# 启动 Studio（指向示例内容目录）
dotnet run --project src/EraScript.Studio/EraScript.Studio.csproj -- example/content

# 指定自定义内容目录与端口
dotnet run --project src/EraScript.Studio/EraScript.Studio.csproj -- D:/MyGame/content --url=http://127.0.0.1:5280

# 前端 HMR 热重载开发（自动代理 /api 到 127.0.0.1:5270）
Set-Location src/EraScript.Studio/client
pnpm dev
```

---

## 4. EraScript Studio 专项演进路线（S1 → S4）

```mermaid
flowchart LR
    S1["S1 ✅ (v0.2)<br/>三栏工作台 MVP<br/>积木块 / 流程图 / .erc 表单<br/>静态帧预览"] --> S2["S2 ✅ (v0.3)<br/>素材直读 + studio.manifest.json<br/>Undo/Redo + CodeMirror 6<br/>实时变量沙箱滑块"]
    S2 --> S3["S3 ✅ (v0.4)<br/>真 EraRuntime 交互试玩<br/>ParaTranz/PO 翻译台<br/>口上覆盖率与全局引用反查"]
    S3 --> S4["S4 ✅/演进 (v0.5 / v1.0)<br/>ers studio 一键启动<br/>VS Code / Godot 面板嵌入<br/>自定义宿主演出插件"]
```

### S2：高频创作生产力与真实素材渲染（对接 `v0.3`）
1. **静态素材目录挂载（Zero-Engine Asset Preview）**：
   - 支持在项目根目录配置 `studio.assets.json`（或约定 `assets/bg/`、`assets/chara/<key>/<expr>.png`、`assets/bgm/`、`assets/se/`）；
   - 右侧 WebGAL 舞台直接渲染真实背景图、角色多表情立绘（支持位置左/中/右、淡入淡出过渡与镜头缩放），并支持 BGM / SE 网页端试听。
2. **编辑器交互体验跃升**：
   - **撤销 / 重做（Undo / Redo）栈**（`Ctrl+Z` / `Ctrl+Shift+Z`）与未保存离开提醒；
   - 积木块 **拖拽排序与跨分支拖入**（基于 `@dnd-kit` 或 Pointer Events）；
   - **WebSocket 文件变更监听**：外部 IDE（VS Code / Rider）修改磁盘上的 `.erk`/`.erc` 时，Studio 自动热刷新；
   - 源码模式升级为 **CodeMirror 6**（带 `.erk`/`.erc`/`.ers` 语法高亮、行号定位与错误波浪线，点击诊断自动跳转对应行）。
3. **动态条件沙箱面板（Live State Simulator）**：
   - 在右侧舞台下方新增「模拟状态」抽屉：可实时调节 `aria.favor` 滑块、勾选/取消 `talents`（如 `lover`、`barista_ace`）与 `world` 标志；
   - 流程图上即时高亮「当前模拟状态下实际命中的 `IF`/`ELSEIF`/`ELSE` 路径」，`CHOICE` 的 `WHEN` 显示与 `LOCK` 锁定状态同步响应。

### S3：真运行时交互试玩与多语言翻译台（对接 `v0.4`）
1. **内嵌真 `EraRuntime` 交互试玩（Playtest Mode）**：
   - 不再局限于静态单帧预览，而是直接通过后端 `EraRuntime` + `EraSandboxLimits` 执行编译后的口上与 `scripts/*.ers` 逻辑函数；
   - 点击舞台上的 `CHOICE` 选项会真实执行 `DO` 动作（改变好感/金币/状态），并在侧边实时展示运行期变量 Diff 轨迹。
2. **可视化本地化翻译工作台（i18n Studio）**：
   - 内置双语表格视图，直接读写 ParaTranz JSON / `.po` / `.csv` / Godot `.csv`；
   - 自动按 `kojo.<chara>.*` 分组展示上下文，实时高亮 `ERA302`（缺失 `{placeholder}`）与 `ERA303`（丢失 `[tag]`）错误，支持一键在译文状态下切换舞台预览语言。
3. **项目级分析视图**：
   - 角色-口上覆盖矩阵（每个角色在各 `TALK`/`EVENT`/`TRAINING` 钩子下的已有口上数量与缺失提示）；
   - 全局素質/标志引用反查（点击 `lover` 立即列出引用它的全部 `.erk`/`.ers` 文件与行号）。

### S4：多宿主嵌入与一体化 CLI 分发（对接 `v0.5` → `v1.0`）
1. **整合进 `EraScript.Cli`**：提供 `ers studio [dir] [--port 5270] [--open]` 命令，零配置一键唤起本地可视化工作台。
2. **IDE 与游戏引擎嵌入**：
   - **VS Code Custom Editor**：在 VS Code 中打开 `.erk`/`.erc` 可一键切换「可视化积木 / 流程图 / 源码」分栏；
   - **Godot 4 编辑器桥接方案**（位于独立示例/下游仓库，不污染主库）：通过本地 HTTP/WebSocket 与 Godot 场景预览联动，实现真引擎立绘与音效同步。
3. **宿主演出协议扩展**：允许下游游戏通过 `studio.manifest.json` 声明自己的自定义 `DO` 动作积木模板与自定义 `.erc` 字段控件（颜色选择器、曲线、音频路径等），保持核心仓库 100% 零业务耦合。
