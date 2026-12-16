# 社区 Mod 加载、运行边界与热重载

先在仓库根运行 `dotnet run --project example/EraScript.Example.csproj`。第 5 段演示 [星光茶室](../example/mods/starlight_tea_pack/mod.json) 如何新增角色和配方，以及[秋日茶会](../example/mods/festival_event/mod.erc)如何引用前者、覆盖本体道具并注册高优先级口上。

## 1. 选择清单并检查加载顺序

每个 Mod 使用独立子目录。`EraModManager.DiscoverModsFromDirectory` 优先读取 `mod.json`，缺少时读取 `mod.erc`。两份清单不会合并。`EraModManifest.FromErc` 在独立类型目录中注册 `[EraConfig("mod")]`，解析第一个 `mod(...)`，再通过生成的 `FromConfigDecl` 读取字段。

```erc
mod("festival_event")
    set_event_tags("庆典")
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
  "eventTags": ["庆典"],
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

### 按玩家偏好筛选 Mod

`mod.erc` 的 `set_event_tags("庆典")` 和 `mod.json` 的 `"eventTags": ["庆典"]` 都要求玩家开启「庆典」。多个标签必须全部开启。`set_tags`、`add_tags` 和 JSON 的 `tags` 仍供分类和搜索。只想隐藏部分内容时，把限制写在包内对应的 [`.ers`、`.erc` 或 `.erk`](ERASCRIPT_SPEC.md#脚本配置和-mod-的内容标签) 中。

先用 `rt.EventFilter.SetEnabled("庆典", false)` 应用玩家偏好，再把同一实例传入下面的加载选项。单独解析顺序时用 `EraModLoadOrderResolver.Resolve(packages, eventFilter: rt.EventFilter)`。默认保留所有已启用的包。

过滤在依赖排序和挂载前进行。被过滤的包不会覆盖本体，也不会进入构建输入。依赖它的必选依赖方会逐级跳过，可选依赖方仍可加载。`resolution.FilteredMods` 列出本次因偏好或依赖被排除的包。真正缺失的必选依赖仍会产生 `ERA230`。玩家更改开关后需要重新解析和挂载。运行 `dotnet run --project example -- --filters` 检查[四种情况](../example/README.md#试用事件开关)。

## 2. 在宿主中建立工作台

下例从仓库根读取示例。`rt` 应已安装游戏 API 和角色类型，完整注册、源生成器和执行过程见 [RunCommunityModDemoAsync](../example/Program.cs)。使用 `EraScript.FileSystem`、`EraScript.Modding`、`EraScript.Workspace` 和 `EraScript.CodeGen`。

```csharp
var packages = EraModManager.DiscoverModsFromDirectory("example/mods");
var baseFs = new EraPhysicalFileSystem("example/content", readOnly: true);
var (ws, resolution, layer) = EraModManager.CreateWorkspaceWithMods(
    "cafe", baseFs, packages, new EraModLoadOptions
    {
        EventFilter = rt.EventFilter,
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
- 钩子调度与文件覆盖分开。示例 `Talk` 按 `500 → 260 → 250 → 200` 降序执行。默认调用所有匹配的处理器。传入 `stopOnHandled: true` 后，`@KOJO` 自然结束或遇到单独的 `@RETURN` 都会停止本轮分发。希望继续派发给下一位时写 `@RETURN false`。

## 3. 四处需要宿主确认的运行边界

1. **API 暴露**。保持裸机 VM，通过 `[EraModule]`、`[EraGlobal]`、`[EraKojoLibrary]` 显式安装所需实现。编译期的 `RegisterToCatalog` 只提供声明。`UseWorkspace` 提供构建能力，留给可信的构建流程。
2. **路径和文件大小**。分层文件系统只读，工作台开启 `EnforceWorkspaceImportBoundary`。越出挂载根或访问未挂载别名会触发 `ERA226`。运行时应绑定同一个文件系统。物理 Mod 目录加载时会应用 `Sandbox.ToFileSystemOptions()`。
3. **执行配额**。宿主可设置 `rt.UseSandboxLimits(new EraSandboxLimits(MaxSteps: 100_000, ExecutionTimeout: TimeSpan.FromSeconds(3)))`，或经宿主审核后使用 `manifest.Sandbox.ToSandboxLimits()`。多包解析结果不提供统一运行配额。`ExecuteAsync` 根据设置生成检查点，`MaxSteps` 统计的是检查点次数。`ExecuteCompiledAsync` 和 `LoadBundleAsync` 不会为已有 Lua 补插检查点，普通工作台输出也未默认开启 `EmitSandboxGuard`。配额不限制任意原生 Lua、阻塞中的宿主调用或进程内存。
4. **生命周期**。为可取消的挂起操作设置标签并传递 `CancellationToken`。切换场景或卸载时调用 `rt.Coroutines.CancelAll(tag)`，结束时释放运行时。对外部任务和持久化状态，由宿主定义清理与迁移策略。

## 4. 增量热重载

[EraHotReloadManager](../src/EraScript/Workspace/EraHotReloadManager.cs) 维护内存中的虚拟路径。宿主负责监听磁盘并按顺序提交变更。`RemoveFile` 和 `RenameFile` 只修改管理器记录，不操作磁盘。

### 批量更新路径与引用

```csharp
var project = new EraHotReloadManager()
    .SetFile("data/items.erc", "item(\"coffee\")\n    set_price(30)")
    .SetFile("prices.ers", "export const price = Items.coffee.price")
    .SetFile("app.ers", "import { price } from \"./prices\"\nreturn price");
var initial = await project.BuildInitialAsync();

var moved = await project.RenameFile("prices.ers", "shop/prices.ers")
    .SetFile("app.ers", "import { price } from \"./shop/prices\"\nreturn price")
    .ApplyChangesAsync();

var removed = await project.RemoveFile("app.ers").ApplyChangesAsync();
```

- 单文件可直接调用 `ApplyChangeAsync(path, source)`。批量操作用 `SetFile`、`RemoveFile` 和 `RenameFile` 暂存，最后调用一次 `ApplyChangesAsync()`。重命名保留源码，引用文本由宿主更新。目标已被其他文件占用时抛出 `InvalidOperationException`，原路径保持不变。
- `RemovedFiles` 列出本轮撤销的已发布路径。上例的 `moved.RemovedFiles` 包含 `prices.ers`，新路径的结果在 `moved.UpdatedUnits` 中。重复删除无副作用。在同一批删除再恢复同一路径按更新处理。路径匹配忽略大小写，仅改变大小写的重命名仍会撤销原始路径。
- 相对导入 `./` 和 `../` 需要登记对应模块。缺失时报告 `ERA221`。删除后补回模块、目录默认文件或基类时，管理器沿新旧依赖图更新引用方。把文件移入另一目录可能改变继承的默认值。

### 配置、宿主与缓存

- 项目配置从当前有效源码重新收集。删除实体、清空文件或发生解析错误时，旧配置声明会退出项目视图。宿主通过目录 API 注册的声明会保留，包括被项目覆盖的同名值。建议每个独立项目使用自己的编译器和宿主目录。
- 即使没有 `import`，`Items.coffee`、`world.flags.night`、角色和素質也能形成依赖。按注册表或集合追踪时，修改其中一个键可能使该表的其他读取方一起重编。只编辑普通脚本时会复用已有的配置索引。
- 编辑普通脚本或剧本正文时，管理器可复用编译顺序与依赖图。重新分析后按本次实际读取更新配置依赖，删除最后一处读取会解除对应关系。更换导入目标、增删或改名、修改带有类型声明或 `@STATE` 的文件会重新准备批次。
- 配置文件只含独立实体声明时，修改名称、价格等同类型标量可复用已登记的类型。仍会重新校验字段范围、发射新值并通知读取方。实体键、字段布局、类型或数值 ID 改变，涉及默认值、继承、跨实体引用、角色、素质、标志等情况时，管理器重新准备批次。见[复用条件与验证](REFACTORING.md#增量编辑性能)。
- 修改 `Compiler.Catalog` 的注册内容或 `Compiler.DiagnosticOptions` 后直接调用 `ApplyChangesAsync()`，即可重新检查所有单元。宿主声明通过注册 API 更新，原地修改类型内部集合不会递增目录版本。
- `CacheHitFiles` 表示初始构建复用了 Lua 与源码映射。命中时仍检查类型、诊断和翻译词条。缓存键包含宿主注册版本及传递依赖源码，旧格式缓存会自动失效。不同宿主目录可能拥有相同的注册版本，请使用各自的缓存目录。

### 卸载与安装

`EraRuntime` 用 `rt.Hooks.UnregisterBySourceFile(path)` 移除钩子，`EraEngine` 用 `engine.UnregisterHooksBySourceFile(path)`。两者都可使用 `InvalidateModule(path)` 清理对应的导出和包内别名。传入实际解析出的模块路径。移除钩子、取消挂起任务、清理导出是独立操作，宿主按需要组合。

```csharp
var reload = new EraHotReloadManager(rt.Compiler, LuaTarget.Lua52,
    diskCacheDirectory: ".era_cache");
reload.OnUnitRemovedAsync = (path, ct) =>
{
    rt.Coroutines.CancelAll(path);
    rt.Hooks.UnregisterBySourceFile(path);
    rt.InvalidateModule(path);
    return ValueTask.CompletedTask;
};
reload.OnUnitReloadedAsync = async (path, compiled, ct) =>
{
    rt.Coroutines.CancelAll(path); // 挂起时需要使用相同标签
    rt.Hooks.UnregisterBySourceFile(path);
    rt.InvalidateModule(path);
    var values = await rt.ExecuteCompiledAsync(compiled, path, ct);
    if (compiled.FileKind == EraScript.Ast.EraFileKind.Script && values.Length > 0)
        rt.RegisterModule(path, values[0]);
};
```

先撤销旧路径，再按依赖顺序交付编译成功的单元。卸载回调抛出的异常会传给调用方，未完成的卸载留待下次提交。编译失败的单元跳过安装并保留重试。回调按路径生效，整批变更没有自动回滚。`InvalidateModule` 只影响后续导入，已经捕获旧函数的调用方需要重新加载。若模块初始化有副作用，在执行编译结果后用 `RegisterModule` 登记导出，避免在导入时再次执行。

参见[删除与恢复对照测试](../tests/EraScript.Tests/ReloadConsistencyTests.cs)、 [热重载测试](../tests/EraScript.Tests/RoadmapV03Tests.cs)和 [VFS 与双 Mod 测试](../tests/EraScript.Tests/VirtualFileSystemAndModTests.cs)。
