# Roslyn 零反射源生成器、工作台与多格式本地化指南

---

## 1. Roslyn 增量源生成器（`EraScript.Generators`）

宿主编译时，Roslyn 从 C# 声明生成绑定、描述符和读取器。构建内容时，`EraWorkspace` 还可以用 `generator(...)` 读取脚本 AST 并生成 `.g.ers`。两者的运行时机和输入不同，分别见 [C# 生成器源码](../src/EraScript.Generators/) 和 [示例构建脚本](../example/content/build.ers)。

配置字段和剧本命令使用[统一的命名规则](../src/EraScript.Generators/Common/GeneratorSymbols.Attributes.cs)。命令函数名依次尝试 `EraKojoCommand.FunctionName`、`[EraName]` 和 C# 方法名推导结果。指令名取 `[EraKojoCommand("名称")]` 的首个参数，省略或只给空白时使用函数名的大写形式。`ExposeDirective = false` 关闭指令导出，`RegisterGlobal = false` 关闭全局函数导出。描述符、[源码诊断](../src/EraScript.Generators/Diagnostics/EraDiagnosticsGenerator.cs)和[注册表](../src/EraScript.Generators/Registry/EraRegistryGenerator.cs)按同一规则处理空白名称和别名冲突。

维护生成器时先核对[特性读取、模型与输出的分工](REFACTORING.md#5-解析语义与生成器内部)。新增字段应参与增量模型的相等性判断。使用 [GeneratorDriverTests](../tests/EraScript.Tests/GeneratorDriverTests.cs) 验证改动会重新生成正确的目标，无关文件编辑仍能命中缓存。

`EraRegistryGenerator` 在输出前按 `[EraRegistry]` 的组名和 `BuiltInOnly` 筛选成员。Roslyn 按每个注册表的成员顺序、安装方式和导出冲突判断能否复用输出。修改配置字段会更新对应的配置描述符，注册调用相同的组可以复用生成代码。只有存在导出冲突时，注册表声明的位置才参与比较，以便诊断跟随源码移动。

消费工程需要引用核心库。用 `EraRuntime` 或生成 Lua 绑定时还要引用运行时。以下相对路径以 [example 工程](../example/EraScript.Example.csproj) 为准。

```xml
<ItemGroup>
  <ProjectReference Include="../src/EraScript/EraScript.csproj" />
  <ProjectReference Include="../src/EraScript.Runtime/EraScript.Runtime.csproj" />
  <ProjectReference Include="../src/EraScript.Generators/EraScript.Generators.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
</ItemGroup>
```

使用 NuGet 包时，在声明绑定的项目中直接引用同版本的 `EraScript` 和 `EraScript.Generators`。后者将生成器放在 `analyzers/dotnet/cs`，推荐指定 `PrivateAssets="all"`。示例中的 `NLuaBackend` 还需要 `EraScript.Runtime.NLua`。

| 要做的事 | C# 声明 | 编译前 | 运行或读取时 |
| --- | --- | --- | --- |
| 暴露模块或全局函数 | `[EraModule]` / `[EraGlobal]` | `RegisterToCatalog` | `InstallToLua` 或 `InstallToBackend` |
| 暴露对象 | `[EraHostType]` | 注册类型与实例全局名 | `ToLuaTable` 或 `ToBackendTable`，再设置全局值 |
| 定义配置 | `[EraConfig]` | `RegisterToCatalog` | `FromConfigDecl` / `ApplyConfigEntries` |
| 定义钩子 | `[EraKojoHook]` | 注册上下文类型及钩子 | `FromAttribute` 读取参数，宿主按规范名触发 |
| 定义演出命令 | `[EraKojoLibrary]` + `[EraKojoCommand]` | `RegisterToCatalog` | 安装实现，`SchemaOnly = true` 时由宿主另行提供 |
| 组合程序集或领域注册入口 | `[EraRegistry]` / `[EraRegistryGroup]` | `RegisterToCatalog` 和可选的 `ConfigureLsp` | `InstallToBackend` 或 `InstallToLua`，所需实例由宿主传入 |
| 序列化存档 | `[EraSerializable]` | 生成格式化器 | 由模块初始化器注册 |

`RegisterToCatalog` 只影响传入的 `HostTypeCatalog`。如果工作台、运行时、嵌入式 LSP 各有独立目录，就对每个目录应用相同的注册函数。

### 按领域选择注册内容

`[EraRegistry]` 收集同一程序集里带有配置、口上、宿主类型、模块和全局绑定特性的类型。`[EraRegistry("Content")]` 只收集带有 `[EraRegistryGroup("Content")]` 的类型。一个类型可标注多个组。程序集之间保持显式调用，不会扫描依赖或自动安装 VM 函数。最小示例见 [CafeRegistry](../example/HostBindings.cs) 和[两处调用](../example/Program.cs)。

```csharp
using EraScript.Attributes;

[EraRegistry("Content")]
public static partial class ContentRegistry;

[EraRegistryGroup("Content"), EraModule]
public sealed partial class CounterModule(int start)
{
    public int Read() => start;
}

[EraRegistryGroup("Content"), EraConfig("package", AllowExtends = false)]
public sealed partial class PackageConfig
{
    [EraConfigKey] public string Key { get; set; } = "";
    [EraRange(1, 50)] public int Price { get; set; }
    [EraRequired, EraLength(2, 4), EraElementRange(1, 30)]
    [EraConfigField(Aliases = ["amounts"], AllowRemoveVerb = true)]
    public List<int> Main { get; } = [];
}
```

```csharp
var catalog = EraScript.Semantics.HostTypeCatalog.CreateStandalone();
ContentRegistry.RegisterToCatalog(catalog);
using var engine = new EraScript.Runtime.Abstractions.EraEngine(
    new EraScript.Runtime.NLua.NLuaBackend(), catalog);
ContentRegistry.InstallToBackend(engine.Backend, new CounterModule(42));
var (result, _) = await engine.LoadConfigAsync(
    "package(\"starter\")\n    set_price(20)\n    set_amounts(7, 7)", "pack.erc");
```

- 有多个实例模块时，安装方法按 C# 完整类型名排序，调用方提供实例。静态方法直接调用，`SchemaOnly` 命令只提供元数据。`[EraHostType]` 的具体对象仍由宿主放入 VM。
- 引用 LuaCSharp 时生成 `InstallToLua`。引用 `EraScript.Lsp` 时生成 `ConfigureLsp(workspace)`，它把注册动作追加到 `ConfigureCatalog`。在打开文档之前调用一次。
- `AllDescriptors`、`AllHooks`、`AllLibraries` 可用于检查注册结果。内置清单使用 `BuiltInOnly = true`，只收集标记为内置的声明。
- `[EraSerializable]` 仍由模块初始化器独立注册。它不受 `[EraRegistryGroup]` 筛选。

### 1.1 `[EraModule]` — 自动导出命名空间模块

只需在类上贴 `[EraModule]`（自动去掉 `Era` 前缀与 `Module` 后缀，例如 `AudioModule` → `Audio`），兼容的 `public` 方法自动转为 `.ers` 的 `snake_case`（自动剥离 `Async` 后缀），无需逐个成员写特性：

```csharp
using EraScript.Attributes;

[EraModule]
public sealed partial class AudioModule
{
    public void PlayBgm(string trackId, double volume = 0.8) { }            // -> Audio.play_bgm

    public async ValueTask WaitFadeAsync(double seconds, CancellationToken ct) // -> Audio.wait_fade
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
    }

    [EraIgnore]
    public void InternalReset() { } // 不暴露给脚本
}
```

编译器会自动生成：
- `audioModule.InstallToLua(luaState)` 与跨后端 `audioModule.InstallToBackend(backend)` — 零反射拆参、支持默认参数与 `CancellationToken`、异步方法自动包装为异步宿主函数；
- `AudioModule.RegisterToCatalog(catalog)` — 自动把方法签名同步进编译器 `HostTypeCatalog`，单点真源。

### 1.2 `[EraGlobal]`、`[EraHostType]`、`[EraSerializable]`、`[EraName]` 与 `[EraIgnore]`

- `[EraGlobal]`：将类上全部 `public` 方法直接导出为顶层全局函数（自动转 `snake_case`，同时生成 `InstallToLua` 与 `InstallToBackend`）；
- `[EraHostType]`：自动扫描全部脚本兼容的 `public` 属性与 `public` 方法并转为 `snake_case`，生成 `RegisterToCatalog(catalog)`、`ToLuaTable()` 与跨后端 `ToBackendTable(backend)`（含属性双向实时写回代理）；
- `[EraSerializable]`：由 `EraSerializerGenerator` 为 `partial class` / `partial record` 生成零反射、NativeAOT 友好的双向 `IEraFormatter<T>` 并通过 `[ModuleInitializer]` 自动注册，支持存档数据跨 4 大 VM 后端无损往返；
- `[EraName("custom")]` / `[EraIgnore]`：仅在个别成员需要自定义名称或排除导出时使用。

宿主绑定和口上命令共用 [MethodAnalyzer](../src/EraScript.Generators/Common/MethodAnalyzer.cs) 和 [BindingEmitter](../src/EraScript.Generators/Common/BindingEmitter.cs)。`CancellationToken` 由宿主提供，`params int[]` 的每个位置都会按 `int` 检查。可空参数省略或传入 `nil` 时使用声明的默认值，可空返回值为空时传回 `nil`。

存档模型支持公共构造参数、`required`、`init` 和 `readonly record struct`。构造参数按名称和类型匹配公开属性。生成器为嵌套的枚举、可空值、数组、列表和字符串键字典登记闭合泛型格式化器。`uint` 和 `ushort` 可完整往返，超过 `double` 安全整数范围的 `ulong` 按十进制字符串存储。显式注册的自定义格式化器可以覆盖默认值。

```csharp
[EraSerializable]
public readonly record struct Position(int X, int Y);

[EraSerializable]
public sealed record Snapshot(uint Id)
{
    public required string Label { get; init; }
    public Position Location { get; init; }
    public Dictionary<string, List<int[]>> Groups { get; init; } = [];
}
```

### 1.3 `[EraConfig]` — `.erc` Xmake DSL 单点真源去糖、LSP 元数据与零反射反序列化

内置 6 大 `.erc` 配置块（`EraGameConfig` / `EraCharaConfig` / `EraTalentConfig` / `EraFlagConfig` / `EraItemConfig` / `EraLocationConfig`）、`EraModManifest`（`mod.erc`）以及下游宿主自定义的领域 `.erc` 配置块，统一由 `EraConfigGenerator`（`[EraConfig]`）在编译期生成单点真源描述符与零反射 AST 读取器，彻底消除手写去糖表、`switch` 反序列化与 LSP 动词签名副本：

```csharp
using EraScript.Attributes;

[EraConfig("recipe", RegistryName = "Recipes", Aliases = ["配方"], Description = "咖啡馆饮品配方配置块。")]
[EraConfigCompositeVerb("set_temp_range", "min_temp", "max_temp", Description = "设置最佳饮用温度区间")]
public sealed partial class RecipeConfig
{
    [EraConfigKey]
    public string Key { get; set; } = "";

    public string? Extends { get; set; }

    [EraConfigField(Description = "设置配方名称")]
    public string Name { get; set; } = "";

    [EraConfigField(Description = "设置配方售价")]
    public int Price { get; set; }

    [EraConfigField(Symbolic = true, Description = "设置配方分类（免引号）")]
    public string Category { get; set; } = "";

    [EraConfigField(Symbolic = true, AllowRemoveVerb = true, Description = "设置口味标签（免引号）")]
    public List<string> Tags { get; set; } = [];

    [EraConfigMapVerb("set_ingredient", KeyParam = "item", ValueParam = "amount", Description = "设置单种原料用量")]
    public Dictionary<string, int> Ingredients { get; set; } = new(StringComparer.Ordinal);

    public int MinTemp { get; set; }
    public int MaxTemp { get; set; }
}
```

`RecipeConfig.ConfigDescriptor` 描述作用域、别名、字段和动词。`Symbolic` 允许免引号标识符，`AllowRemoveVerb` 为集合提供删除动词。复合动词写入多个字段，映射动词只更新一个键。

语言服务使用同一个描述符查询动词说明、参数类型和片段。可按[编辑器中的配方示例](LSP_AND_DEBUGGER.md)检查块别名、作用域结束符与跨文件继承引用。

以下代码先应用默认标签，再修改配方。

```erc
defaults("recipe")
    add_tags(hot)
recipe("latte")
    set_name("拿铁")
    set_price(32)
    set_category(coffee)
    set_temp_range(55, 65)
    set_ingredient(milk, 2)
    remove_tags(hot)
    add_tags(mild)
```

将上述文本作为 `source` 传入。以下片段使用 `EraScript.Semantics`、`EraScript.Parsing`、`EraScript.Ast` 和 `EraScript.Diagnostics`。

```csharp
var catalog = HostTypeCatalog.CreateDefault();
RecipeConfig.RegisterToCatalog(catalog);
var (ast, diagnostics) = EraParser.Parse(source, "data/recipes.erc", catalog);
if (ast is null || diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
    throw new InvalidDataException(string.Join("\n", diagnostics));

var defaults = ast.Declarations.OfType<DefaultsDecl>().Single();
var declaration = ast.Declarations.OfType<ConfigDecl>().Single();
var latte = RecipeConfig.FromConfigDecl(declaration, defaults.Entries);
Console.WriteLine($"{latte.Name} / {latte.Price} / {latte.Ingredients["milk"]}");
```

`FromConfigDecl` 要求模型有无参构造函数。使用可写属性并初始化集合。读取器依次应用调用者传入的默认项与当前声明，不会自行搜索父目录或解析其他文件中的 `extends`。跨文件类型检查请在添加文件前调用 `RecipeConfig.RegisterToCatalog(ws.Compiler.Catalog)`，由工作台建立 `Recipes.latte.price` 等静态成员。示例输出为 `拿铁 / 32 / 2`。完整用例见 [XmakeDslTests.cs](../tests/EraScript.Tests/XmakeDslTests.cs)。

#### 有序列表、数组和映射

需要保留顺序和重复编号时，用 `List<int>` 或 `int[]`。生成器从元素类型推导列表动词、LSP 签名和读取器。宿主只需声明字段并调用 `LoadoutConfig.RegisterToCatalog(catalog)`。

```csharp
using EraScript.Attributes;

[EraConfig("loadout", RegistryName = "Loadouts")]
public sealed partial class LoadoutConfig
{
    [EraConfigKey] public string Key { get; set; } = "";
    [EraConfigField(AllowRemoveVerb = true)] public List<int> Main { get; } = [];
    public int[] Extra { get; set; } = [];
    public uint? Code { get; set; }
    public Dictionary<string, int> Limits { get; } = [];
}
```

```erc
defaults("loadout")
    set_main([42, 42, 7, 8])
loadout("demo")
    add_main(7, 42, 9)
    remove_main(42)
    set_extra(16)
    set_code(4294967295)
    set_limits({ "core:alpha": 2 })
```

将 `defaults.Entries` 传给 `LoadoutConfig.FromConfigDecl(declaration, defaults.Entries)`，得到 `Main = [7, 8, 7, 9]`、`Extra = [16]` 和 `Limits["core:alpha"] = 2`。`set_` 替换集合，`add_` 按顺序追加，`remove_` 删除所有匹配项。集合属性应初始化为可变实例，数组属性需有 setter。

| C# 声明 | 读取规则 |
| --- | --- |
| `T[]`、`List<T>`、`IList<T>`、`ICollection<T>`、`HashSet<T>` | 支持单值、多参数和数组字面量。`HashSet<T>` 依照自身规则去重 |
| `Dictionary<string, T>`、`IDictionary<string, T>` | 对象字面量的字段名作为键，逐项读取值。包含冒号的键需要引号 |
| 元素或映射值 `T` | 支持 `string`、`bool`、`ushort`、`int`、`uint`、`long`、`ulong`、`float` 和 `double`。超出 `long` 正数范围的 `ulong` 可用十进制字符串交给 AST 读取器，Lua 中该值仍是字符串 |

注册后用 `EraCompiler.Compile` 检查字段和带作用域的 `defaults`。例如 `set_main([1, 4294967297])` 在第二项报告 `ERA222`，不会截断成 `1`。数字本身无法解析时，词法器报告 `ERA005`。直接调用 `EraParser.Parse` 只执行解析阶段。静态读取时，`EraConfigAstReader.TryReadList<T>` 遇到展开项或无法读取的元素会返回 `false`，生成的列表赋值保留原集合。需要计算表达式时，请读取执行后的配置。

`EraCompiler.Compile` 与 `EraEngine.LoadConfigAsync` 在发射 Lua 时依次应用当前默认值、同文件内从远到近的父实体和当前声明。返回的 AST 保留原始 `extends`。跨文件继承用 `EraWorkspace`，直接调用 `FromConfigDecl` 时由调用者提供已解析的继承项。完整对照见 [ConfigCollectionTests.cs](../tests/EraScript.Tests/ConfigCollectionTests.cs)。

#### 字段约束和别名

上面的 `PackageConfig` 接受 `set_amounts(7, 7)`。别名在去糖时就归一为 `main`，因此 `set_`、`add_`、`remove_`、诊断和 LSP 使用同一个字段描述符。Lua 只写入 `main`。`KeyOptional = false` 要求非空实体键，`AllowExtends = false` 同时禁用 `extends` 与 `inherit`。

| 特性 | 校验时机与含义 |
| --- | --- |
| `[EraRequired]` | 合并后字段必须存在且不是 `null`。允许默认值或父实体提供 |
| `[EraRange(min, max)]` | 数值闭区间，边界使用整数常量 |
| `[EraLength(min, max)]` | 字符串长度、数组元素数或映射项数，计入追加和删除 |
| `[EraElementRange(min, max)]` | 列表元素或映射值的数值闭区间 |
| `[EraAllowedValues("slow", "fast")]` | 字符串标量、列表元素或映射值的允许集合。默认区分大小写，`IgnoreCase = true` 可忽略大小写 |

编译器和工作台针对可静态读取的值报告 `ERA222`。动态表达式和无法静态确定长度的展开项仍由宿主在执行后检查。直接读取 AST 时，可先调用 `EraConfigValidation.Validate(declaration, PackageConfig.ConfigDescriptor, inheritedEntries)` 检查上述声明式约束。字段类型检查仍需 `Compile`。

#### 跨实体引用与配置手册

为引用标明目标配置块，工作台就能检查键，编辑器也能按类型补全。下面的发货单引用仓库和道具。`set_cargo(north, box)` 的第一个参数是仓库键，第二个参数是道具键。

```csharp
[EraConfig("depot")]
public sealed partial class DepotConfig
{
    [EraConfigKey] public string Key { get; set; } = "";
}

[EraConfig("shipment")]
public sealed partial class ShipmentConfig
{
    [EraConfigField(Symbolic = true, Aliases = ["origin"])]
    [EraReference("depot")]
    public string? Start { get; set; }

    [EraConfigField(Symbolic = true, AllowRemoveVerb = true)]
    [EraReference("depot")]
    public List<string> Stops { get; } = [];

    [EraReference("depot", MapKey = true), EraReference("item")]
    [EraConfigMapVerb("set_cargo", SymbolicValue = true)]
    public Dictionary<string, string> Cargoes { get; } = [];

    [EraConfigField(Symbolic = true)]
    [EraAllowedValues("slow", "fast", IgnoreCase = true)]
    public string? Mode { get; set; }
}
```

```erc
shipment(order)
    set_origin(north)
    add_stops(north, south)
    remove_stops(north)
    set_cargo(north, box)
    set_mode(fast)

depot(north)
depot(south)
item(box)
```

在解析前把两个自定义类型都注册到工作台。嵌入式语言服务器的 `ConfigureCatalog` 也要注册相同描述符。`Symbolic` 控制是否允许裸标识符，`EraReference` 控制键对应的类型，两者可以独立使用。

```csharp
var workspace = EraWorkspace.Create("transport");
var catalog = workspace.Compiler.Catalog;
DepotConfig.RegisterToCatalog(catalog);
ShipmentConfig.RegisterToCatalog(catalog);
workspace.AddBuildString("orders.erc", source);
var report = await workspace.CheckAsync();
var blocks = catalog.ConfigDesugarCatalog.Descriptors.Values;
string manual = EraConfigDocumentation.ToMarkdown(blocks);
string index = EraConfigDocumentation.ToJson(blocks);
```

- 工作台先登记整个批次，再校验合并了默认值、继承和增删操作的结果。允许跨文件前向引用。同一处继承的缺失键只在原始位置报告一次 `ERA229`。编辑器保留源码中的引用位置，移除操作也能跟随重命名。
- `EraReference` 默认检查字符串标量、列表元素和映射值。`MapKey = true` 仅检查映射键。引用目标可用已注册的配置块别名，实体键按大小写精确匹配。默认即使目标目录为空也会报告缺失。确实允许单独加载部分数据时才使用 `AllowEmptyCatalog = true`。内置 `relations`、`schedule`、`connections` 保留了这一行为。
- `EraCompiler.Compile` 和 `EraConfigValidation.Validate` 不收集其他文件。每次只编译单个文件的宿主应额外运行一次包含全部数据的工作台检查。计算表达式仍由宿主求值。`FromConfigDecl` 只负责读取。
- 声明写错时，`ERAGEN009` 标在 C# 特性上。工作台不会加载未知程序集来猜测引用目标。可使用[生成器测试](../tests/EraScript.Tests/GeneratorDriverTests.cs)和[字段规则测试](../tests/EraScript.Tests/ConfigRuleTests.cs)检查修改。

命令行内置六种配置块和 `mod.erc`。运行 `ers schema chara` 阅读某个配置块，`ers schema --json --out build/config.json` 导出机器可读手册。JSON 按块和字段名排序，主字段只出现一次，别名放入 `aliases`。宿主扩展可直接将自己的描述符传给上面的两个导出方法。

内容过滤使用所有配置块共享的[结构动词](../src/EraScript/Config/ConfigTagVerbs.cs)。JSON 中的 `fileVerbs` 列出文件级的 `set_file_tags`，`verbs` 包含块级的 `set_event_tags`。两者都不写入 `fields`。生成的 `FromConfigDecl` 读取实体数据，宿主在读取前用 `result.GetVisibleConfigs(vm.EventFilter)` 选出可用实体。Mod 清单使用 `EraModManifest.FromErc` 读取内容标签。重新生成手册可执行 `dotnet run --project src/EraScript.Cli -- schema --out docs/CONFIG_REFERENCE.md`。

为独立语言服务提供类型时，用 `EraConfigSchema.Export(blocks)` 写入 [`erascript.schema.json`](LSP_AND_DEBUGGER.md#12-让自定义声明出现在语言服务中)。该格式保留结构化参数、复合动词、映射动词和字面量读取器标识。内置块由服务器提供。`EraConfigSchema.Parse` 只还原受支持的静态读取器，宿主委托和游戏业务逻辑留在原进程。可用[往返测试](../tests/EraScript.Tests/ConfigSchemaTests.cs)验证导出结果。

更新[内置配置参考](CONFIG_REFERENCE.md)时，从仓库根执行以下命令。

```powershell
dotnet run --project src/EraScript.Cli -- schema --out docs/CONFIG_REFERENCE.md
```

### 1.4 `[EraKojoHook]` & `[EraKojoLibrary]` — `.erk` 口上单点真源去糖、跨后端演出绑定与 LSP 元数据

`@TAGS("纯爱", "日常")` 是段头指令，由 `[EraKojoControlDirective]` 提供补全与说明。解析器将标签合并到段落和关联的钩子，运行时不会注册名为 `TAGS` 的事件。

自定义钩子可以继承 `EraScript.Kojo.EraTaggedHook`。源生成器读取基类中显式标有 `[EraKojoHookParam]` 的公开属性，生成 `TAGS` 的参数说明、`string[]` 签名和 `FromAttribute` 读取逻辑。内置钩子共用这个声明，菜单与随机分支的 `TAGS` 由 `[EraKojoMetaKey]` 划定作用域。标签值是游戏设置使用的稳定键，翻译台词时保留原值。参见[事件标签与玩家偏好](ERASCRIPT_SPEC.md#事件标签与玩家偏好)。

`@FRAGMENT` 与 `@LABEL` 来自控制指令描述符。`@FRAGMENT` 保留原文与固定翻译键，复用该片段不会重复导出词条。翻译时保留 `[@VOICE {clip}]` 里的命令和参数名。可以按译文调整命令与停顿的位置。

独立的 `.erk` 片段库按来源文件提取一次。`@IMPORT` 只引入指定的片段，片段内的 `{#key}` 仍在库中解析。翻译 `[@SHOW mei smile left & @VOICE bell]` 时保留两个 `@` 和同一对方括号，拆成两个标签会改为顺序播放。可组合的命令继续由 `AllowInline` 和 `StageEffect` 描述，编辑器高亮使用相同目录。

[场景组件](../src/EraScript/Kojo/Stage/EraSceneCommands.cs)用 `Names` 与 `AllowInline` 同时开放独立和句中写法。`ChangeScene` 和 `AnimateCharacter` 的预设、秒数由 `EraStageCue` 统一解释。翻译时保留角色键、预设、时长和并行关系。`Wait` 与 `Pause` 也由描述符标明，静态预览据此识别字面量等待和确认。

镜头和走位沿用同一生成组件。`FrameCamera` 与 `MoveCharacter` 控制舞台投影、资源分类和并行冲突。保留 `[@MOVE mei right & @CAMERA right 1.15]` 的演员、位置、焦点和数字。纯演出用 `@PRESET`，需要台词和流程时用 `@FRAGMENT`。翻译词条归属实际写台词的文件。

资源参数的类别由生成描述符的 `StageEffect` 决定。预览器和编辑器共用 [ResourceSlots](../src/EraScript/Visual/ErkStageResources.cs)，新增同类命令或别名时无需另写补全表。`erascript.actorConfigKinds` 指定参与剧本提示的额外实体类型。完整字段校验仍使用生成的 `RegisterToCatalog`。见[角色与资源补全](LSP_AND_DEBUGGER.md#角色与资源补全)。

`@STATE`、`@LET`、`@SET` 和 `@PRESET` 通过 `EraKojoControlDirective` 进入编译器和编辑器。预设的命令取自 `SupportsInline`，沿用参数数量和舞台时长校验。组合预设的 `@CALL` 复用段落参数绑定。`@LET` 与 `@STATE` 的值随执行变化，译文保留 `{cups}` 这种名称。状态名同时是快照键，状态声明和预设调用本身不产生翻译词条。翻译键与资源键应保持稳定。配音、美术等资源的可用语言通过 [Locales 清单](LSP_AND_DEBUGGER.md#静态资源检查)管理，语言回退见[宿主接入](CSHARP_INTEROP.md)。

`@FACE` 与 `@LOOK` 分别声明 `ChangeExpression` 和 `ChangeAppearance`，共用角色冲突和时长校验。翻译时保留同组指令、表情键、外观键与转场键。分支报告中的选项正文和锁定原因沿用脚本所属文件的 `@TEXT`。

行内命令默认关闭。`[EraKojoCommand("DING", AllowInline = true, ArgumentStyle = EraKojoArgumentStyle.Names)]` 可把名称参数交给宿主。无参命令也可开启。`SupportsInline` 同时检查指令可见性和参数格式。源生成器追踪 `AllowInline` 的单独变更，编译、播放器、补全和三种高亮产物均使用同一份描述符。检查 [增量生成](../tests/EraScript.Tests/GeneratorDriverTests.cs)和[播放顺序](../tests/EraScript.Tests/KojoInlineActionTests.cs)。

`@ALIAS` 使用 `EraKojoDirectiveKind.SpeakerAlias`，由 [内置口上库](../src/EraScript/Kojo/EraBuiltInKojo.cs)提供名称和补全。别名在发言位置还原成角色 ID，翻译上下文保留实际角色。`@RANDOM` 的权重和条件沿用 `RandomCase` 元数据，简写的每一句也独立提取。

`@KOJO greet(guest: string)` 里写 `mei: 早安，{guest}。 [ID: visit, VOICE: hello]`，翻译原文保留 `{guest}`。多次调用复用同一条译文。`ID` 用于稳定键，`VOICE` 指向可复用的配音，语言回退由[宿主](CSHARP_INTEROP.md)决定。

内置 `.erk` 的结构与控制指令、五种口上钩子（`EraTalkHook` / `EraEventHook` / `EraCommandHook` / `EraDailyHook` / `EraKojoAttrHook`）、6 项 `@CHOICE` / `@CASE` 元数据键、8 项行内节奏标签、通用舞台命令（`@TRANS` / `@TOAST` / `@BGM` / `@BG` / `@SFX` / `@SE` / `@CAMERA_ZOOM`）以及下游宿主扩展的口上钩子与演出指令，统一由 `EraKojoGenerator` 编译期生成单点真源描述符与运行时绑定：

```csharp
using EraScript.Attributes;

[EraKojoHook("DUEL_TURN", CanonicalName = "DuelTurn", Aliases = ["决斗回合"], DefaultContextTypeName = "DuelTurnContext")]
public sealed partial class DuelTurnHook
{
    [EraKojoHookParam("PHASE", PositionalIndex = 0, Detail = "回合阶段标识")]
    public string Phase { get; set; } = "";

    public int Priority { get; set; }
    public bool Critical { get; set; }
}

[EraKojoLibrary]
[EraKojoMetaKey("COST", "cost", Targets = EraKojoMetaTarget.Choice, Detail = "选项消耗的行动点数")]
[EraKojoPacingTag("[dramatic]", "dramatic", Detail = "戏剧高潮停顿标签")]
public sealed partial class DuelStageCommands
{
    [EraKojoCommand("CUTIN", Localized = true, Aliases = ["特写"], Detail = "召唤特写横幅")]
    public void Cutin(string bannerText, string portrait = "default") =>
        Console.WriteLine($"{portrait} / {bannerText}");

    [EraKojoCommand("WAIT_BEAT", Detail = "异步等待演出节拍")]
    public async ValueTask<int> WaitBeatAsync(int beats = 1, CancellationToken ct = default)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100 * beats), ct);
        return beats;
    }
}
```

将下面的片段放在宿主的异步方法中，导入 `EraScript.Runtime`、`EraScript.Semantics` 和 `Lua`。`DefaultContextTypeName` 指向已注册的类型，宿主在触发时传入实际上下文。

```csharp
static void Configure(HostTypeCatalog catalog)
{
    catalog.RegisterType("DuelTurnContext", new HostObjectType(
        "DuelTurnContext", new Dictionary<string, EraType> { ["turn"] = EraType.Int }));
    DuelTurnHook.RegisterToCatalog(catalog);
    DuelStageCommands.RegisterToCatalog(catalog);
}

using var rt = new EraRuntime();
Configure(rt.Compiler.Catalog);
var commands = new DuelStageCommands();
commands.InstallToLua(rt.State);
var (compiled, _) = await rt.LoadKojoAsync("""
    @DUEL_TURN("battle", PRIORITY: 350, CRITICAL: true)
    @KOJO opening
        @特写 "回合开始", "banner"
        @WAIT_BEAT 1
    """, "kojo/opening.erk");
var context = new LuaTable { ["turn"] = 1 };
int fired = await rt.Hooks.InvokeAsync(rt.State, "DuelTurn", [context]);
Console.WriteLine(fired);
```

运行后先打印 `banner / 回合开始`，再打印 `1`。`@决斗回合` 和 `@DUEL_TURN` 归一为 `DuelTurn`，`DuelTurnHook.FromAttribute` 可从函数的 `EraAttribute` 读取位置参数与命名参数。`Localized = true` 使 `@CUTIN` 和别名的文本进入 `compiled.ParaTranzEntries`。

- 换用 `EraEngine` 时调用 `Configure(engine.Compiler.Catalog)`、`commands.InstallToBackend(engine.Backend)`，并通过后端创建上下文表。对应测试见 [ErkKojoTests.cs](../tests/EraScript.Tests/ErkKojoTests.cs)。
- `[EraKojoMetaKey]` 将 `@CHOICE "rest" 休息 [COST: 10]` 中的值传给 `ask` 的选项字段 `cost`。扣费、节奏标签 `[dramatic]` 的具体呈现由宿主决定。`[EraKojoControlDirective]` 描述已有控制流类别，新增控制流语义还需要解析器支持。
- 内置 [EraBuiltInKojoLibrary 与 EraCommonStageCommands](../src/EraScript/Kojo/EraBuiltInKojo.cs) 使用 `SchemaOnly = true`。例如 `@BGM "theme"` 会生成 `bgm("theme")` 调用，宿主需要提供可调用的 `bgm`。可用 `EraBuiltInKojo.RegisterCommonStageGlobalsIfMissing(catalog)` 补齐缺失的静态签名。

#### 可复用的剧本参数写法

[四组演出组件](../src/EraScript/Kojo/Stage/)使用 `[EraKojoLibrary(BuiltIn = true)]`，通过生成的 `InstallToBackend` 安装实例。自定义命令可以直接选用 `EraKojoArgumentStyle`，无需修改解析器、指令列表或 LSP。

```csharp
[EraKojoLibrary]
public sealed partial class SignCommands
{
    [EraKojoCommand("SIGN", ArgumentStyle = EraKojoArgumentStyle.Text, Localized = true,
        SnippetWithoutAt = "SIGN ${1:今日休业}")]
    public void Sign(string text) => Console.WriteLine(text);
}
```

- `Script` 为默认值，参数使用表达式和逗号分隔，保留现有指令行为。
- `Text` 把指令后的正文作为一个字符串字面量。`@SIGN 今天 18:00 打烊` 保留内部空格，`Localized = true` 将整行加入翻译表。
- `Names` 把空白分隔的名称作为多个字符串字面量，适合角色、表情和资源 ID。声明对应数量的字符串参数，尾部可选参数可使用默认值。
- 对上述写法均可用紧接指令的括号传递表达式。`@SIGN(message)` 读取变量，`@SIGN (message)` 显示带括号的原文。指令参数数量按生成签名校验。`StageEffect` 可让自定义命令复用预览语义。
- 省略 `SnippetWithoutAt` 时，生成器按参数写法生成补全。正文和名称直接插入占位符，多个名称之间用空格。脚本参数用逗号分隔，字符串保留引号。

注册 `SignCommands.RegisterToCatalog(rt.Compiler.Catalog)` 后调用 `new SignCommands().InstallToBackend(rt.Backend)`。嵌入式语言服务也要注册该目录。测试见 [KojoStageTests](../tests/EraScript.Tests/KojoStageTests.cs) 与 [生成器增量测试](../tests/EraScript.Tests/GeneratorDriverTests.cs)。

可视化编解码器的 `FromSource` 接受目录参数。嵌入式语言服务使用 `new EraLspWorkspace { ConfigureCatalog = Configure }`。独立进程与已生成的语法文件不会自动读取游戏的目录，详见 [LSP 指南](LSP_AND_DEBUGGER.md)。

---

### 1.5 生成期诊断和回归验证

`ERAGEN` 诊断出现在 C# 项目构建阶段。可从宿主声明或注册入口定位冲突。

| 编号 | 处理方式 |
| --- | --- |
| `ERAGEN001` | 给需要扩展的宿主类型加 `partial` |
| `ERAGEN002` | 使用支持的顶层类型和签名，辅助方法加 `[EraIgnore]`。注册入口应为静态类 |
| `ERAGEN003` | 用 `[EraName]` 区分同名导出，或将不同领域放在独立注册组 |
| `ERAGEN004` | 将 `ref`、`out` 等引用参数改为返回值 |
| `ERAGEN005` | 消除重复的配置字段或别名 |
| `ERAGEN006` | 为存档模型提供可映射的公共构造函数 |
| `ERAGEN007` | 避免重复的口上指令、钩子和别名 |
| `ERAGEN008` | 将多维数组换为嵌套的一维数组，移除无法序列化的引用结构 |
| `ERAGEN009` | 检查字段形状、区间顺序、负长度、重复选项，以及同一引用位置是否声明了多个目标 |

[GeneratorDriverTests](../tests/EraScript.Tests/GeneratorDriverTests.cs) 通过 Roslyn 跟踪输出缓存，检查无关编辑、声明变更和批量模型中的单项变更。[GeneratedContractsTests](../tests/EraScript.Tests/GeneratedContractsTests.cs) 验证实际的参数、序列化、约束、注册和跨 VM 调用。

## 2. Jai 风格编译工作台（`EraWorkspace` & `build.ers`）

### 2.1 纯 C# 构建流水线

```csharp
var ws = EraWorkspace.Create("core_pack", new EraWorkspaceOptions
{
    BaseDirectory = "./content",
    OutputDirectory = "./dist",
    TargetLua = LuaTarget.Lua54,
    EmitLuaFiles = true,
    StrictFileSeparation = true, // .erc 角色/配置 · .erk 口上 · .ers 通用脚本严格分层
});

ws.Define("MASTER_LP", 8000L);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.ParaTranzJson);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GettextPo);
ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GodotCsv);
ws.AddDataDirectory("data");          // *.erc（Xmake 风格角色与静态数据，最先编译，自动同步 talent/chara/flag 白名单）
ws.AddScriptDirectory("scripts");     // *.ers（通用库与逻辑）
ws.AddKojoDirectory("kojo");          // *.erk（口上与演出钩子）
// 也可以直接 ws.AddBuildDirectory(".") 递归收集三个扩展名，仅用于不含构建脚本和生成器的源码根目录。

ws.OnMessage(msg =>
{
    if (msg.Kind == EraWorkspaceMessageKind.FileParsed && Path.GetFileName(msg.FilePath) == "main.ers")
    {
        // 编译期间动态注入代码（对齐 Jai add_build_string）
        ws.AddBuildString("generated/meta.ers", "export const BUILD_TAG = \"v1\"");
    }
});

var report = await ws.BuildAsync();
```

### 2.2 用 Xmake 风格 `build.ers` 编写声明式构建与元编程脚本

推荐使用无状态泄漏的 Xmake 风格声明式 `build.ers`（同时兼容底层 `Workspace.*` 编程式 API）：

```ers
set_project("starlight_cafe")
set_version("0.2.0")
set_target_lua(LuaTarget.Lua54)
set_outdir("dist", true)

add_rules(EraRule.StrictRoles, EraRule.EmitAnnotations, EraRule.EmitMeta)
add_defines({ MASTER_LP: 8000 })

includes("generators/auto_snapshot.ers")

target("core")
    add_files("data/**/*.erc", "scripts/**/*.ers", "kojo/**/*.erk")
    add_generators(EraGenerator.AutoSummary, EraGenerator.ErcCatalog, "auto_snapshot")
    add_i18n(I18n.Json, I18n.Po, I18n.Csv, I18n.Tsv, I18n.GodotCsv)
target_end()
```

---

在仓库根运行 `dotnet run --project example/EraScript.Example.csproj` 可验证包含 `includes` 的完整构建脚本。宿主可先 `UseWorkspace(contentRoot)`，再调用 `RunBuildScriptAsync(buildScriptPath, outputDirectory)`。未显式返回报告时会自动调用 `build_all()`。同时检查脚本编译结果和报表的 `success` 字段。需要给内容编译器注入上述自定义描述符时，直接创建带 `Catalog` 的 `EraWorkspaceOptions`。

## 3. 多格式本地化编解码（`LocalizationCodec`）

### 声明可翻译的配置字段

在宿主的 `[EraConfig]` 类型中标记展示字段，生成器会把选择写入 `ConfigDescriptor.Fields`。先调用 `Notice.RegisterToCatalog(compiler.Catalog)`，再编译配置。单文件和工作台共用相同的提取规则。

```csharp
[EraConfig("notice")]
public sealed partial class Notice
{
    [EraConfigKey] public string Key { get; set; } = "";
    [EraConfigField(Localized = false)] public string Name { get; set; } = "";
    [EraConfigField(Localized = true)] public string Body { get; set; } = "";
    [EraConfigField(Localized = true)] public List<string> Lines { get; set; } = [];
    [EraConfigField(Localized = true)] public Dictionary<string, string> Captions { get; set; } = [];
}
```

```lua
notice("harbor")
    set_name("dock_notice")
    set_body("您好，{name}")
    set_lines(["一", "二"])
    set_captions({ dawn: "早上", night: "夜晚" })
```

`notice.harbor.body` 保存整句。数组按源码位置从 1 编号，例如 `notice.harbor.lines.2`。映射使用原键，例如 `notice.harbor.captions.dawn`。字段别名沿用规范字段名。只访问直接字符串字面量，跳过展开项、动态表达式和嵌套结构。调整数组顺序后请重新核对各索引对应的原文。

`Localized = false` 排除字段。省略该属性时，编译器仍提取 `name`、`call_name`、`nickname`、`title`、`bio`、`desc`、`label` 标量和 `labels` 映射值。宿主可在回填时指定 `includeConventions: false`，只处理明确标记为 `true` 的字段。

使用[配置文本映射](../src/EraScript/Localization/EraConfigLocalization.cs)回填已校验的翻译。下面的 `source` 是上例的 `ConfigDecl`，`translations` 是已注册译文的 `EraTranslationCatalog`。

```csharp
var display = EraConfigLocalization.Map(source, Notice.ConfigDescriptor,
    (field, _) => translations.Resolve($"notice.{source.Key}.{field}", "ja-JP", "zh"));
var notice = Notice.FromConfigDecl(display);
```

回调可读取原始字面量和源位置，返回 `null` 表示保留当前文字。只复制有改动的节点。脚本条件、存档标识和游戏规则应继续读取原始声明。见[字段与回填测试](../tests/EraScript.Tests/ConfigLocalizationTests.cs)和[生成器增量测试](../tests/EraScript.Tests/GeneratorDriverTests.cs)。


### 增量维护译文

从最新构建导出原文表，再与每种语言自己的译文表比较。用 `ers build example/content --out example/bin/i18n` 可以从仓库根执行示例的 `build.ers`，相对引入文件按脚本目录定位。`status`、`diff`、`check` 和 `sync` 的第一个文件都是当前原文，第二个文件是已有译文。旧命令 `validate 译文 [原文]` 保持原参数顺序。

```powershell
ers i18n status source.json ja.json
ers i18n diff source.json ja.json --json
ers i18n check source.json ja.json --allow-missing
ers i18n sync source.json ja.json --out build/ja.json --review build/ja.review.json
ers i18n check source.json build/ja.json
```

| 命令 | 结果 |
|---|---|
| `status` | 只打印统计。覆盖率按当前原文中可用的条数计算，空原文表为 100%。 |
| `diff` | 按原文顺序列出所有未就绪的键，再按旧表顺序列出移除的键。对照原文、旧译和诊断。 |
| `check` | 严格检查通过返回 0，未通过返回 1。`--allow-missing` 允许新增和空译文，仍拒绝未复核的原文变更、无效译文和已移除键。 |
| `sync` | 按当前原文顺序写新表，并输出待复核项。可用 `--review` 单独保存这些条目的旧译、旧原文、上下文、阶段和诊断。 |

四条命令都支持 `--json`，报告包含 `command`、`success`、`summary` 和 `items`。`success` 表示本次命令是否成功，只有 `check` 将翻译完整性作为退出条件。`diff` 包含所有差异，`status` 的 `items` 为空，`check` 只列阻塞项，`sync` 只列复核项。不能读取的文件、重复键和参数错误写到标准错误并返回 1。

| 状态 | 判定 | 同步后的有效表 |
|---|---|---|
| `ready` | 同键、原文一致、译文非空且校验通过 | 沿用译文和 `stage`，使用最新上下文 |
| `added` | 当前键在旧译文表中不存在 | 空译文 |
| `untranslated` | 原文相同，译文为空或仅空白 | 空译文 |
| `changed` | 同键但原文不同 | 空译文，旧译留待复核 |
| `invalid` | 原文相同，译文的占位符或标签不符 | 空译文，报告 `ERA302` 或 `ERA303` |
| `removed` | 旧键在当前原文中不存在 | 不写入新表，保留复核记录 |

每个键只计入一个状态。`summary.missing` 等于 `added + untranslated`，`total` 排除 `removed`。原文变化同时引发占位符错误时，状态为 `changed`，诊断仍附在条目上。未分发完整模板的语言包会有较多 `added`，这个数字只反映当前两份文件之间的差异。键按大小写精确匹配，重命名视为移除和新增，不通过相似文本猜测对应关系。

`sync` 只对 `ready` 保留可用译文，空译文的 `stage` 归零。输出与复核报告必须使用不同路径，且均不得覆盖输入文件。已有输出会被替换。复核报告是工作文件，应放在游戏语言目录之外。保留旧译文包和报告，人工核对变更后将确认的文字填入新表，再用严格的 `check` 验收。`--allow-missing` 适合检查部分译文，不能证明复核已经完成。不要用 `resolve` 填过回退文字的发行表统计覆盖率。

文件扩展名决定编解码器，支持 ParaTranz JSON、单数 PO、CSV、TSV 和 `.godot.csv`。比较时使用严格读取，CSV 和 TSV 需要 `key`、`original`、`translation` 表头，Godot 表只接受 `keys`、原文和一种译文三列。同步到 PO 或 Godot 表时可传 `--locale ja`，Godot 原文列可传 `--source-locale zh`。默认目标语言是 `en`，原文语言是 `zh_CN`。Godot 表只承载键和双语文本，需保留上下文和阶段时请选择其他格式。

```csharp
var catalog = new EraTranslationCatalog(sourceEntries);
var comparison = catalog.Compare(previousEntries);
var needsReview = comparison.Items.Where(row => row.NeedsReview);
var synchronized = comparison.Synchronize();
bool readyForRelease = comparison.Summary.Passes();
```

[比较模块](../src/EraScript/Localization/EraTranslationComparison.cs)不修改传入的表，也不注册运行时语言。查看[比较测试](../tests/EraScript.Tests/TranslationComparisonTests.cs)、[命令行测试](../tests/EraScript.Tests/TranslationCliTests.cs)和[咖啡馆示例](../example/README.md#更新译文)。

### 按语言合并译文

```powershell
ers i18n validate fr.csv source.json
ers i18n resolve source.json --locale fr-CA --pack fr=fr.csv --pack en=en.po --fallback-locale en --out release.json
```

`validate` 的第一个文件提供译文，第二个文件提供当前原文。省略原文文件时按译文包内的原文校验。`resolve` 按源文件的键、上下文和顺序合成一份完整表。上例逐键查找 `fr-ca`、`fr` 和 `en`，空译文继续回退，全部缺失时使用原文。`--pack` 可以重复传入不同的语言，参数顺序不影响优先级。若输出为 `.godot.csv`，用 `--source-locale` 指定原文列的语言标签，默认 `zh_CN`。输出路径要与输入文件区分开。

[EraTranslationCatalog](../src/EraScript/Localization/EraTranslationCatalog.cs) 的 `AddLocale` 先检查整包，再登记。重复的语言或键、原文中不存在的键、占位符丢失和演出标签不符均会导致失败。`Resolve(key, locale, fallbackLocale)` 查询单条，未知键返回 `null`。`ResolveAll` 输出整份表，交给 `LocalizationCodec.Serialize` 即可保存。[咖啡馆示例](../example/README.md#合并语言包)展示从构建产物开始的完整流程。

### 宿主在演出计划生成后翻译

先确定翻译发生在哪一步。`EraWorkspace` 从源码提取模板，保留 `{#reply}`、段落参数和句内标签。宿主也可以先生成 [EraDialoguePlan](../src/EraScript/Kojo/Playback/EraDialoguePlan.cs)，再按可见文字分段导出。两种流程的键、占位符和原文可能不同。译者应使用对应工具导出的模板。

例如 EgoPro 工作台用 `--export-text '@base'` 或 `--export-text ryugu_sisters` 单独导出内容包。`scripts/scenes/welcome_ryugu.erk:line.welcome.chorus.1` 指向合说台词的第一段可见文字。此时 `{#reply}` 已展开，玩家占位符仍需保留。`--locale ja-JP --scene welcome_ryugu --preview` 可检阅结果。这些选项属于下游工作台。

EgoPro 的配置键额外带有包内来源路径。`--card 90001001 --locale ja --preview` 检查扩展卡片的效果序号，`--activity shop --locale ja --preview` 检查活动说明。显式 `AS` 署名单独使用 `line.<ID>.speaker`，角色 ID 和原始演出计划保持稳定。

宿主先按包校验来源路径，需要识别过期原文时再逐条比对 `Original`。`EraTranslationCatalog` 以调用方传入的当前原文为准，按键校验并合并各语言。只替换 `EraDialogueStepKind.Text`，保留动作、等待和语音步骤。用原始计划计算 `EraDialogueCursor.ContentKey`，可在切换语言后恢复原有阅读位置。

### 设计稳定的翻译键


`@TEXT` 是 `EraKojoDirectiveKind.TextBlock` 对应的顶层指令，声明位于 [EraBuiltInKojo.cs](../src/EraScript/Kojo/EraBuiltInKojo.cs)。[解析器](../src/EraScript/Parsing/ErkKojoParser.Text.cs)保留正文和段头位置。[翻译提取](../src/EraScript/Localization/ParaTranzExtractor.cs)把多行正文作为一条词条处理。

每个 `@TEXT` 分组条目单独提取。`@TEXT reply: 在店里等你` 提供一条译文，`mei: 我选「{#reply}」。` 提供另一条。译者可以移动 `{#reply}`，请保留键名。原文内容的修改不会改变引用它的台词模板。静态文案按文件解析，打包前需要重新编译。参见[跨后端与打包测试](../tests/EraScript.Tests/KojoManagedTextTests.cs)。

`@KOJO` 中的连续发言按实际台词行提取。`mei.smile:` 这样的发言块标题不产生词条，正文的说话人和表情会写入各自的上下文。见[连续发言测试](../tests/EraScript.Tests/KojoSpeakerTests.cs)。

合说 `mei,lin.smile: 出发！ [AS: 两人, LOG: false]` 只提取一次正文，上下文保留按顺序排列的角色 ID。`AS` 是直接显示的字面量，不单独提取。需要按语言解析角色名时省略它，由宿主按 ID 组合。`LOG` 不影响翻译。隐藏选项也会静态提取。

给台词附加 ` [ID: station.ticket]` 后，`kojo/mei/port.erk` 中的翻译键为 `kojo.mei.port.line.station.ticket`。普通文件使用 `<文件主名>.line.<ID>`。移动文件、改变文件主名或变更角色目录时仍要迁移前缀。无 ID 的旧台词继续使用原有哈希。行末参数不进入译文，句内标签保留。`@TEXT` 的键命名规则独立。

用 `[EraKojoMetaKey("WINDOW", "window", Targets = EraKojoMetaTarget.Dialogue, ValueIsExpression = false)]` 扩展台词选项。`DialogueValue` 可设为 `Text`、`Identifier`、`PositiveNumber`、`Boolean`。宿主从发言选项的 `window` 读取值。用 `[EraKojoPacingTag("[beat]", "beat", Effect = EraKojoPacingEffect.Beat)]` 注册自定义短停顿。未指定 `Effect` 时，播放器将标签内容作为 `Tag` 返回。两者都在 `[EraKojoLibrary]` 上声明，注册目录后再创建播放器。示例见[元数据与播放契约测试](../tests/EraScript.Tests/KojoDialoguePlaybackTests.cs)。

例如 `kojo/aria/opening.erk` 的 `@TEXT greeting` 生成 `kojo.aria.opening.text.greeting`。普通路径 `scripts/text/lobby.erk` 的 `@TEXT title.line` 生成 `lobby.text.title.line`。文件名和角色目录参与翻译键，改正文或移动段落行号不会改变键。合并不同目录时留意同名文件的翻译键冲突。

| 格式 (`LocalizationFormat`) | 扩展名 | 适用场景 |
| :--- | :--- | :--- |
| `ParaTranzJson` | `.paratranz.json` | paratranz.cn 社区协作翻译平台 |
| `GettextPo` | `.po` | Poedit / Weblate / Crowdin / Godot 4 原生 PO 导入（`msgctxt` 承载唯一 key） |
| `Csv` | `.csv` | RFC 4180 标准表格（Excel / Google Sheets，完整支持跨行与引号） |
| `Tsv` | `.tsv` | 制表符分隔表（命令行工具与轻量编辑器） |
| `GodotCsv` | `.godot.csv` | Godot 4 原生 `keys,zh_CN,en` 翻译表 |

使用 `LocalizationCodec.ValidateTranslations(entries)` 可自动校验译文是否遗漏或拼错 `{placeholder}` 与 `[tag]`（输出 `ERA302` / `ERA303`）。
