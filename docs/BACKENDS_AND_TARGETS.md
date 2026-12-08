# 多 Lua 标准目标与可插拔运行时后端指南

本文档说明如何配置 `EraScript` 的目标 Lua 方言（`LuaTarget`）以及如何在不同 Lua 虚拟机后端之间自由切换或编写自定义后端。

---

## 1. 支持的 Lua 标准目标（`LuaTarget`）

通过 `EraEmitOptions.ForTarget(LuaTarget.xxx)`、`EraWorkspaceOptions.TargetLua` 或 `build.ers` 中的 `Workspace.set_target(ws, ...)` 切换编译输出目标：

| 枚举值 | 字符串别名 | `const` 发射 | `continue` 发射 | 其他方言特性 |
| :--- | :--- | :--- | :--- | :--- |
| `LuaTarget.Lua51` | `"lua51"` / `"5.1"` | `local x = ...` | `repeat ... until true` + `_brk` 标志 | 严格 Lua 5.1 语法，无 `goto` |
| `LuaTarget.LuaJIT` | `"luajit"` / `"jit"` | `local x = ...` | `goto __era_cont_N` | LuaJIT 2.1 兼容 |
| `LuaTarget.Lua52` | `"lua52"` / `"5.2"` | `local x = ...` | `goto __era_cont_N` | 默认通用标准 |
| `LuaTarget.Lua53` | `"lua53"` / `"5.3"` | `local x = ...` | `goto __era_cont_N` | Lua 5.3 兼容 |
| `LuaTarget.Lua54` | `"lua54"` / `"5.4"` | `local x <const> = ...` | `goto __era_cont_N` | 原生 Lua 5.4 `<const>` 属性优化 |
| `LuaTarget.Luau` | `"luau"` / `"roblox"` | `local x = ...` | 原生 `continue` | 原生 `+=`/`-=`/`*=`/`/=` 与 `(if c then a else b)` |

### 代码示例

```csharp
var compiler = new EraCompiler();
var lua54 = compiler.Compile(source, "combat.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua54));
var luau  = compiler.Compile(source, "combat.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Luau));
```

---

## 2. 官方内置的 4 套 Lua 运行时后端

所有后端均遵守 **零 Lua 内置标准库沙箱原则**：默认屏蔽 `os`、`io`、`debug`、`package`、`require`、`dofile`、`loadfile`、`string`、`table`、`math`，仅保留编译器内部安全辅助原语，并统一支持 `EraSandboxLimits`（`MaxSteps` 步数预算与 `ExecutionTimeout` 超时熔断），确保社区 Mod 脚本安全可控且跨平台结果 100% 一致。

### 2.1 `LuaCSharpBackend`（推荐默认，`EraScript.Runtime`）
- **底层**：`LuaCSharp 0.5.8`（纯 C# Lua 5.2，零原生 DLL，支持 AOT/IL2CPP）。
- **核心优势**：原生支持在 C# 宿主函数中 `await Task.Delay` / 等待 UI 选项 / 等待战斗结果，而 `.ers` / `.erk` 剧本无需写任何 `await`。
- **用法**：
  - 高级封装（含 Roslyn 源生成 `CoreStd` 与 `Workspace` 元编程）：`new EraRuntime().UseCoreStd().UseWorkspace()`
  - 统一引擎接口：`new EraEngine(new LuaCSharpBackend(LuaTarget.Lua52)).UseCoreStd()`

### 2.2 `NuLuaBackend`（统一原生异步 Lua 5.4 & Luau，`EraScript.Runtime.NuLua`）
- **底层**：`NuLua 0.2.0`（`nuskey8/NuLua` 统一高性能原生绑定，同一套 `ILuaState` 抽象同时支持原生 C Lua 5.4 与 Roblox Luau）。
- **核心优势**：兼具原生 C / Luau VM 执行速度与 **原生异步挂起（`async ValueTask`）**，一条命令在 `LuaTarget.Lua54` 与 `LuaTarget.Luau` 之间切换。
- **用法**：
  ```csharp
  using EraScript.Runtime.NuLua;

  using var lua54Engine = new EraEngine(NuLuaBackend.CreateLua54()).UseCoreStd();
  using var luauEngine  = new EraEngine(NuLuaBackend.CreateLuau()).UseCoreStd();
  ```

### 2.3 `NLuaBackend`（高性能原生 C Lua 5.4，`EraScript.Runtime.NLua`）
- **底层**：`NLua 1.7.9` + `KeraLua`（原生 C Lua 5.4）。
- **核心优势**：原生执行 `local x <const>`、极高 CPU 密集型计算吞吐量。
- **用法**：
  ```csharp
  using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
  var (compiled, results) = await engine.ExecuteAsync(code, "battle.ers");
  ```

### 2.4 `MoonSharpBackend`（经典纯 C# 裸机，`EraScript.Runtime.MoonSharp`）
- **底层**：`MoonSharp 2.0.0.0`（以 `CoreModules.None` 启动）。
- **核心优势**：兼容现有 Unity / Godot MoonSharp 项目，可在 `LuaTarget.Lua52` 与 `LuaTarget.Lua51` 之间切换。
- **用法**：
  ```csharp
  using var engine = new EraEngine(new MoonSharpBackend(LuaTarget.Lua51)).UseCoreStd();
  ```

---

## 3. 编写自定义后端（如 Laylua / KeraLua 定制层）

只需实现 [IEraLuaBackend.cs](../src/EraScript/Runtime/IEraLuaBackend.cs) 即可自动复用 `EraEngine`、`EraRuntimeBootstrap`（全部 `__era_*` 集合/切片/展开/迭代/`Result` 原语）、纯 C# `CoreStd`、钩子调度、`SourceMap` 行号还原与模块加载，无需重复编写任何语言运行时逻辑。
