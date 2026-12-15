# EraScript 示例项目：星光咖啡馆（Starlight Cafe）

这是一个可直接编译运行的完整 **EraScript（`.erc` / `.ers` / `.erk`）+ .NET 10 宿主**综合示例，零引擎耦合、零 Lua 内置标准库依赖。

[CafeRegistry](HostBindings.cs) 通过 `[EraRegistry]` 收集本程序集的模块、全局函数和宿主类型。[示例程序](Program.cs) 在本体和 Mod 环境中分别调用 `CafeRegistry.Install(rt)`。每次注册目录、创建独立的舞台和访客实例，并安装同一组演出组件。

## 快速运行

在仓库根目录执行：

```bash
# 自动全链路演示（工作台构建 + 宿主联动 + 四大 Lua VM 后端 + Lua 双向混用 + 社区双 Mod 沙箱）
dotnet run --project example/EraScript.Example.csproj

# 交互模式（在终端手动选择 .erk 口上选项）
dotnet run --project example/EraScript.Example.csproj -- --interactive
```

运行时优先使用构建输出目录中的 `content/` 和 `mods/` 副本。修改源码请编辑 [content/](content/) 和 [mods/](mods/)，再执行上面的命令。默认 Debug 构建的产物通常在 `example/bin/Debug/net10.0/dist/`，以终端打印的“产物目录”为准。

只检查静态配置时，可从仓库根执行 `dotnet run --project src/EraScript.Cli -- check example/content/data --strict`。要检查剧本与脚本联动，请运行上面的完整示例。只检查 `kojo/` 会漏掉在配置中声明的 `barista_ace`，直接扫描 `content/` 也不会执行 [构建清单](content/build.ers) 中生成 `OrderTracker.describe()` 的 `era.auto_summary`。

[早间开店](content/kojo/aria/opening.erk)会在点单后用 `@CALL serve` 调用后文段落，艾莉娅与里奥合说一句。控制台的「剧情回看」显示替换姓名后的正文、旁白和实际选中的选项。给角色台词加 ` [LOG: false]` 可以让它只播放一次并从回看中略过。播放与记录见 [CafeDialogue.cs](CafeDialogue.cs)。


## 目录结构

