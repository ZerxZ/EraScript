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
