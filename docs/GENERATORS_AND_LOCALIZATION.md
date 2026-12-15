# Roslyn 零反射源生成器、工作台与多格式本地化指南

---

## 1. Roslyn 增量源生成器（`EraScript.Generators`）

宿主编译时，Roslyn 从 C# 声明生成绑定、描述符和读取器。构建内容时，`EraWorkspace` 还可以用 `generator(...)` 读取脚本 AST 并生成 `.g.ers`。两者的运行时机和输入不同，分别见 [C# 生成器源码](../src/EraScript.Generators/) 和 [示例构建脚本](../example/content/build.ers)。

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

编译器和工作台针对可静态读取的值报告 `ERA222`。动态表达式和无法静态确定长度的展开项仍由宿主在执行后检查。直接读取 AST 时，可先调用 `EraConfigValidation.Validate(declaration, PackageConfig.ConfigDescriptor, inheritedEntries)` 检查上述声明式约束。字段类型检查仍需 `Compile`。

### 1.4 `[EraKojoHook]` & `[EraKojoLibrary]` — `.erk` 口上单点真源去糖、跨后端演出绑定与 LSP 元数据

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