```text
example/
├── EraScript.Example.csproj           # .NET 10 控制台宿主项目（含 EraScript.Generators 源生成器）
├── HostBindings.cs                    # Roslyn 零反射宿主绑定：[EraModule] / [EraGlobal] / [EraHostType]
├── CafeDirections.cs                  # 人物与字幕组件，将每条指令写入演出时间线
├── CafeDialogue.cs                    # 一次发言按节奏分段，语音键与停顿写入时间线
├── Program.cs                         # 五段式完整运行演示入口
├── content/                           # 标准三文件分层 EraScript 项目源码
│   ├── build.ers                      # Xmake + Jai 风格元编程构建脚本（EraWorkspace）
│   ├── generators/auto_snapshot.ers   # 为 @AutoSnapshot 生成 partial 类成员
│   ├── data/                          # .erc 纯 Xmake 风格角色与静态数据层（按领域分文件 + _defaults.erc 自动继承）
│   │   ├── game.erc                   # 游戏全局元信息与 #assert 编译期常量
│   │   ├── talents.erc                # 素質定义表（bool / graded / enum 三形态）
│   │   ├── flags.erc                  # 状态标志定义（自动同步 FlagBag）
│   │   ├── items.erc                  # 道具定义表
│   │   ├── locations.erc              # 场景地点表（参与 schedule 断链校验）
│   │   └── chara/                     # 角色文件子目录（按角色拆分，便于大型项目与 Mod 扩展）
│   │       ├── _defaults.erc          # 目录级自动默认模板（同目录与子目录自动继承，无需重复 includes）
│   │       ├── aria.erc               # chara("aria") 声明（自动继承 _defaults.erc）
│   │       └── leo.erc                # chara("leo") 声明（自动继承 _defaults.erc）
│   ├── scripts/                       # .ers 类型化通用逻辑层（StrictFileSeparation）
│   │   ├── models.ers                 # enum / interface / record / partial class (@AutoSummary / @AutoSnapshot) / switch #through
│   │   └── cafe_logic.ers             # ES import / #run / using / defer / switch #complete / 属性简写 / 零 await 异步调用
│   ├── kojo/                          # .erk 现代文本优先口上层（统一 @ 前缀 + 全大写英文口上指令）
│   │   └── aria/
│   │       ├── opening.erk            # 早间开店口上（@TITLE、@SHOW、@CAPTION、@IF/@ELSE、@CHOICE、@DO）
│   │       └── evening.erk            # 打烊闲聊口上（@IF/@ELSEIF/@ELSE、@CHOICE [LOCK/REASON]、@DO）
│   └── lua_interop/                   # Lua 与 .ers 完整双向混用子场景
│       ├── .luarc.json                # 标准 LuaLS/EmmyLua 配置（workspace.library: ["lua"]）
│       ├── lua/
│       │   ├── legacy_pricing.lua     # 带 EmmyLua 注解的既有原生 Lua 库（被 .ers 直接 import）
│       │   └── plain_utils.lua        # 零注解老旧 Lua 模块（编译器自动推导签名与返回类型）
│       ├── scripts/
│       │   ├── hybrid_migration.ers   # 单文件原生 Lua 语法与现代 .ers 类型混写（产出非阻塞 ERA401 Info）
│       │   └── order_service.ers      # .ers 导入 .lua/.ers 并导出带内联 EmmyLua 注解的 enum/record/class/function
│       └── report_consumer.lua        # 原生 Lua 消费端：反向导入并调用 .ers 编译产物
└── mods/                              # 社区 Mod 完整示例（mod.json & Xmake 风格 mod.erc）
    ├── starlight_tea_pack/            # Mod #1：纯增量扩展（allowOverrideBaseFiles=false）
    │   ├── mod.json                   # JSON 清单 + 沙箱配额（maxStepsPerExecution / timeoutMs / maxFileSizeBytes）
    │   ├── data/
    │   │   ├── talents.erc            # 新增素質：tea_master (bool) & tea_preference (enum)
    │   │   ├── items.erc              # 新增道具：uji_matcha / sakura_syrup
    │   │   └── chara/mika.erc         # 新增角色 mika，使用 extends("aria") 无侵入继承本体角色
    │   ├── scripts/tea_recipes.ers    # 通过 @base/scripts/models.ers 安全导入本体类型
    │   └── kojo/mika/tea_talk.erk     # 新增角色口上（@TALK(PRIORITY: 260)）
    └── festival_event/                # Mod #2：依赖联动 + 受控覆写（mod.erc，依赖 starlight_tea_pack）
        ├── mod.erc                    # Xmake 风格声明式清单（add_dependencies + set_allow_override_base(true)）
        ├── data/items.erc             # 受控覆写本体 data/items.erc（@base 原版仍只读完整）
        ├── scripts/festival_logic.ers # 跨命名空间同时导入 @base 与 @starlight_tea_pack
        └── kojo/festival_opening.erk  # 高优先级活动口上（@TALK(PRIORITY: 500)，在本体 250 之前执行）
```

## 演示涵盖的核心特性

1. **`build.ers` 元编程构建流水线（`EraWorkspace`）**
   - 自动按 `.erc` → `.ers` → `.erk` 三层顺序与依赖拓扑编译，并开启严格文件分层校验（`add_rules(EraRule.StrictRoles)`）。
   - 支持纯 `.ers` 自定义源代码生成器（`generators/auto_snapshot.ers` 为 `@AutoSnapshot` `partial class` 自动生成快照代码）与 `#assert` / `#run` 编译期折叠。
   - 一键输出 **Lua 5.4**（带内联 EmmyLua 注解）、`meta/starlight_cafe.meta.lua`、`.luarc.json`，以及 **ParaTranz JSON / GNU Gettext `.po` / Godot `.csv`** 多格式本地化文件到 `dist/`，并演示 `LocalizationCodec.ValidateTranslations` 占位符校验。
2. **Roslyn 零反射 C# 双向绑定 + 实时演出**
   - `[EraModule]` 自动导出 `CafeApi.calc_drink_score` 与异步零 `await` 的 `CafeApi.brew_drink`。
   - `[EraGlobal]` 自动导出 `bgm` / `sfx` / `camera_zoom`。
   - `[EraHostType]` 自动导出 `GuestProfile`，在 `.ers` 中直接修改 `guest.coins` / `guest.visits` 实时写回 C# 实例。
   - 实时加载并执行 `.erc` 角色/数据、`.ers` 逻辑与两份 `.erk` 口上（在 `@TALK` 下用 `@KOJO` 定义段落，最后一句写完即结束）。
3. **四大沙箱 Lua VM 后端一致执行（`EraEngine`）**
   - 同一份独立 `.ers` 脚本同时在 **LuaCSharp（Lua 5.2）**、**NuLua（Lua 5.4 & Luau）**、**NLua（Lua 5.4 `<const>`）** 与 **MoonSharp（Lua 5.1）** 零标准库沙箱下运行并校验一致结果。
