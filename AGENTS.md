# EraScript — 独立仓库开发协作规范

本仓库是 **EraScript（`.ers`）** 语言编译器、Roslyn 源生成器与零 Lua 标准库裸机运行时的独立上游库（供 `EgoPro` 等 .NET / Godot 项目单向引用）。

## 核心铁律

1. **零引擎耦合**：严禁引用 `Godot.*`、`UnityEngine.*` 或特定游戏（如 `EgoPro.*`）业务命名空间，保持纯 .NET 10 / `netstandard2.0` 独立可测试。
2. **零 Lua 内置库暴露**：`EraRuntime` 默认使用裸机 `LuaState.Create()`，严禁开启 Lua 原生 `os`/`io`/`debug`/`package`/`string`/`table`/`math` 标准库；所有能力通过 C# Opt-In + `[EraModule]` 源生成器注入。
3. **零反射单点真源**：新增宿主模块或类型绑定优先使用 `EraScript.Generators`（`[EraModule]` / `[EraGlobal]` / `[EraHostType]`），禁止手写重复的 LuaFunction 胶水与类型目录副本。
4. **0 警告 0 错误**：`Directory.Build.props` 全局开启 `<Nullable>enable</Nullable>` 与 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`，所有改动必须通过 `dotnet test tests/EraScript.Tests/EraScript.Tests.csproj`。

## 文档索引

- 完整语言、Jai 特性、工作台与本地化规范：[docs/ERASCRIPT_SPEC.md](docs/ERASCRIPT_SPEC.md)
- C# 与 `.ers` 双向交互指南：[docs/CSHARP_INTEROP.md](docs/CSHARP_INTEROP.md)
- 多 Lua 标准目标与可插拔 VM 后端指南：[docs/BACKENDS_AND_TARGETS.md](docs/BACKENDS_AND_TARGETS.md)
- Roslyn 源生成器、工作台与多格式本地化：[docs/GENERATORS_AND_LOCALIZATION.md](docs/GENERATORS_AND_LOCALIZATION.md)
- 可视化编辑器与舞台预览（`EraScript.Studio`）：[docs/STUDIO_AND_VISUAL_EDITOR.md](docs/STUDIO_AND_VISUAL_EDITOR.md)
- Lua / `.luarc.json` / EmmyLua 双向互操作实战：[docs/COOKBOOK_LUA_INTEROP.md](docs/COOKBOOK_LUA_INTEROP.md)
- 传统 EraBasic 迁移至现代 `.erc`/`.erk`/`.ers` 指南：[docs/MIGRATION_FROM_ERABASIC.md](docs/MIGRATION_FROM_ERABASIC.md)
- 社区 Mod 架构、四层沙箱安全与热重载规范：[docs/MODDING_AND_SECURITY.md](docs/MODDING_AND_SECURITY.md)
- LSP、统一格式化器、源码级 DAP 调试与 `EraBundle` 预编译：[docs/LSP_AND_DEBUGGER.md](docs/LSP_AND_DEBUGGER.md)
- 项目库演进路线图与文档总规划（v0.1 → v1.0）：[docs/ROADMAP.md](docs/ROADMAP.md)

## 仓库 Skills

- `.agents/skills/erascript/SKILL.md`：编写 `.ers` 脚本、Roslyn 宿主绑定、`EraWorkspace`、多后端与本地化集成指南。
- `.agents/skills/erascript-dev/SKILL.md`：维护与扩展 `EraScript` 编译器、类型推导、多 Lua 目标、源生成器与沙箱 VM 后端。
- `.agents/skills/xmake-dsl-design/SKILL.md`：Xmake 风格声明式 DSL 规范（描述域/脚本域分离、隐式作用域栈、`set_`/`add_`/`remove_` 动词代数），指导 `build.ers` 与 `.erc` 设计。
- `.agents/skills/era-game-architecture/SKILL.md`：反绿皮现代 Era 游戏架构、精简 6 块对象优先 `.erc` 与三形态 `talent` 规范。
