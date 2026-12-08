# Roslyn 零反射源生成器、工作台与多格式本地化指南

---

## 1. Roslyn 增量源生成器（`EraScript.Generators`）

在消费工程中添加 Analyzer 引用：

```xml
<ProjectReference Include="..\EraScript.Generators\EraScript.Generators.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false" />
```

### 1.1 `[EraModule]` — 自动导出命名空间模块

只需在类上贴 `[EraModule]`（自动去掉 `Era` 前缀与 `Module` 后缀，例如 `AudioModule` → `Audio`），所有 `public` 方法自动转为 `.ers` 的 `snake_case`（自动剥离 `Async` 后缀），无需逐个成员写特性：

```csharp
using EraScript.Attributes;

[EraModule]
public sealed partial class AudioModule
{
    public void PlayBgm(string trackId, double volume = 0.8) { ... }        // -> Audio.play_bgm

    public async ValueTask WaitFadeAsync(double seconds, CancellationToken ct) // -> Audio.wait_fade
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
    }

    [EraIgnore]
    public void InternalReset() { ... } // 不暴露给脚本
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

源生成器会自动生成：
- `RecipeConfig.ConfigDescriptor`（`EraConfigKindDescriptor`）与 `RecipeConfig.RegisterToCatalog(catalog)`：一次性将配置块名称、多语种别名、`Symbolic` 免引号符号字段、数组/映射集合动词、`[EraConfigCompositeVerb]` 复合动词、`[EraConfigMapVerb]` 单项键值动词、`RegistryName` 强类型全局注册表（如 `.ers` 中的 `Recipes.latte.price`）以及 LSP 悬停文档/参数签名/代码片段同步给 `ErcXmakeDesugarer`、`HostTypeCatalog`、`ErcVisualCodec` 与 `EraLspFeatures`；
- `RecipeConfig.FromConfigDecl(ConfigDecl, IEnumerable<ConfigEntry>? inheritedDefaults)` 与 `ApplyConfigEntries(...)`：零反射将去糖后的 `.erc` AST（含 `defaults(...)` 与 `set_*`/`add_*`/`remove_*` 增量集合操作）直接反序列化为强类型 C# 对象。

### 1.4 `[EraKojoHook]` & `[EraKojoLibrary]` — `.erk` 口上单点真源去糖、跨后端演出绑定与 LSP 元数据

内置 `.erk` 语言全部 16 项结构/控制指令、5 大口上钩子（`EraTalkHook` / `EraEventHook` / `EraCommandHook` / `EraDailyHook` / `EraKojoAttrHook`）、6 项 `@CHOICE` / `@CASE` 元数据键、8 项行内节奏标签、通用舞台命令（`@TRANS` / `@TOAST` / `@BGM` / `@BG` / `@SFX` / `@SE` / `@CAMERA_ZOOM`）以及下游宿主扩展的口上钩子与演出指令，统一由 `EraKojoGenerator` 编译期生成单点真源描述符与运行时绑定：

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
    public void Cutin(string bannerText, string portrait = "default") { ... }

    [EraKojoCommand("WAIT_BEAT", Detail = "异步等待演出节拍")]
    public async ValueTask<int> WaitBeatAsync(int beats = 1, CancellationToken ct = default) { ... }
}
```

源生成器会自动生成：
- `[EraKojoHook]` → `HookDescriptor`、`RegisterToCatalog(catalog)` 与零反射 `FromAttribute(EraAttribute)`：在 `.erk` 中直接编写 `@DUEL_TURN("battle", PRIORITY: 350, CRITICAL: true)` 或 `@决斗回合(...)`，自动注入 `ctx: DuelTurnContext`，同步 `EraFormatter` 顶层对齐、`ErkVisualCodec` 段落特性与 LSP 补全/悬停/参数签名；
- `[EraKojoLibrary]` → `KojoDescriptor`、`RegisterToCatalog(catalog)`、`InstallToLua(LuaState)` 与跨后端 `InstallToBackend(IEraLuaBackend)`：在 `.erk` 中直接编写 `@CUTIN "黑魔导女孩，登场！", "dmg_cutin"` / `@特写 "..."` / `@WAIT_BEAT 2`、`@CHOICE "atk" 发动攻击 [COST: 50]` 与 `[dramatic]`，自动去糖为强类型函数调用、纳入 `ParaTranzExtractor` 本地化词条提取并实时共享给三端语法高亮器与 `EraLspFeatures`。

---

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
// 也可以直接 ws.AddBuildDirectory("content") 一次自动发现 .erc / .ers / .erk 并按分层顺序编译！

ws.OnMessage(msg =>
{
    if (msg.Kind == EraWorkspaceMessageKind.FileParsed && msg.FilePath == "main.ers")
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

## 3. 多格式本地化编解码（`LocalizationCodec`）

| 格式 (`LocalizationFormat`) | 扩展名 | 适用场景 |
| :--- | :--- | :--- |
| `ParaTranzJson` | `.paratranz.json` | paratranz.cn 社区协作翻译平台 |
| `GettextPo` | `.po` | Poedit / Weblate / Crowdin / Godot 4 原生 PO 导入（`msgctxt` 承载唯一 key） |
| `Csv` | `.csv` | RFC 4180 标准表格（Excel / Google Sheets，完整支持跨行与引号） |
| `Tsv` | `.tsv` | 制表符分隔表（命令行工具与轻量编辑器） |
| `GodotCsv` | `.godot.csv` | Godot 4 原生 `keys,zh_CN,en` 翻译表 |

使用 `LocalizationCodec.ValidateTranslations(entries)` 可自动校验译文是否遗漏或拼错 `{placeholder}` 与 `[tag]`（输出 `ERA302` / `ERA303`）。
