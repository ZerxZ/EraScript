# EraScript 示例项目：星光咖啡馆（Starlight Cafe）

这是一个可直接编译运行的完整 **EraScript（`.erc` / `.ers` / `.erk`）+ .NET 10 宿主**综合示例，零引擎耦合、零 Lua 内置标准库依赖。

[CafeRegistry](HostBindings.cs) 通过 `[EraRegistry]` 收集本程序集的模块、全局函数和宿主类型。[示例程序](Program.cs) 在本体和 Mod 环境中分别调用 `CafeRegistry.Install(rt)`。每次注册目录、创建独立的舞台和访客实例，并安装同一组演出组件。

## 试用事件开关

在仓库根执行 `dotnet run --project example -- --filters`。[示例宿主](CafeContentFilters.cs)每次用同一组偏好挂载 Mod、读取[道具配置](filters/cafe.erc)和执行[茶会脚本](filters/cafe.ers)。[星光茶室](mods/starlight_tea_pack/mod.json)要求「茶艺」，[秋日茶会](mods/festival_event/mod.erc)要求「庆典」且依赖星光茶室。

| 偏好 | 挂载的 Mod | 注册的道具 | 茶会触发次数 |
|---|---|---|---|
| 全部开启 | 星光茶室、秋日茶会 | 菜单、请柬 | 1 |
| 关闭庆典 | 星光茶室 | 菜单 | 0 |
| 关闭茶艺 | 无 | 菜单 | 0 |
| 关闭日常 | 星光茶室、秋日茶会 | 无 | 0 |

[整份剧本共用标签](story/letters.erk)时，在文件开头写一次 `@FILE_TAGS("NTR")`。`discovery` 只要求 NTR，`reply` 还要求日常。在仓库根执行下面两行，第一条命令跳过整份剧本，第二条只跳过追加了日常标签的段落。

```bash
dotnet run --project src/EraScript.Cli -- preview example/story/letters.erk --disable-tag NTR
dotnet run --project src/EraScript.Cli -- preview example/story/letters.erk --section reply --disable-tag 日常
```

从仓库根执行 `dotnet run --project example -- --events -i`。按 `1` 切换纯爱，`2` 切换 NTR，回车触发打烊事件，`q` 退出。去掉 `-i` 可自动演示四次触发。

[剧本](story/events.erk)把三个段落绑定到同一个 `after_close` 事件。[示例宿主](CafeEvents.cs)启动时关闭 NTR，所以第一次触发会邀请玩家散步。再关闭纯爱就只剩普通问候。重新开启 NTR 后，信件事件可以触发一次。示例开关仅在本次运行中有效，框架默认允许所有标签。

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

[早间开店](content/kojo/aria/opening.erk)会在点单后用 `@CALL serve(table_number: 3)` 调用后文段落，艾莉娅与里奥合说一句。控制台的「剧情回看」显示替换姓名后的正文、旁白和实际选中的选项。给角色台词加 ` [LOG: false]` 可以让它只播放一次并从回看中略过。播放与记录见 [CafeDialogue.cs](CafeDialogue.cs)。

`@ALIAS 店长 = aria.smile` 让 `店长:` 使用默认表情。`@IMPORT { counter, focus } FROM "./counter.erk"` 从[独立片段库](content/kojo/aria/counter.erk)导入开场演出。`@CALL counter(actor: "aria")` 采用默认表情。欢迎词中的 `[@SHOW leo smirk right & @ANIMATE aria nod 0.3 & @STOP_VOICE]` 在停顿后同时请求里奥登场、艾莉娅点头和停止语音。首席咖啡师的台词通过 `@JUMP #menu` 直接进入点单。店长开场从 `@RANDOM` 的两句里选一句，点单后用 `{table_number}` 展示桌号。控制台模拟资源目录，`cafe.welcome` 命中 `zh`，`cafe.serve` 使用通用键。示例没有附带录音。

[开场](content/kojo/aria/opening.erk)用 `@LET side = "left"` 给店长安排站位，随后用 `@SET side = "right"` 切换到里奥。`counter` 是包含字幕的片段，`focus` 是只含演出命令的 `@PRESET`。

