# 社区 Mod 加载、运行边界与热重载

先在仓库根运行 `dotnet run --project example/EraScript.Example.csproj`。第 5 段演示 [星光茶室](../example/mods/starlight_tea_pack/mod.json) 如何新增角色和配方，以及[秋日茶会](../example/mods/festival_event/mod.erc)如何引用前者、覆盖本体道具并注册高优先级口上。

## 1. 选择清单并检查加载顺序

每个 Mod 使用独立子目录。`EraModManager.DiscoverModsFromDirectory` 优先读取 `mod.json`，缺少时读取 `mod.erc`。两份清单不会合并。`EraModManifest.FromErc` 在独立类型目录中注册 `[EraConfig("mod")]`，解析第一个 `mod(...)`，再通过生成的 `FromConfigDecl` 读取字段。

```erc
mod("festival_event")
    set_name("星光秋日茶会")
    set_version("1.1.0")
    set_min_game_version("0.2.0")
    set_load_order(20)
    add_dependencies("starlight_tea_pack")
    set_allow_override_base(true)
```

`add_dependencies` 传入依赖 ID。要声明最低版本、可选依赖和自定义配额，可用 JSON 的结构化字段。

```json
{
  "id": "festival_event",
  "name": "星光秋日茶会",
  "version": "1.1.0",
  "minGameVersion": "0.2.0",
  "loadOrder": 20,
  "allowOverrideBaseFiles": true,
  "dependencies": [
    { "modId": "starlight_tea_pack", "minVersion": "1.0.0", "optional": false }
  ],
  "sandbox": { "maxStepsPerExecution": 100000, "timeoutMs": 3000, "maxFileSizeBytes": 1048576 }
}
```

[加载器](../src/EraScript/Modding/EraModSystem.cs) 先解析依赖和 `loadAfter` / `loadBefore`，再按 `loadOrder` 排列可加载的包，数值较小者优先。`ERA230` 表示依赖缺失或版本不足，`ERA231` 表示循环，`ERA232` 表示冲突，`ERA233` 表示本体版本不足，`ERA234` 和 `ERA235` 分别表示重复和非法 ID。

## 2. 在宿主中建立工作台

下例从仓库根读取示例。`rt` 应已安装游戏 API 和角色类型，完整注册、源生成器和执行过程见 [RunCommunityModDemoAsync](../example/Program.cs)。使用 `EraScript.FileSystem`、`EraScript.Modding`、`EraScript.Workspace` 和 `EraScript.CodeGen`。

```csharp
var packages = EraModManager.DiscoverModsFromDirectory("example/mods");
var baseFs = new EraPhysicalFileSystem("example/content", readOnly: true);
var (ws, resolution, layer) = EraModManager.CreateWorkspaceWithMods(
    "cafe", baseFs, packages, new EraModLoadOptions
    {
        CurrentGameVersion = "0.2.0",
        AllowModOverrides = true,
        BaseFileFilter = path => path.StartsWith("data/") ||
            path.StartsWith("scripts/") || path.StartsWith("kojo/"),
        WorkspaceOptions = new EraWorkspaceOptions
        {
            Catalog = rt.Compiler.Catalog,
            TargetLua = LuaTarget.Lua52,
            StrictFileSeparation = true
        }
    });
if (!resolution.Success)
    throw new InvalidDataException(string.Join("\n", resolution.Diagnostics));

ws.AddGenerator(new AutoSummaryGenerator());
var build = await ws.BuildAsync();
if (!build.Success)
    throw new InvalidDataException(string.Join("\n", build.Diagnostics));
rt.UseFileSystem(layer);
```

- `BaseFileFilter` 筛选本体的构建输入，排除 `build.ers`、生成器脚本与独立的 Lua 互操作示例。Mod 的清单由加载器单独处理。
- `@base/data/items.erc` 始终读取本体原价 120。只有宿主允许覆盖且 Mod 声明 `allowOverrideBaseFiles` 时，同名根路径才会读取覆盖版，示例价格为 100。覆盖以文件为单位。只想派生新角色时可用 `chara("mika")` 和 `extends("aria")`。
- `@starlight_tea_pack/scripts/tea_recipes.ers` 指向指定包。挂载别名将 ID 里的 `.` 换成 `_`。执行脚本单元时保留 `unit.VirtualPath`，按宿主导入约定用 `RegisterModule` 注册导出值。
- 钩子调度与文件覆盖分开。示例 `Talk` 按 `500 → 260 → 250 → 200` 降序执行。只有传入 `stopOnHandled: true` 且处理器返回 `true` 才会提前停止。

## 3. 四处需要宿主确认的运行边界

1. **API 暴露**。保持裸机 VM，通过 `[EraModule]`、`[EraGlobal]`、`[EraKojoLibrary]` 显式安装所需实现。编译期的 `RegisterToCatalog` 只提供声明。`UseWorkspace` 提供构建能力，留给可信的构建流程。
2. **路径和文件大小**。分层文件系统只读，工作台开启 `EnforceWorkspaceImportBoundary`。越出挂载根或访问未挂载别名会触发 `ERA226`。运行时应绑定同一个文件系统。物理 Mod 目录加载时会应用 `Sandbox.ToFileSystemOptions()`。
3. **执行配额**。宿主可设置 `rt.UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(3)))`，或经宿主审核后使用 `manifest.Sandbox.ToSandboxLimits()`。多包解析结果不提供统一运行配额。`ExecuteAsync` 根据设置生成检查点，`MaxSteps` 统计的是检查点次数。`ExecuteCompiledAsync` 和 `LoadBundleAsync` 不会为已有 Lua 补插检查点，普通工作台输出也未默认开启 `EmitSandboxGuard`。配额不限制任意原生 Lua、阻塞中的宿主调用或进程内存。
4. **生命周期**。为可取消的挂起操作设置标签并传递 `CancellationToken`。切换场景或卸载时调用 `rt.Coroutines.CancelAll(tag)`，结束时释放运行时。对外部任务和持久化状态，由宿主定义清理与迁移策略。

## 4. 增量热重载

[EraHotReloadManager](../src/EraScript/Workspace/EraHotReloadManager.cs) 用 `SetFile` 登记虚拟路径和源码，`BuildInitialAsync` 建立依赖图，随后由宿主将文件变更交给 `ApplyChangeAsync(path, source)`。可选磁盘缓存保存 Lua 与 SourceMap，初始构建可复用缓存。变更时会重编受影响的依赖子图。

```csharp
var reload = new EraHotReloadManager(rt.Compiler, LuaTarget.Lua52,
    diskCacheDirectory: ".era_cache");
reload.OnUnitReloadedAsync = async (path, compiled, ct) =>
{
    rt.Coroutines.CancelAll(path); // 挂起时需要使用相同标签
    rt.Hooks.UnregisterBySourceFile(path);
    await rt.ExecuteCompiledAsync(compiled, path, ct);
};
```

此回调演示重新安装钩子。替换有导出的模块时还需更新模块缓存，避免继续引用旧导出。参见 [热重载测试](../tests/EraScript.Tests/RoadmapV03Tests.cs)和 [VFS 与双 Mod 测试](../tests/EraScript.Tests/VirtualFileSystemAndModTests.cs)。
