# EraScript 与现有 Lua 生态双向互操作指南（`.luarc.json` / EmmyLua / 纯 `.lua`）

EraScript 不发明封闭的 `.d.ers` 专有声明格式，而是直接打通 **标准 LuaLS / EmmyLua（`---@meta`）与 `.luarc.json`**，支持：
1. 在 `.ers` 中直接 `import` 现有有注解或无注解的 `.lua` 模块并自动获得静态类型推导；
2. 将 `.ers` / `.erc` 导出的类、记录、枚举与全局 Schema 反向生成内联 EmmyLua 注解、`meta/<name>.meta.lua` 与 `.luarc.json` 供原生 `.lua` 消费。

完整可运行示例见：[example/content/lua_interop/](../example/content/lua_interop/)。

---

## 1. 读取 `.luarc.json` 与 `.lua` 库（Lua → EraScript）

### 1.1 在 `EraWorkspace` 或 `build.ers` 中启用

```ers
// build.ers
set_project("my_mod")
use_luarc(".luarc.json")        // 自动识别 runtime.version / runtime.builtin / workspace.library / diagnostics.globals
add_lua_lib("lua")              // 递归扫描现有 .lua / ---@meta 声明目录
add_files("scripts/**/*.ers")
```

等价 C# 调用：

```csharp
var ws = EraWorkspace.Create("my_mod")
    .UseLuaRc(Path.Combine(root, ".luarc.json"))
    .AddLuaLibrary(Path.Combine(root, "lua"))
    .AddScriptDirectory(Path.Combine(root, "scripts"));
```

### 1.2 自动类型推导能力（`LuaAnnotationLoader`）
- **带 EmmyLua / LuaLS 注解的 `.lua`**：完整解析 `---@class`、`---@field`、`---@alias`、`---@param`、`---@return`、`---@type`。
- **纯无注解 `.lua` 模块**：自动扫描 `local M = {}` / `function M.calc(a, b)` / `return M`，从函数体算术、比较、字符串拼接与返回分支静态推导参数与返回类型！
- **沙箱内置库白名单**：默认保持零 Lua 标准库沙箱；仅当 `.luarc.json` 中显式开启对应 `runtime.builtin` 时才向类型目录注入签名。

---

## 2. 导出 EmmyLua 注解与 `.luarc.json`（EraScript → Lua）

在 `build.ers` 中添加内置规则即可一键产出标准 LuaLS 元数据：

```ers
add_rules("era.emit_annotations", "era.emit_meta")
```

或在 `EraWorkspaceOptions` 中开启：
- `EmitLuaAnnotations = true`：在编译生成的每份 `.lua` 中内联 `---@class` / `---@param` / `---@return`；
- `EmitMetaLuaFile = true`：生成 `meta/<workspace>.meta.lua`（标准 `---@meta` 声明文件，包含所有 `.erc` 实体与 C# `[EraModule]`/`[EraHostType]` 宿主 API）；
- `EmitLuaRcJson = true`：生成配套 `.luarc.json`（默认将 `os`/`io`/`debug`/`package` 标为 `"disable"`，贴合零标准库沙箱）。

---

## 3. 原生 Lua 语法兼容与渐进迁移（`ERA401`）

在 `.ers` 文件中编写 `local x = 1`、`if a then ... end`、`for k, v in ... do ... end`、`repeat ... until`、`obj:method()`、`#arr`、`a .. b` 均**完全合法可编译运行**，编译器仅产出非阻塞 `ERA401`（Info 提示），方便将旧 `.lua` 脚本先改后缀跑通、再按需渐进替换为现代 `.ers` 语法。可通过 `rt.SuppressHints("ERA401")` 或 `suppress_diagnostic("ERA401")` 一键静默。