`counter` 让店长从中间登场，使用 `@LOOK {actor} apron` 系上围裙，再把演员和站位交给 `focus`。同一个 `focus` 在里奥发言前再次调用，最后用 `@CAMERA center` 复位。沿着时间线中的 `./counter.erk` 行号可回到预设原文。[舞台清单](stage-resources.json)按类别列出可用键，删除一个正在使用的位置或焦点后，预览会报告引用它的文件与行号。


从仓库根运行下列命令，打开 `example/bin/opening.html` 可查看 `@SCENE`、片段库来源、并行点头和实际可选的菜单。提高好感或开放贵宾席后重新预览，不会修改游戏进度。

另一个输出 `example/bin/branches.html` 把随机候选、首席咖啡师条件与三个菜单选项放在同一份报告中。对照 `aria.favor=12` 下的锁定原因，再把好感改为 35 试走。示例用控制台记录外观和表情键，无需本地美术资源。

```powershell
dotnet run --project src/EraScript.Cli -- preview example/content/kojo/aria/opening.erk --data example/content/data --seed 2026 --set aria.talents.barista_ace=true --set aria.favor=12 --set world.flags.vip_guest=false --resources example/stage-resources.json --locale zh-Hans-CN --locale ja --fallback-locale en --timeline example/bin/opening.html --branches example/bin/branches.html
```


## 跨章节试走

独立的 [初访](story/first.erk) 和 [回访](story/return.erk) 都在开头声明 `@STATE visits = 0`。[演出库](story/stage.erk) 用 `welcome` 组合登场和 `takePlace`，两个章节只需传演员和站位。这个小例子独立于咖啡馆的默认内容包。

从仓库根执行以下命令。

```powershell
dotnet run --project src/EraScript.Cli -- check example/story
dotnet run --project src/EraScript.Cli -- preview example/story/first.erk --state-out example/bin/first.json --resources example/stage-resources.json
dotnet run --project src/EraScript.Cli -- preview example/story/return.erk --state-in example/bin/first.json --state-out example/bin/return.json --resources example/stage-resources.json --timeline example/bin/return.html
```

初访写出 `{"visits":1}`。回访读入后会说“欢迎回来！今天是第2次，盖个章吧。”，并把次数 2 写入另一份快照。单独运行 `preview example/story/return.erk` 则会询问是否需要集点卡。只有走到结尾才写快照。

