# C# 与 EraScript（`.ers`）双向交互指南

本文档展示 **C# (.NET 10) 宿主** 与 **EraScript (`.ers`) 脚本** 之间常用交互方式，并附可直接运行的对应单元测试（见 [CSharpInteropTests.cs](../tests/EraScript.Tests/CSharpInteropTests.cs)）。

---

下列示例以 [example 工程](../example/EraScript.Example.csproj) 的引用为准。类型声明放在单独的 `.cs` 文件，调用代码在异步方法中使用。按需导入 `EraScript.Attributes`、`EraScript.Runtime` 与 `Lua`。

## 1. 推荐方式：Roslyn 零反射源生成器（C# → `.ers`）

只需在 C# 类上贴一个 `[EraModule]`、`[EraGlobal]` 或 `[EraHostType]`，编译器自动扫描模块与全局类的兼容 `public` 方法，以及宿主类型的兼容 `public` 属性和方法并将 PascalCase（含 `Async` 后缀）直接转为 `.ers` 的 `snake_case`，无需逐个成员手写特性与名字（个别排除用 `[EraIgnore]`，改名用 `[EraName("...")]`）：

```csharp
using EraScript.Attributes;

// 1) 导出带状态的模块（模块名自动去 Module 后缀 -> GameApi，方法自动转 snake_case + 去 Async）
[EraModule]
public sealed partial class GameApiModule
{
    public int PlayerDp { get; private set; } = 1000;
    public List<string> Log { get; } = [];

    public int AddDp(int amount)                                               // -> GameApi.add_dp
    {
        PlayerDp += amount;
        Log.Add($"dp+{amount}");
        return PlayerDp;
    }

    // 异步宿主函数：自动去 Async -> GameApi.ask_choice，.ers 剧本无需写 await！
    public async ValueTask<string> AskChoiceAsync(string prompt, CancellationToken ct)
    {
        Log.Add($"ask:{prompt}");
        await Task.Delay(10, ct);
        return "accept";
    }
}

// 2) 导出宿主对象类型（类型名自动取 PlayerProfile，属性与方法全自动转 snake_case）
[EraHostType]
public sealed partial class PlayerProfile
{
    public string Name { get; set; } = "决斗者";       // -> profile.name
    public int Level { get; set; } = 5;               // -> profile.level

    public int LevelUp(int gain = 1)                  // -> profile.level_up
    {
        Level += gain;
        return Level;
    }
}
```

安装到 `EraRuntime`：

```csharp
using var rt = new EraRuntime().UseCoreStd();

var gameApi = new GameApiModule();
gameApi.InstallToLua(rt.State);
GameApiModule.RegisterToCatalog(rt.Compiler.Catalog);

PlayerProfile.RegisterToCatalog(rt.Compiler.Catalog);
var profile = new PlayerProfile();
rt.SetGlobal("profile", profile.ToLuaTable());
rt.Compiler.Catalog.RegisterGlobal("profile", rt.Compiler.Catalog.NamedTypes["PlayerProfile"]);
```

---

## 2. Xmake 风格 `.erc` 配置与 `.ers` 脚本回调（`.erc` / `.ers` ↔ C#）

本节使用默认的宽松文件分层。开启 `StrictFileSeparation` 后，需将 `@Talk` 移入 `.erk`，否则会收到 `ERA219`。静态角色/数据通过 Xmake 风格 `.erc` 声明（`chara("dmg")` + `set_*`），运行期逻辑与钩子在 `.ers`（或口上 `.erk`）中调用上述 C# 模块、宿主对象、定义 `record` 并导出 `function` 给 C# 主动调用：

```erc
// data/chara/dmg.erc
chara("dmg")
    set_id(101)
    set_name("黑魔导女孩")
    set_favor(120)
```

```ers
// scripts/quest.ers
record BattleSummary(total_dp: int, rank: string, choice: string)

@Talk(priority: 200)
function on_morning_talk(dmg: Chara): bool {
    using dmg
    smile("早安，{name}！要来决斗吗？")
    favor += 10
    return true
}

export function run_quest(bonus: int = 50): BattleSummary {
    const choice = GameApi.ask_choice("接受黑魔导女孩的挑战？")
    const newLevel = profile.level_up(1)
    const totalDp = GameApi.add_dp(bonus + newLevel * 10)
    return BattleSummary(totalDp, totalDp >= 1100 ? "S" : "A", choice)
}
```

---

## 3. C# 主动加载 `.erc`、调用 `.ers` 函数、触发钩子与读取返回值

