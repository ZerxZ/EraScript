# EraScript 与现有 Lua 生态双向互操作指南（`.luarc.json` / EmmyLua / 纯 `.lua`）

EraScript 不发明封闭的 `.d.ers` 专有声明格式，而是直接打通 **标准 LuaLS / EmmyLua（`---@meta`）与 `.luarc.json`**，支持：
1. 在 `.ers` 中直接 `import` 现有有注解或无注解的 `.lua` 模块并自动获得静态类型推导；
2. 将 `.ers` / `.erc` 导出的类、记录、枚举与全局 Schema 反向生成内联 EmmyLua 注解、`meta/<name>.meta.lua` 与 `.luarc.json` 供原生 `.lua` 消费。

完整可运行示例见：[example/content/lua_interop/](../example/content/lua_interop/)。

---

## 1. 读取 `.luarc.json` 与 `.lua` 库（Lua → EraScript）

### 1.1 读取项目配置

从仓库根运行 `dotnet run --project example/EraScript.Example.csproj`。第 4 段读取 [LuaLS 配置](../example/content/lua_interop/.luarc.json)，由 `workspace.library` 找到 `lua` 子目录。以下工作台片段使用 `EraScript.Workspace`。

```csharp
var ws = EraWorkspace.Create("lua_interop", new EraWorkspaceOptions
{
    BaseDirectory = Path.GetFullPath("example/content/lua_interop"),
    OutputDirectory = Path.GetFullPath("dist/lua_interop"),
    EmitLuaFiles = true,
    EmitLuaAnnotations = true,
    EmitMetaLuaFile = true,
    EmitLuaRcJson = true
}).UseLuaRc(".luarc.json", loadStdLib: false)
  .AddScriptDirectory("scripts");
var report = await ws.BuildAsync();
```

`UseLuaRc` 读取 `runtime.version` 并更新工作台目标。`loadStdLib: false` 保留项目库分析，同时跳过 Lua 内置库签名。如果没有 LuaLS 配置，可以调用 `ws.AddLuaLibrary("lua")`。`build.ers` 中相应的入口为 `use_luarc(".luarc.json")` 和 `add_lua_lib("lua")`，前者采用默认签名加载策略。

[order_service.ers](../example/content/lua_interop/scripts/order_service.ers) 同时导入带注解和无注解的模块。

```ers
import { calc_discount, format_tag, TAX_RATE } from "../lua/legacy_pricing.lua"
import { round_int, join_two } from "../lua/plain_utils.lua"
import { sum_legacy_scores } from "./hybrid_migration.ers"
```

运行时还要解析这些相对路径。[示例宿主](../example/Program.cs) 使用 `UseModuleResolver` 加载模块，并让 [report_consumer.lua](../example/content/lua_interop/report_consumer.lua) 消费编译产物。使用 Mod 挂载时应复用[分层文件系统](MODDING_AND_SECURITY.md)。

### 1.2 自动类型推导能力（`LuaAnnotationLoader`）
- **带 EmmyLua / LuaLS 注解的 `.lua`**：识别 `---@class`、`---@field`、`---@alias`、`---@param`、`---@return`、`---@type`。
- **纯无注解 `.lua` 模块**：自动扫描 `local M = {}` / `function M.calc(a, b)` / `return M`，从函数体算术、比较、字符串拼接与返回分支静态推导参数与返回类型！
- **沙箱内置库白名单**：默认保持零 Lua 标准库沙箱；`loadStdLib` 默认为 `true`。存在 `runtime.version` 或 `runtime.builtin` 时可加载内置库签名。类型目录不会在 VM 中打开标准库。

---

## 2. 导出 EmmyLua 注解与 `.luarc.json`（EraScript → Lua）

在 `build.ers` 中添加内置规则即可一键产出标准 LuaLS 元数据：

```ers
add_rules("era.emit_annotations", "era.emit_meta")
```

使用 `era.emit_meta` 时同时开启后两项。工作台需要设置 `OutputDirectory`，输出 Lua 文件时还要设置 `EmitLuaFiles = true`。
- `EmitLuaAnnotations = true`：在编译生成的每份 `.lua` 中内联 `---@class` / `---@param` / `---@return`；
- `EmitMetaLuaFile = true`：生成 `meta/<workspace>.meta.lua`（标准 `---@meta` 声明文件，根据当前工作台的 `HostTypeCatalog` 输出声明）；
- `EmitLuaRcJson = true`：生成配套 `.luarc.json`（默认将 `os`/`io`/`debug`/`package` 标为 `"disable"`，贴合零标准库沙箱）。

---

### 2.1 让自定义声明进入同一个目录

构建前将 `[EraConfig]`、`[EraKojoHook]`、`[EraKojoLibrary]` 和宿主模块生成的 `RegisterToCatalog` 应用到 `ws.Compiler.Catalog`。工作台导出的是可见的 Lua 类型和全局签名。`@CUTIN` 这样的口上写法仅供 `.erk` 前端使用，Lua 侧调用底层函数 `cutin(...)`。宿主还需为所用后端安装该函数，见[生成器指南](GENERATORS_AND_LOCALIZATION.md)。

## 3. 原生 Lua 语法兼容与渐进迁移（`ERA401`）

在 `.ers` 文件中编写 `local x = 1`、`if a then ... end`、`for k, v in ... do ... end`、`repeat ... until`、`obj:method()`、`#arr`、`a .. b` 均**完全合法可编译运行**，编译器仅产出非阻塞 `ERA401`（Info 提示），方便将旧 `.lua` 脚本先改后缀跑通、再按需渐进替换为现代 `.ers` 语法。可通过 `rt.SuppressHints("ERA401")` 或 `suppress_diagnostic("ERA401")` 一键静默。
