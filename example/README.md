# EraScript 示例项目：星光咖啡馆（Starlight Cafe）

这是一个可直接编译运行的完整 **EraScript（`.erc` / `.ers` / `.erk`）+ .NET 10 宿主**综合示例，零引擎耦合、零 Lua 内置标准库依赖。

## 快速运行

在仓库根目录执行：

```bash
# 自动全链路演示（工作台构建 + 宿主联动 + 三大 Lua VM 后端验证）
dotnet run --project example/EraScript.Example.csproj

# 交互模式（在终端手动选择 .erk 口上选项）
dotnet run --project example/EraScript.Example.csproj -- --interactive
```

## 目录结构

```text
example/
├── EraScript.Example.csproj           # .NET 10 控制台宿主项目（含 EraScript.Generators 源生成器）
├── HostBindings.cs                    # Roslyn 零反射宿主绑定：[EraModule] / [EraGlobal] / [EraHostType]
├── Program.cs                         # 三段式完整运行演示入口
└── content/                           # 标准三文件分层 EraScript 项目源码
    ├── build.ers                      # Jai 风格元编程构建脚本（EraWorkspace）
    ├── config/                        # .erc 静态配置层（支持英文与中文领域关键字）
    │   ├── base_defaults.erc          # 公共 defaults 模板
    │   ├── world.erc                  # game / base_stat / trait / 素質 / 标识 / 道具 / 地点 / #assert
    │   └── characters.erc             # include 继承 + 英文 chara / 中文 角色 声明
    ├── scripts/                       # .ers 类型化通用逻辑层（StrictFileSeparation）
    │   ├── models.ers                 # enum / interface / 泛型 record & class / switch #through
    │   └── cafe_logic.ers             # ES import / #run / using / defer / switch #complete / 零 await 异步调用
    └── kojo/                          # .erk 现代文本优先口上层（零前缀符号 + 全大写英文关键字）
        └── aria/
            ├── opening.erk            # 早间开店口上（[TALK]、KOJO、IF/ELSE、CHOICE、DO 代码块、RETURN）
            └── evening.erk            # 打烊闲聊口上（IF/ELSEIF/ELSE、CHOICE [LOCK/REASON]、DO、RETURN）
```

## 演示涵盖的核心特性

1. **`build.ers` 元编程构建流水线（`EraWorkspace`）**
   - 自动按 `.erc` → `.ers` → `.erk` 三层顺序与依赖拓扑编译，并开启严格文件分层校验（`set_strict_roles(ws, true)`）。
   - 通过 `Workspace.on_message` 拦截 `FileParsed` 动态注入 `generated/build_manifest.ers` 并完成 `#assert` / `#run` 编译期折叠。
   - 一键输出 **Lua 5.4**（带内联 EmmyLua 注解）、`meta/starlight_cafe.meta.lua`、`.luarc.json`，以及 **ParaTranz JSON / GNU Gettext `.po` / Godot `.csv`** 多格式本地化文件到 `dist/`，并演示 `LocalizationCodec.ValidateTranslations` 占位符校验。
2. **Roslyn 零反射 C# 双向绑定 + 实时演出**
   - `[EraModule]` 自动导出 `CafeApi.calc_drink_score` 与异步零 `await` 的 `CafeApi.brew_drink`。
   - `[EraGlobal]` 自动导出 `bgm` / `sfx` / `camera_zoom`。
   - `[EraHostType]` 自动导出 `GuestProfile`，在 `.ers` 中直接修改 `guest.coins` / `guest.visits` 实时写回 C# 实例。
   - 实时加载并执行 `.erc` 配置、`.ers` 逻辑与两份 `.erk` 口上（全大写关键字 `KOJO`/`IF`/`CHOICE`/`DO`/`RETURN`，统一编译为标准 `Talk` 钩子）。
3. **三沙箱 Lua VM 后端一致执行（`EraEngine`）**
   - 同一份独立 `.ers` 脚本同时在 **LuaCSharp（Lua 5.2）**、**NLua（Lua 5.4 `<const>`）** 与 **MoonSharp（Lua 5.1）** 零标准库沙箱下运行并校验一致结果。