在 VS Code 打开 `example` 或仓库根目录。按 F12 从 `first.erk` 的 `welcome` 进入 `stage.erk`，查找引用会列出两章中的导入和调用。临时删除初访的导入，在调用处按 `Ctrl+.` 重新导入。输入 `@MOVE aria ` 时应看到 `left`、`center` 和 `right`。详见[剧本编辑指南](../docs/LSP_AND_DEBUGGER.md#剧本导航与快速修复)。

## 更新译文

从仓库根运行。示例日语包只翻译了问候和一项菜单，`--allow-missing` 允许尚未翻译的部分。全部译完后去掉这个选项。

```powershell
dotnet run --project src/EraScript.Cli -- build example/content --out example/bin/i18n
$source = "example/bin/i18n/starlight_cafe.paratranz.json"
dotnet run --project src/EraScript.Cli -- i18n status $source example/locales/ja.json
dotnet run --project src/EraScript.Cli -- i18n diff $source example/locales/ja.json --json
dotnet run --project src/EraScript.Cli -- i18n check $source example/locales/ja.json --allow-missing
dotnet run --project src/EraScript.Cli -- i18n sync $source example/locales/ja.json --out example/bin/i18n/ja.json --review example/bin/i18n/ja.review.json
```

[原日语包](locales/ja.json)保持不变。新表使用最新原文和上下文。改过原文的键会清空有效译文，旧译文保存在复核报告的 `previous.translation` 中。对照[状态说明](../docs/GENERATORS_AND_LOCALIZATION.md#增量维护译文)人工确认后，再生成发行表。

## 合并语言包

先从仓库根执行 `dotnet run --project example/EraScript.Example.csproj -c Release` 生成原文。下列命令用[日语包](locales/ja.json)翻译问候和菜单，用[英语包](locales/en.json)补齐上桌台词。其他条目保留原文。

```powershell
dotnet run --project src/EraScript.Cli -- i18n resolve example/bin/Release/net10.0/dist/starlight_cafe.paratranz.json --locale ja-JP --fallback-locale en --pack ja=example/locales/ja.json --pack en=example/locales/en.json --out example/bin/ja-JP.json
```

检查输出的 `kojo.aria.opening.line.cafe.serve`，可以看到 `{table_number}` 和 `{player}` 都保留在译文中。该命令只生成词条文件，游戏显示由宿主控制。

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
│   │       ├── counter.erk            # 独立片段库，负责登场和字幕
│   │       ├── opening.erk            # 早间开店口上（@IMPORT、@TITLE、@CALL、@IF/@ELSE、@CHOICE、@DO）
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
   - 实时加载并执行 `.erc` 角色/数据、`.ers` 逻辑与两份 `.erk` 场景。场景共用的独立片段库按导入路径加载，只有 `@TALK` 下的 `@KOJO` 参与事件分发。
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

[人物与字幕组件](CafeDirections.cs)分别把 `@SHOW aria smile center` 和 `@TITLE`、`@CAPTION` 记录到演出时间线。可在[宿主绑定](HostBindings.cs)查看 `EraSceneCommands` 等组件的 `InstallToBackend` 调用。段落自然结束等同于 `@RETURN true`，提前结束只写 `@RETURN`。

[打烊剧本](content/kojo/aria/evening.erk)里，`aria.smile:` 下面两行都由艾莉娅说。第一行写成 `忙了一整天，[-]终于能一起喝杯热饮了呢。[>]`，在逗号处等一次确认，句尾自动转到第二行。第二行用 `.blush:` 换表情。退回上一级缩进后，`@IF` 分支里的点号表情重新使用文件绑定角色。

[开店剧本](content/kojo/aria/opening.erk)的第一句使用 `[WAIT 0.3]` 和 `[ID: cafe.welcome, SPEED: 1.2]`。[对白处理器](CafeDialogue.cs)把它拆成两段可见文字。运行时可在时间线看到语速、配音键和停顿秒数。`[PAUSE]` 和 `[-]` 都请求玩家确认，正文末尾的 `[>]` 省略默认确认。控制台自动确认，不播放实际音频，也不会等待计时器。

1. 查看 [角色默认值](content/data/chara/_defaults.erc)、[艾莉娅](content/data/chara/aria.erc) 和[素質](content/data/talents.erc)。内置 `[EraConfig]` 描述符定义 `set_talent` 等动词，工作台合并目录默认值并检查跨文件引用。
2. 查看[早间开店](content/kojo/aria/opening.erk)。`@TALK(PRIORITY: 250, ONCE: true)` 指定触发方式，`@KOJO morning_opening` 定义段落。选择 `latte` 会增加 8 点好感，再按新好感计算奖励。
3. 对照 [HostBindings.cs](HostBindings.cs) 和 [Program.cs](Program.cs)。示例用 `[EraGlobal]` 提供 `bgm` 等函数。`@DO bgm("morning_bossa")` 也可以写成 `@BGM "morning_bossa"`。内置描述符只描述命令，当前 VM 需要对应实现。
4. 查看[茶会清单](mods/festival_event/mod.erc)和[联动脚本](mods/festival_event/scripts/festival_logic.ers)。正常加载顺序为 `starlight_tea_pack → festival_event`。根路径下的星尘豆价格变为 100，`@base/data/items.erc` 仍保留 120。

要新增配置块、口上钩子或免括号动作，参见[生成器指南](../docs/GENERATORS_AND_LOCALIZATION.md)。示例的 `generator("build_manifest")` 属于内容构建阶段，C# 特性由 Roslyn 在宿主编译阶段处理。
