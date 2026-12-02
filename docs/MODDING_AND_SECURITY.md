# 社区 Mod 架构、沙箱安全边界与增量热重载指南

EraScript 从底层设计开始即面向**允许加载不受信任第三方社区 Mod 脚本**的游戏宿主，提供四层纵深防御。

---

## 1. 四层纵深沙箱防御

1. **零 Lua 标准库裸机 VM**：
   - `EraRuntime`（`LuaCSharp`）与 `EraEngine`（`NuLua` / `NLua` / `MoonSharp`）默认彻底剥离 `os`、`io`、`debug`、`package`、`require`、`dofile`、`loadfile`、`string`、`table`、`math`，并封堵字符串实例元表逃逸。
   - 脚本仅能调用宿主通过 `[EraModule]` / `[EraGlobal]` 显式注入的受控 C# API 及确定性 `CoreStd`（`Math` / Rune 安全 `Str` / 可设种子 `Rng`）。
2. **只读虚拟文件系统牢笼（`EraVirtualFileSystem`）**：
   - 所有 `import` 与 `include` 默认开启 `EnforceWorkspaceImportBoundary = true`，拦截 `..` 目录穿越、符号链接逃逸与未授权外部路径（报 `ERA226` / 抛出 `EraSecurityException`）；
   - 跨包依赖仅允许通过显式挂载的只读命名空间（如 `@core_lib/...`）访问。
3. **运行期步数与超时配额（`EraSandboxLimits`）**：
   - 编译器自动在循环回边与函数入口织入轻量检查点；
   - 配置 `new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(2))` 后，死循环或恶意递归会立即抛出带精确 `.ers`/`.erk` 行号的 `EraSandboxLimitException`。
4. **生命周期取消边界（`EraCoroutineScheduler.DisposalToken`）**：
   - 卸载 Mod、切换场景或销毁运行时时调用 `rt.Coroutines.CancelAll(tag)` / `rt.Dispose()`，所有挂起中的异步演出续体原子取消，绝不残留僵尸回调。

---

## 2. 社区 Mod 清单与覆盖拓扑（`EraModManager`）

通过 [EraModSystem.cs](../src/EraScript/Modding/EraModSystem.cs) 管理多 Mod 依赖排序、SemVer 版本约束、冲突检测与优先级覆盖：
- 每个 Mod 根目录放置声明清单（`mod.json` 或 Xmake 风格 `mod.erc`），按依赖拓扑排序加载；
- 高优先级 Mod 可通过 `.erc` 的 `extends("base_key")`、跨命名空间导入（`@base/...` / `@<modAlias>/...`）或更高 `PRIORITY` 的 `.erk` `@TALK(PRIORITY: 500)` 钩子无侵入扩展原版角色，无需直接篡改原版文件。
- 完整可运行双 Mod 联动示例见 [example/mods/](../example/mods/)（`starlight_tea_pack` + `festival_event`）及宿主加载入口 [example/Program.cs](../example/Program.cs)（直接执行 `dotnet run --project example/EraScript.Example.csproj` 即可运行全链路演示）。

---

## 3. DAG 增量编译与无痕热重载（`EraHotReloadManager`）

开发期或运行期启用 [EraHotReloadManager.cs](../src/EraScript/Workspace/EraHotReloadManager.cs)：

```csharp
var hotReload = new EraHotReloadManager(rt.Compiler, LuaTarget.Lua52, diskCacheDirectory: ".era_cache");
hotReload.OnUnitReloadedAsync = async (virtualPath, compiled, ct) =>
{
    rt.Coroutines.CancelAll(virtualPath);          // 1. 安全取消该文件挂起的旧协程
    rt.Hooks.UnregisterBySourceFile(virtualPath);  // 2. 卸载该文件旧版本注册的钩子
    await rt.State.DoStringAsync(compiled.LuaCode, virtualPath, ct); // 3. 热加载新字节码，保留全局状态
};
```

- **最小脏子图重编**：修改 `scripts/math.ers` 仅重编它与传递 `import` 它的脚本，其余上百个口上文件零重编；
- **SHA-256 磁盘缓存**：未改动文件在下次冷启动时直接从 `.era_cache/` 秒级加载。
