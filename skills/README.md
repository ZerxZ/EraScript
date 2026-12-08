# EraScript AI Agent Skills 合集（`skills/`）

本目录集中存放 **EraScript（`.ers` / `.erc` / `.erk`）** 的全套标准化 **AI Agent Skills**，方便其他 AI 编程助手（**Claude Code、OpenAI Codex、Cursor、Windsurf、Cline、GitHub Copilot、Google Antigravity** 等）以及下游游戏项目直接复制或安装使用。

> 本目录与仓库内部的 `.agents/skills/` 保持 1:1 同步，遵循开放 `SKILL.md`（YAML Frontmatter + 按需加载 `references/`）规范。

---

## 包含的 Skills 一览

| Skill 目录 | 适用场景 | 核心内容 |
| :--- | :--- | :--- |
| **[`erascript/`](erascript/SKILL.md)** | 编写 `.ers` / `.erc` / `.erk` 脚本与 C# (.NET 10) 宿主集成 | `.ers` 渐进式类型推导与 Jai 特性（零自定义泛型体操 `ERA223`）、`Result<T, E>` 与 `Map<K, V>`、纯 Xmake 风格 `.erc`、统一 `@` 大写指令 `.erk`、Roslyn 零反射源生成器（`[EraModule]`/`[EraGlobal]`/`[EraHostType]`/`[EraSerializable]`/`[EraConfig]`/`[EraKojoHook]`/`[EraKojoLibrary]`）、6 大 `LuaTarget`、4 大零内置库 Lua VM 后端（`LuaCSharp` / `NuLua` / `NLua` / `MoonSharp`）、5 格式本地化与 `ERA001`–`ERA401` 全量诊断速查 |
| **[`xmake-dsl-design/`](xmake-dsl-design/SKILL.md)** | 编写 `build.ers` 构建脚本、`.erc` 静态配置与 `mod.erc` 清单 | 描述域与脚本域分离、隐式作用域栈、`set_*` / `add_*` / `remove_*` 正交动词代数、`[EraConfig]` 单点真源表驱动去糖、`option`/`rule`/`generator`/`target` 组合、目录级 `_defaults.erc` 自动继承、`defaults("kind")`、`no_auto_defaults()`、`extends("base_key")`（注：旧式花括号 `.erc` 语法已废除） |
| **[`era-game-architecture/`](era-game-architecture/SKILL.md)** | 设计现代 Era / SLG / 角色养成游戏数据与系统架构 | 反绿皮（Anti-Ork-Tech）设计铁律（彻底告别平行数字 CSV 表、`RESULT` 全局寄存器、`TRYCALLFORM`、`GOTO`）、精简对象优先 6 块 `.erc`（`game`/`chara`/`talent`/`item`/`location`/`flag`）、三形态 `talent`（`bool`/`graded`/`enum` + `ERA222` 编译期校验）与日程/钩子分层 |
| **[`erascript-modding-and-tooling/`](erascript-modding-and-tooling/SKILL.md)** | 开发社区 Mod 系统、CLI/LSP/DAP 工具链、预编译打包与 Lua 混用 | `mod.erc` / `mod.json` 双清单、`@base/...` 与 `@<mod>/...` 四层 VFS/VM 沙箱（`ERA226` / `ERA230`–`ERA235`）、`extends(...)` 无侵入角色扩展、`EraHotReloadManager` 增量热重载、`ers` CLI、`EraScript.Lsp`、`EraDebugger` DAP 断点调试、`EraBundle` 零 IO 预编译包与 `.luarc.json`/Lua 双向互操作 |
| **[`erascript-dev/`](erascript-dev/SKILL.md)** | 参与 `EraScript` 编译器、源生成器、LSP 或 VM 后端上游研发 | 编译器 SRP 模块化流水线、`[EraConfig]` / `[EraKojo*]` 表驱动去糖与 LSP 单点真源、`__era_*` 运行时原语与 `EraGrammarSpec` 三端语法生成、Roslyn `netstandard2.0` 增量缓存铁律与跨 4 大 VM 后端测试矩阵 |

---

## 如何给其他 AI 编程助手安装使用

### 1. 下游游戏项目内置（推荐：团队所有 AI 自动生效）

根据团队使用的 AI 工具，将需要的 Skill 文件夹（通常复制前 4 个业务/脚本 Skill：`erascript`、`xmake-dsl-design`、`era-game-architecture`、`erascript-modding-and-tooling`）放入你的游戏项目根目录对应位置：

- **Codex / Google Antigravity / Cursor / Windsurf / 通用 `.agents` 规范**：
  ```powershell
  Copy-Item -Recurse skills\erascript,skills\xmake-dsl-design,skills\era-game-architecture,skills\erascript-modding-and-tooling <你的项目>\.agents\skills\
  ```
- **Claude Code（`.claude/skills/`）**：
  ```powershell
  New-Item -ItemType Directory -Force <你的项目>\.claude\skills
  Copy-Item -Recurse skills\erascript,skills\xmake-dsl-design,skills\era-game-architecture,skills\erascript-modding-and-tooling <你的项目>\.claude\skills\
  ```

### 2. 全局用户级安装（所有本地仓库通用）

- **全局 `.agents/skills`**：复制到 `~/.agents/skills/`（Windows 为 `%USERPROFILE%\.agents\skills\`）
- **全局 Claude Code**：复制到 `~/.claude/skills/`（Windows 为 `%USERPROFILE%\.claude\skills\`）
- **使用 `skills` CLI 一键安装**：
  ```bash
  npx skills add <EraScript仓库路径或Git地址>/skills
  ```