4. **Lua 与 `.ers` 完整双向混用（`lua_interop/`）**
   - `.luarc.json` 自动发现并推导有注解（`legacy_pricing.lua`）与零注解（`plain_utils.lua`）的原生 Lua 库；
   - `.ers` 直接 `import { ... } from "../lua/*.lua"` 获得完整静态类型检查与运行期原生执行；
   - `hybrid_migration.ers` 演示同文件内原生 Lua 与现代 EraScript 混写迁移（产出非阻塞 `ERA401` Info）；
   - `report_consumer.lua` 从原生 Lua 反向加载 `.ers` 编译模块并调用导出的 `function` / `enum` / `record` / `class`，在三大 Lua VM 后端上完全一致运行。
5. **社区 Mod 系统全链路（`mods/`）**
   - `EraModManager.DiscoverModsFromDirectory` 自动发现 `mod.json`（`starlight_tea_pack`）与 Xmake 风格 `mod.erc`（`festival_event`）；
   - `EraModManager.CreateWorkspaceWithMods` 完成依赖拓扑排序、版本校验与只读分层 VFS 挂载（本体在 `/` 与 `@base/...`，各 Mod 隔离在 `@<modAlias>/...`），拦截 `..` 路径穿越与非法写入（`ERA226`）；
   - 展示 `extends("aria")` 无侵入角色继承、`@starlight_tea_pack/...` 与 `@base/...` 跨命名空间强类型联动、`allowOverrideBaseFiles` 受控覆写以及 `Talk` 钩子按 `500 → 260 → 250 → 200` 降序调度。

## 跟踪一次配置和口上调用

[开店口上](content/kojo/aria/opening.erk)在一个 `@TEXT` 分组中声明 `greeting` 和 `menu.latte`。拿铁选项通过 `{#menu.latte}` 复用菜单标题。示例先枚举 `kojoUnit.CompileResult.KojoTexts` 输出问候，再装入 Lua 并触发演出。可只改问候并重新运行，核对问候会变化、钩子次数保持不变。

[人物与字幕组件](CafeDirections.cs)分别把 `@SHOW aria smile left` 和 `@TITLE`、`@CAPTION` 记录到演出时间线。可在[宿主绑定](HostBindings.cs)查看两次 `InstallToBackend` 调用。段落自然结束等同于 `@RETURN true`，提前结束只写 `@RETURN`。

[打烊剧本](content/kojo/aria/evening.erk)里，`aria.smile:` 下面两行都由艾莉娅说。第一行写成 `忙了一整天，[-]终于能一起喝杯热饮了呢。[>]`，在逗号处等一次确认，句尾自动转到第二行。第二行用 `.blush:` 换表情。退回上一级缩进后，`@IF` 分支里的点号表情重新使用文件绑定角色。

[开店剧本](content/kojo/aria/opening.erk)的第一句使用 `[WAIT 0.3]` 和 `[ID: cafe.welcome, SPEED: 1.2]`。[对白处理器](CafeDialogue.cs)把它拆成两段可见文字。运行时可在时间线看到语速、配音键和停顿秒数。`[PAUSE]` 和 `[-]` 都请求玩家确认，正文末尾的 `[>]` 省略默认确认。控制台自动确认，不播放实际音频，也不会等待计时器。

1. 查看 [角色默认值](content/data/chara/_defaults.erc)、[艾莉娅](content/data/chara/aria.erc) 和[素質](content/data/talents.erc)。内置 `[EraConfig]` 描述符定义 `set_talent` 等动词，工作台合并目录默认值并检查跨文件引用。
2. 查看[早间开店](content/kojo/aria/opening.erk)。`@TALK(PRIORITY: 250, ONCE: true)` 指定触发方式，`@KOJO morning_opening` 定义段落。选择 `latte` 会增加 8 点好感，再按新好感计算奖励。
3. 对照 [HostBindings.cs](HostBindings.cs) 和 [Program.cs](Program.cs)。示例用 `[EraGlobal]` 提供 `bgm` 等函数。`@DO bgm("morning_bossa")` 也可以写成 `@BGM "morning_bossa"`。内置描述符只描述命令，当前 VM 需要对应实现。
4. 查看[茶会清单](mods/festival_event/mod.erc)和[联动脚本](mods/festival_event/scripts/festival_logic.ers)。正常加载顺序为 `starlight_tea_pack → festival_event`。根路径下的星尘豆价格变为 100，`@base/data/items.erc` 仍保留 120。

要新增配置块、口上钩子或免括号动作，参见[生成器指南](../docs/GENERATORS_AND_LOCALIZATION.md)。示例的 `generator("build_manifest")` 属于内容构建阶段，C# 特性由 Roslyn 在宿主编译阶段处理。
