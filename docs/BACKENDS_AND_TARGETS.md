# 多 Lua 标准目标与可插拔运行时后端指南

本文档说明如何配置 `EraScript` 的目标 Lua 方言（`LuaTarget`）以及如何在不同 Lua 虚拟机后端之间自由切换或编写自定义后端。

---

## 1. 支持的 Lua 标准目标（`LuaTarget`）

通过 `EraEmitOptions.ForTarget(LuaTarget.xxx)`、`EraWorkspaceOptions.TargetLua` 或 `build.ers` 中的 `set_target_lua(LuaTarget.Lua54)` 切换编译输出目标：

| 枚举值 | 字符串别名 | `const` 发射 | `continue` 发射 | 其他方言特性 |
| :--- | :--- | :--- | :--- | :--- |
| `LuaTarget.Lua51` | `"lua51"` / `"5.1"` | `local x = ...` | `repeat ... until true` + `_brk` 标志 | 严格 Lua 5.1 语法，无 `goto` |
| `LuaTarget.LuaJIT` | `"luajit"` / `"jit"` | `local x = ...` | `goto __era_cont_N` | LuaJIT 2.1 兼容 |
| `LuaTarget.Lua52` | `"lua52"` / `"5.2"` | `local x = ...` | `goto __era_cont_N` | 默认通用标准 |
| `LuaTarget.Lua53` | `"lua53"` / `"5.3"` | `local x = ...` | `goto __era_cont_N` | Lua 5.3 兼容 |
| `LuaTarget.Lua54` | `"lua54"` / `"5.4"` | `local x <const> = ...` | `goto __era_cont_N` | 原生 Lua 5.4 `<const>` 属性优化 |
| `LuaTarget.Luau` | `"luau"` / `"roblox"` | `local x = ...` | 原生 `continue` | 原生 `+=`/`-=`/`*=`/`/=` 与 `(if c then a else b)` |

上表别名供 `LuaTargetExtensions.TryParse` 使用。CLI 的 `--target` 建议写 `lua51`、`luajit`、`lua52`、`lua53`、`lua54` 或 `luau`。`EraWorkspaceOptions` 和 `EraRuntime` 默认以 Lua 5.2 为目标，`ers pack` 与无构建脚本的 `ers build` 默认为 Lua 5.4。运行预编译单元前应使发射目标和 VM 匹配。

### 代码示例

```csharp
var compiler = new EraCompiler();
var lua54 = compiler.Compile(source, "combat.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua54));
var luau  = compiler.Compile(source, "combat.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Luau));
```

---

## 2. 官方内置的 4 套 Lua 运行时后端

四个后端均按裸机契约提供编译器所需原语。`UseCoreStd()` 由 C# 提供 `Math`、`Str`、`Rng`。`EraSandboxLimits` 按编译器插入的检查点计数，具体适用范围见 [Mod 与执行配额](MODDING_AND_SECURITY.md)。

### 2.1 `LuaCSharpBackend`（推荐默认，`EraScript.Runtime`）
- **底层**：`LuaCSharp 0.5.8`（纯 C# Lua 5.2，零原生 DLL，支持 AOT/IL2CPP）。
- **核心优势**：原生支持在 C# 宿主函数中 `await Task.Delay` / 等待 UI 选项 / 等待战斗结果，而 `.ers` / `.erk` 剧本无需写任何 `await`。
- **用法**：
  - 高级封装（含 Roslyn 源生成 `CoreStd` 与 `Workspace` 元编程）：`new EraRuntime().UseCoreStd().UseWorkspace()`
  - 统一引擎接口：`new EraEngine(new LuaCSharpBackend(LuaTarget.Lua52)).UseCoreStd()`

### 2.2 `NuLuaBackend`（统一原生异步 Lua 5.4 & Luau，`EraScript.Runtime.NuLua`）

[适配器](../src/EraScript.Runtime.NuLua/NuLuaBackend.cs)按状态类型串行创建原生回调闭包，避免多个 VM 同时初始化 NuLua 0.2.0 的委托缓存。锁只覆盖注册过程。不同 VM 的执行和等待可以独立进行，同一 VM 的调用仍应由宿主排队。验证见[并发注册与垃圾回收用例](../tests/EraScript.Tests/MultiBackendAndLuaTargetTests.cs)。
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
- **整数精度**。NLua 返回的整数在 ±9,007,199,254,740,991 以内沿用 `double`，超出该范围则保留 `long`。读取编号时可用 `Convert.ToInt64`。已经在 Lua 中变为浮点数的值无法恢复丢失的精度。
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

### 共用的执行行为

`EraRuntime` 与 `EraEngine` 都支持 `UseFileSystem`、`UseModuleResolver`、`ExecuteCompiledAsync` 和 `LoadBundleAsync`。执行工作台输出时，编译目标要和 VM 支持的 Lua 方言一致。用 `unit.VirtualPath` 作为文件名，既能让相对导入找到正确目录，也能在热重载时按文件清理钩子。包内的 `./lib.ers` 优先匹配当前目录。普通 `import` 首次成功后缓存，`include` 每次执行。

开启配额后，嵌套导入、包含文件和调用方共享本次执行的步数与时间。新一次顶层执行重新计数。预编译包需要在编译时开启插桩。详见[运行时契约测试](../tests/EraScript.Tests/RuntimeContractTests.cs)和[热重载指南](MODDING_AND_SECURITY.md#卸载与安装)。

## 3. 为不同后端安装同一套绑定

给 `EraEngine` 传入所选后端，调用生成的 `RegisterToCatalog(engine.Compiler.Catalog)`。`[EraModule]`、`[EraGlobal]` 与含实现的 `[EraKojoLibrary]` 用 `InstallToBackend(engine.Backend)`，`[EraHostType]` 实例用 `ToBackendTable(engine.Backend)`。`[EraConfig]` 和 `[EraKojoHook]` 只需要为编译器注册描述符，实际触发钩子时使用规范名。

[口上生成器测试](../tests/EraScript.Tests/ErkKojoTests.cs) 分别验证 LuaCSharp 的 `InstallToLua` 和 NLua 的 `InstallToBackend`。其他后端与目标组合见[多后端测试](../tests/EraScript.Tests/MultiBackendAndLuaTargetTests.cs)和 [NuLua 测试](../tests/EraScript.Tests/NuLuaBackendTests.cs)。NLua 和 NuLua 都需要随发布物保留相应平台的原生依赖，两者的 NuGet 包已通过 `buildTransitive/*.targets` 自动将各自原生库隔离暂存至 `runtimes/<rid>/native/keralua/` 与 `runtimes/<rid>/native/nulua/`，同进程同时通过 `PackageReference` 引用时不会产生 `lua54` 符号冲突。

## 4. 编写自定义后端（如 Laylua / KeraLua 定制层）

只需实现 [IEraLuaBackend.cs](../src/EraScript/Runtime/IEraLuaBackend.cs) 即可自动复用 `EraEngine`、`EraRuntimeBootstrap`（全部 `__era_*` 集合/切片/展开/迭代/`Result` 原语）、纯 C# `CoreStd`、钩子调度、`SourceMap` 行号还原与模块加载，无需重复编写任何语言运行时逻辑。