```csharp
// 1) 拦截角色台词演出（可异步等待前端文字演出播完再继续跑下一句！）
var dialogueLog = new List<string>();
rt.UseSayHandler(async (req, ct) =>
{
    await Task.Delay(5, ct);
    dialogueLog.Add($"{req.Expression}:{req.Text}");
});

// 2) 执行 .erc 配置块、注入角色对象并执行 .ers 文件（获取模块导出的表）
await rt.ExecuteAsync(ercSource, "data/chara/dmg.erc");

var dmgTable = new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 120 };
rt.SetCharacter("dmg", dmgTable);

var (_, moduleReturns) = await rt.ExecuteAsync(scriptSource, "quest.ers");
var exports = moduleReturns[0].Read<LuaTable>();

// 3) C# 主动调用 .ers 导出的 run_quest(100)，并读取返回的 record 字段
var runQuestFn = exports["run_quest"].Read<LuaFunction>();
var questRes = await rt.CallAsync(runQuestFn, [100]);
var summary = questRes[0].Read<LuaTable>();
double totalDp = summary["total_dp"].Read<double>(); // 1160
string rank = summary["rank"].Read<string>();        // "S"
string choice = summary["choice"].Read<string>();    // "accept"

// 4) C# 按优先级触发 .ers 中注册的 @Talk 钩子
int fired = await rt.Hooks.InvokeAsync(rt.State, "Talk", [dmgTable], stopOnHandled: true);

// 5) C# 读取 .erc 声明的 chara 配置块
var dmgCfg = rt.Configs.Find("chara", "dmg");
string charaName = dmgCfg!.Data["name"].Read<string>(); // "黑魔导女孩"
```

---

## 4. 跨 Lua 后端通用交互（`EraEngine` + 四大 VM 后端）

如果你希望宿主代码完全不绑定到 `LuaCSharp`，可以在 **`LuaCSharpBackend`**、**`NuLuaBackend`（原生 Lua 5.4 & Luau 异步）**、**`NLuaBackend`（原生 C Lua 5.4）** 或 **`MoonSharpBackend`** 上使用同一套 `EraEngine` API（Roslyn 源生成器同样提供跨后端 `InstallToBackend(engine.Backend)` 与 `ToBackendTable(engine.Backend)`）：

```csharp
using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NLua;

using var engine = new EraEngine(new NLuaBackend(LuaTarget.Lua54)).UseCoreStd();
var api = new GameApiModule();
GameApiModule.RegisterToCatalog(engine.Compiler.Catalog);
api.InstallToBackend(engine.Backend);

var (_, ret) = await engine.ExecuteAsync("""
    export function calc(a: int, b: int): int {
        return GameApi.add_dp(a * b) + 1
    }
    """, "math_bridge.ers");

// 在 C# 侧调用脚本导出的 calc(6, 7) -> 1043
var exports = engine.Backend.ReadDictionary(ret[0]!);
var calcRes = await engine.Backend.CallAsync(exports["calc"]!, [6.0, 7.0]);
int answer = Convert.ToInt32(calcRes[0]); // 1043
```

## 5. 为宿主扩展配置和口上

| 需求 | 注册和读取方式 |
| --- | --- |
| 读取内置角色数据 | `EraCharaConfig.FromConfigDecl(declaration)` 读取 AST 中的静态字段。`rt.Configs.Find("chara", key)` 查询已执行的配置，`rt.SetCharacter` 提供可变角色实例 |
| 按领域注册 | 为 `static partial class` 标记 `[EraRegistry("Content")]`。同程序集中的参与类型标记 `[EraRegistryGroup("Content")]`。先调用 `RegisterToCatalog`，再用 `InstallToBackend` 传入实际模块实例。见[完整示例](GENERATORS_AND_LOCALIZATION.md) |
| 自定义 `recipe("latte")` | 在 `partial class` 上标记 `[EraConfig("recipe", RegistryName = "Recipes")]`，给键加 `[EraConfigKey]`。解析前调用生成的 `RegisterToCatalog`。对多文件项目，在工作台目录中完成同样的注册 |
| 有序编号和映射 | 声明 `List<int>`、`int[]` 或 `Dictionary<string, int>`，注册生成的描述符后用 `EraCompiler.Compile` 校验范围。列表读取保留重复项和顺序，参见[配置示例](GENERATORS_AND_LOCALIZATION.md) |
| 解析继承 | `LoadConfigAsync` 执行同文件的 `extends`，跨文件使用 `EraWorkspace`。`FromConfigDecl` 仅读取调用者传入的默认项和当前声明 |
| 自定义事件 | `[EraKojoHook]` 定义拼写、规范名与上下文类型名。用 `FromAttribute` 读取参数，调用 `Hooks.InvokeAsync` 或 `InvokeHooksAsync` 时传入规范名和上下文对象 |
| 自定义演出 | 用 `[EraKojoLibrary]` 和 `[EraKojoCommand]` 标注命令。在编译目录注册后，调用实例的 `InstallToLua(rt.State)` 或 `InstallToBackend(engine.Backend)` |

若编辑器能补全 `@BGM` 而运行时报 `bgm` 为空，检查当前 VM 的函数安装步骤。内置舞台声明采用 `SchemaOnly = true`。示例宿主在 [HostBindings.cs](../example/HostBindings.cs) 用 `[EraGlobal]` 实现音效等函数。新增免括号动作、别名和本地化文本时可直接使用[生成器指南](GENERATORS_AND_LOCALIZATION.md)中的命令库写法。
