# IDE 工具链（LSP / Formatter）、源码级 DAP 调试器与离线预编译打包指南

以下命令从仓库根执行。已安装本地工具时可用 `ers` 简写，否则用 `dotnet run --project src/EraScript.Cli --` 代替命令开头的 `ers`。命令和选项以 [EraCliRunner](../src/EraScript.Cli/EraCliRunner.cs) 与[扩展命令](../src/EraScript.Cli/EraCliRunner.Extended.cs) 为准。

```powershell
dotnet run --project src/EraScript.Cli -- --help
dotnet run --project src/EraScript.Cli -- check example/content/data --json
```

| 命令 | 输入与行为 |
| --- | --- |
| `ers preview <file.erk> [--root dir] [--data dir] [--section name] [--disable-tag tag ...] [--only-tag tag ...] [--set key=value] [--state-in before.json] [--state-out after.json] [--choose id] [--seed n] [--resources file.json [--locale tag ...] [--fallback-locale tag]] [--timeline file.html] [--branches file.html]` | 静态试走一条路线，按出现顺序消费选项 ID |
| `ers schema [kind] [--json] [--out file]` | 从内置配置和 `mod.erc` 导出[配置参考](CONFIG_REFERENCE.md)。宿主自定义类型由 [EraConfigDocumentation](GENERATORS_AND_LOCALIZATION.md#跨实体引用与配置手册) 导出 |
| `ers check <dir> [--strict] [--json]` | 递归检查目录。`--strict` 同时启用严格文件分层和警告视作错误 |
| `ers build <dir> --out dist` | 优先执行目录中的 `build.ers`。直接扫描目录时可用 `--no-build-script --target lua52 --i18n json,po` |
| `ers run <file.ers> --backend luacsharp` | 单文件运行，另可选 `nlua`、`moonsharp`、`nulua-lua54`、`nulua-luau` |
| `ers i18n extract <dir> --out strings.po` | 按目录提取词条，`convert <input> <output>` 转换格式，`validate <译文> [原文]` 检查译文 |
| `ers i18n resolve source.json --locale fr-CA --pack fr=fr.csv --out fr-CA.json` | [逐键合并语言包](GENERATORS_AND_LOCALIZATION.md#按语言合并译文)，可传多个 `--pack` 和一个 `--fallback-locale` |
| `ers i18n status source.json ja.json`、`ers i18n diff source.json ja.json` | 查看可用覆盖率或逐键变化。传 `--json` 输出结构化报告 |
| `ers i18n check source.json ja.json [--allow-missing]` | 发布时要求全部就绪。部分译文仍检查原文变化、失效键和占位符 |
| `ers i18n sync source.json ja.json --out build/ja.json --review build/review.json` | [增量同步](GENERATORS_AND_LOCALIZATION.md#增量维护译文)写出新表，复核报告保存旧译和诊断 |

`check`、`pack` 和 `i18n extract` 直接收集目录里的 `.erc`、`.ers` 和 `.erk`。这些命令不会执行 `build.ers` 的文件筛选或注册游戏宿主。对星光咖啡馆示例，用 `example/content/data` 做目录检查，用[示例程序](../example/README.md)验证完整项目。

### 脚本与配置的事件标签

`.ers` 在文件开头补全 `@FILE_TAGS`，在函数前补全 `@TAGS`，脚本内用 `tags_enabled("日常")` 查询偏好。`.erc` 文件根提供 `set_file_tags`，实体块和 `mod(...)` 内提供 `set_event_tags`。两者都可悬停查看说明。编辑器检查所有内容，不依赖当前玩家的偏好。用 `dotnet run --project example -- --filters` 验证加载行为。

### 静态试走剧情分支

输入 `@FILE_TAGS("NTR")` 可为整个文件设置标签。运行 `ers preview example/story/letters.erk --disable-tag NTR` 会直接报告跳过该文件。`@TAGS` 只影响下一个段落。

在段头输入 `@TA` 可补全 `@TAGS("纯爱")`，悬停查看多标签规则。在 `@EVENT(`、`@CHOICE` 的方括号、`@RANDOM` 下的 `@CASE [` 也可补全 `TAGS:`。用[示例剧本](../example/story/events.erk)检查两种偏好。

```bash
dotnet run --project src/EraScript.Cli -- preview example/story/events.erk --section letter --disable-tag NTR
dotnet run --project src/EraScript.Cli -- preview example/story/events.erk --section morning --only-tag 纯爱 --only-tag 日常
```

`--disable-tag` 关闭一个标签，`--only-tag` 将默认值设为关闭并开启指定标签。两个参数都可重复，同一标签以最后一次设置为准。多标签需全部开启。预览固定入口段落，入口被过滤时提示原因，退出码为 0，不写快照或预览报告。宿主可向 `ErkVisualCodec.PreviewRoute` 传入 `eventFilter` 并检查 `ErkPreviewStop.Filtered`。按 ID 在多个段落之间选择的行为见[运行时示例](CSHARP_INTEROP.md#事件开关)。

在仓库根执行以下命令，预览[咖啡馆](../example/content/kojo/aria/opening.erk)的点单菜单。

```powershell
dotnet run --project src/EraScript.Cli -- preview example/content/kojo/aria/opening.erk --data example/content/data --seed 2026 --set aria.talents.barista_ace=true --set aria.favor=12 --set world.flags.vip_guest=false --resources example/stage-resources.json --locale zh-Hans-CN --locale ja --fallback-locale en --timeline example/bin/opening.html --branches example/bin/branches.html
```

`--data` 从指定目录加载 ERC 声明。`--set` 提供布尔值、数字、`null` 或字符串，成员路径使用完整键。这里可选拿铁，手冲显示好感不足，贵宾席隐藏。把好感改为 30、贵宾标记改为 `true` 可以核对另一套菜单。

- 默认从第一个 `@KOJO` 开始，文件中只有片段时从首个 `@FRAGMENT` 或 `@PRESET` 开始。可用 `--section` 单独预览片段。按顺序重复 `--choose` 选择嵌套菜单，使用原始 ID 或 `choice_序号`。到结尾或等待选择时退出码为 0。
- [预览器](../src/EraScript/Visual/ErkRoutePreview.cs) 只读台词、静态文本、条件、选项、随机池、本地段落及已导入的片段。舞台命令不执行，普通占位符和节奏标签保留。程序逻辑 `@DO`、无法静态求值的参数、未知条件、无效选择或递归超限会停下，报告行号并返回 1。它不会写入游戏进度或启动 Lua。
- `@LET` 和 `@SET` 可对字符串、布尔值和数值进行静态计算。每次进入 `@WHILE` 都建立新的局部作用域。`@BREAK`、`@CONTINUE` 和段内跳转会按作用域退出，空循环也消耗步数。`--set` 提供宿主输入，无法覆盖已声明的局部变量。
- 用 `--state-out example/bin/first.json` 保存一章结束时的 `@STATE`，下一章用 `--state-in example/bin/first.json` 读取。取值顺序为 `--set`、输入快照、声明初值。快照中其他章节的键会保留。见[完整命令](../example/README.md#跨章节试走)和[快照格式](CSHARP_INTEROP.md#读写剧本进度)。
- 输出文件须以 `.json` 结尾，并与输入快照、资源清单分开。只有试走结束且检查成功才替换文件。等待选择仍返回 0，提示未写入快照。可补上 `--choose` 重跑。
- `ERA244` 会列出无条件调用环或标签跳转环，`ERA245` 标记块中首条不可达语句。试走时两项警告写到标准错误。递归预设触发 `ERA242` 并阻止试走。
- `--root` 设置片段导入的只读根目录，默认值是入口文件所在目录。比如从 `scenes/intro.erk` 导入 `../fragments/letter.erk`，在两者的共同上级目录运行 `ers preview scenes/intro.erk --root .`。从库中读出的台词带有导入路径和行号。`--data` 仍然只管配置。嵌入式预览通过 `ErkVisualCodec.FromSource(..., fragmentResolver: Resolve)` 提供源码。
- `--timeline file.html` 把本次试走的步骤、来源、选项和停点另存为单个可离线打开的 HTML。文件只含转义后的文本和内嵌样式，可筛选演出和节奏。输出会覆盖指定的 HTML 文件。未知条件等停点仍会返回 1，可在报告中检查已走过的部分。
- `--resources file.json` 按[项目清单](../example/stage-resources.json)检查舞台资源，报告缺失键的源文件和行号。有缺项时返回 1，在写入两种报告之前退出。
- 每步对应 `ErkRoutePreview.Timeline` 的一项。已知时长包括字面量 `@WAIT`、句中定时等待、`@SCENE`、`@ANIMATE`、`@CAMERA`、`@MOVE`、`@FACE` 和 `@LOOK`。并行组取最长值。阅读、输入、配音长度及表达式调用无法静态计时。
- `--section serve --set table_number=3` 可直接预览咖啡馆的上桌段落。模拟 `@CALL` 或 `@JUMP` 时，实参在调用方求值，默认表达式可读取前面已绑定的形参。调用结束后恢复外层参数。
- `--seed 2026` 指定随机种子，默认 0。使用与内置随机模块相同的种子和抽取顺序才能重现运行结果。未提供随机条件或权重依赖的量时预览会停止。
- 嵌入式工具使用 `ErkVisualCodec.PreviewRoute(doc, section, values, picks, seed)`。`Lines` 给出已经到达的台词，`Choices` 包含可见的选项、锁定状态和原因，`Stop`、`Line`、`Detail` 指明停点。示例见[预览测试](../tests/EraScript.Tests/KojoPreviewTests.cs)。
- 试走路线跟随 `@JUMP #name`，静态流程图以跳转边连接本段标签。`ErkPreviewLine.Actions` 依出现顺序提供行内命令，`Text` 保留节奏标记。预览不会播放音频或运行命令。


#### 离线分支报告

`--branches file.html` 将本次试走的判定按文件、段落和行号排列。可以筛选「已进入」或「尚未进入」。可与 `--timeline` 同时使用，两者需要不同的 HTML 路径，会覆盖已有报告。上面的咖啡馆命令会停在菜单。此时拿铁可选，隐藏特调因好感不足锁定，贵宾席被隐藏。

| 剧本结构 | 报告如何解读 |
|---|---|
| `@IF` / `@ELSEIF` / `@ELSE` | 「条件不成立」表示已经求值得到假。「未判定」可能因为前面已命中，或试走在同组中提前停止 |
| `@WHILE` | 每次求值单独计数，循环中途跳出不会增加一次假判定 |
| `@CHOICE` | 显示选项 ID、正文、`WHEN` 条件、`LOCK` 条件和原因。可选但尚未选中的行标为「候选」 |
| `@RANDOM` | 区分被条件排除、权重无效、参与但未抽中、实际抽中 |
| 嵌套和导入 | 未访问的分支也会列出。重复调用同一片段时按源码位置分别累计各类结果 |

「未到达」只表示这次输入没有走到该分支。未知条件会保留停点和已经取得的判定，返回 1。嵌入式工具读取 `ErkRoutePreview.Branches` 的 `Depth`、`FilePath`、`Line` 和 `Outcomes`。空的统计表表示没有到达分支组。参见[判定测试](../tests/EraScript.Tests/KojoBranchTraceTests.cs)。

#### 静态资源检查

```json
{
  "Actor": ["mei", "jo"],
  "Position": ["left", "center", "right"],
  "Anchor": ["left", "center", "right"],
  "Background": ["harbor", "shop"],
  "Motion": ["nod", "shake"],
  "Locales": {
    "zh-hans": { "Voice": ["arrival"] },
    "en": { "Voice": ["arrival", "bell"] }
  }
}
```

运行 `ers preview intro.erk --resources resources.json --locale zh_Hans_CN --locale ja --fallback-locale en` 会分别检查两种语言。`arrival` 在简体中文中命中 `zh-hans`，日语回退到 `en`。`bell` 在两种语言中都使用 `en`。未提供 `--locale` 时只查顶层通用资源。`--fallback-locale` 需要至少一个 `--locale`。

- 顶层数组为通用资源。`Locales` 按语言列出补充项。按键逐级查询首选语言及父级、后备语言及父级、通用资源。缺失时显示源文件、行号、类别、键和查询顺序。
- 标签由英数字分段组成。`zh_CN` 和 `zh-cn` 会归一到同一个标签，重复声明或空分段报错。
- 每个类别对应一组区分大小写的资源键。清单还接受 `Expression`、`Appearance`、`Transition`、`Voice`、`Music`。类别名忽略大小写。所有层级都省略某类时交给宿主检查。空数组声明了该类别，当前层无键，仍可回退。未知类别、重复项和空键会报错。
- [资源扫描器](../src/EraScript/Visual/ErkStageResources.cs)检查入口剧本和已导入片段库中各分支的字面量，包括角色 ID、发言和 `@SHOW` / `@FACE` 的表情、`@LOOK` 外观、`@MOVE` 站位和显式 `VOICE`。台词 ID 仅作为配音回退键，不要求一定有录音。
- 传入试走结果还可检查当前路线中通过片段实参绑定的键。未选分支的动态参数和运行时表达式需由宿主核对。清单只描述可用键，资源文件的读取、解码和授权由宿主负责。

#### 剧本变量与预设的编辑支持

在 `@SET` 左侧补全可写的局部变量和本章声明的 `@STATE`。在条件、选项元数据和 `{变量}` 里补全可见名称。可从局部变量跳到 `@LET` 声明，查找引用或重命名时按声明位置区分同名变量。`@STATE` 的引用查找与重命名会覆盖工作区中声明相同状态的章节，其他章节的同名局部变量保持原样。旧快照里的键由宿主迁移。`@PRESET` 与片段共享导入和实参绑定，可用 `@CALL` 组合其他预设。见[作用域测试](../tests/EraScript.Tests/LspDescriptorTests.cs)和[资源测试](../tests/EraScript.Tests/KojoResourceTests.cs)。


## 1. 语言服务器 `EraScript.Lsp` 与三端高亮

### 剧本导航与快速修复

用 VS Code 打开[示例目录](../example/README.md)，从 [first.erk](../example/story/first.erk) 的 `@CALL welcome("aria")` 开始。

| 操作 | 编辑器行为 |
|---|---|
| 在 `welcome` 上按 F12 | 跳到 [stage.erk](../example/story/stage.erk) 中预设名称的确切位置。悬停显示原始签名、文件名和行号 |
| 在预设名上查找引用或按 F2 | 按真实导入路径关联声明、`@IMPORT`、`@CALL` 和 `@JUMP`。同名库、正文、标签和同名局部变量各自独立 |
| 在 `@PRESET` 里输入 `@CALL ` | 补全本文件和显式导入的其他预设，排除自身和普通剧情片段 |
| 在 `店长:` 处按 F12 | 找到本文件的 `@ALIAS 店长 = aria.smile`。再次在声明的“店长”上按 F12 可进入已索引的角色配置。重命名别名只修改本文件的声明和发言人位置，包括合说 |
| 在 `@SET ` 后补全 | 列出可写的 `@LET` 和 `@STATE`。大纲中可以定位状态声明 |

重命名使用解析器记录的显式位置。动态表达式、存档键和宿主代码中的字符串由项目自行核对。工作区外只读库支持导航。编辑器不会向这类库提交段名重命名。

遇到以下问题时，把光标放在出错行并按 `Ctrl+.`。语言服务通过 `textDocument/codeAction` 返回候选编辑，由作者选择应用。

- 删除 `first.erk` 第一行的导入，在 `@CALL welcome` 处选择导入。只搜索当前项目可以通过相对路径访问的独立片段库。已导入同库其他名称时追加到原来的列表。多个库提供同名预设时，按路径分别列出。
- `@JUMP #exut` 可以更正为本段的 `#exit`。对于未绑定的调用名和赋值目标，候选来自当前可见名称。可识别一个字符的增删、替换或相邻字符互换。
- `@SET cups = 2` 在没有对应声明时可以改为 `@LET cups = 2`。若它是形参、初始化依赖同名变量或可能跳过初始化，编辑器会收起这个建议。

#### 角色与资源补全

从剧本所在目录逐级向上查找最近的 `stage-resources.json`，到所属工作区根目录为止。子项目清单独立生效，不合并父目录。保存、替换或删除清单后再次请求补全即可。清单损坏时暂停使用其中的键，角色配置仍可用。

| 光标前的文本 | 候选来源 |
|---|---|
| `@SHOW `、`@MOVE `、`@ALIAS 店长 = ` | 角色配置与清单的 `Actor` |
| `@FACE aria `、`@SHOW aria ` | 优先使用该角色允许的表情，再按清单 `Expression` 或默认表情补充缺失的来源 |
| `@MOVE aria `、`@CAMERA ` | `Position` 和 `Anchor` |
| `@SCENE `、`@SCENE harbor ` | `Background` 和 `Transition` |
| `@LOOK aria `、`@ANIMATE aria ` | `Appearance` 和 `Motion` |
| `@VOICE `、`[VOICE: `、`@BGM "` | `Voice` 和 `Music`，保留已有引号，替换完整的点分键 |

行内演出按当前命令给出候选，例如 `[@MOVE aria left & @FACE aria `。编辑时合并通用键和各语言的键并去重。实际发行语言用 `ers preview --resources … --locale …` 逐一验证，规则见[静态资源检查](#静态资源检查)。

`chara` 默认参与角色索引。若项目使用额外的配置类型，可以在 VS Code 工作区设置中指定它们。下面的例子适用于将对手和居民分开配置的项目。

```json
{
  "erascript.actorConfigKinds": ["rival", "resident"]
}
```

同名键优先使用 `chara`，然后按数组顺序选择。嵌入式服务器调用 `workspace.SetActorConfigKinds(["rival", "resident"])`。该设置只为编辑器提供实体候选和导航。字段类型与动词仍由 `ConfigureCatalog` 中注册的生成描述符提供，运行时由宿主安装。见[编辑测试](../tests/EraScript.Tests/LspStoryEditingTests.cs)和[协议往返测试](../tests/EraScript.Tests/LspServerTests.cs)。

### 1.1 支持的 LSP 3.17 能力
- `.erk` 输入 `@TEXT` 可补全键与缩进正文，悬停查看语义。文档大纲以常量列出各键。静态正文没有可执行 Lua 行，断点应设在演出段落中。
- 单行写 `@TEXT reply: 在店里等你`，多项短文案用 `texts` 片段。台词输入 `{#` 补全本文件的键。悬停查看原文，跳转、查找引用和重命名以完整的点分键为单位。重命名会影响翻译键和宿主按名称读取的代码，请同步核对。
- 在行首选择 `mei:` 片段可以插入连续发言。缩进块内输入 `.` 时，补全和悬停按外层角色查找表情，嵌套条件里也有效。断点可设在实际台词行。
- 输入 `mei,lin.` 或在合说块内输入 `.`，补全只列出两人都支持的表情。`@CALL` 和 `@JUMP` 可以补全同文件后文声明的段落，也可以补全并跳转到显式导入的片段。修改库的参数后会重新检查调用方。
- 输入 `@ALIAS 店长 = mei` 后，行首补全会列出店长。`店长.` 继承 mei 的表情。台词里输入 `{` 可查看当前段的显式形参。
- 输入 `@JUMP #` 补全本段的 `@LABEL`，转到定义、查找引用和重命名都限定在这一段。不同段落可以共用同名标签。输入 `[@` 只列出已启用的行内演出指令。
- `@ALIAS 店长 = mei.smile` 支持在角色名后的点号处补全默认表情。`.normal:` 临时覆盖发言块中的默认值。
- 在角色台词后输入空格和 `[` 会同时提供节奏标签和 `ID`、`VOICE`、`SPEED`、`AUTO`、`AS`、`LOG` 等参数。输入逗号后过滤已经写过的键。`@CHOICE` 仍只列出选项元数据。
- `[-]` 和 `[PAUSE]` 等待玩家输入，`[WAIT 0.3]` 等待 0.3 秒。正文末尾的 `[>]` 省略默认确认，例如 `好。[>] [ID: cafe.ok]`。旧稿替换顺序见[句内节奏](ERASCRIPT_SPEC.md#台词-id配音与句内节奏)。
- 演出段落里补全 `@RETURN` 可提前结束，写到段尾即可省略。`@SHOW aria smile left` 按空白切换参数提示，`@CAPTION 三天后，旧车站。` 将整行当作正文。紧接指令的括号可以传表达式，如 `@CAPTION(message)`。补全来自目录，运行时由宿主分别[安装舞台组件](CSHARP_INTEROP.md)。
- 实时语法 + 语义诊断（`ERA001`–`ERA401`）；
- 上下文补全（宿主 C# `[EraModule]`/`[EraHostType]` 成员、`.erc` 素質/物品/地点/标志键、`.erk` 角色专属表情白名单与 `@` 指令、`build.ers` DSL）；
- 自动推导类型 **Inlay Hints**、Hover 文档卡片、Signature Help；
- 跨文件 **Go to Definition**、**Find References**（`textDocument/references`）、**Rename Symbol**（`textDocument/rename`）、Document Symbols 大纲与 Semantic Tokens；
- **Document Formatting**（`textDocument/formatting`，底层与 `ers fmt` 共享 `EraFormatter`）。

### 1.2 让自定义声明出现在语言服务中

**只打开内容目录也能获得字段类型。** 从 VS Code 扩展 0.4.7 起，项目可以把生成的配置描述符导出到 `content/erascript.schema.json`。在宿主的作者工具中调用 [EraConfigSchema.Export](../src/EraScript/Config/EraConfigSchema.cs)，将项目使用的所有自定义类型一起传入。若注册表由 `[EraRegistry]` 生成，可直接使用 `AllDescriptors`。

```csharp
string json = EraConfigSchema.Export(ContentRegistry.AllDescriptors);
File.WriteAllText(Path.Combine(contentRoot, EraConfigSchema.FileName), json);
```

把文件与内容一同分发。编辑器从当前文件向上查找到工作区根，选取最近的一份目录。保存、替换或删除目录后会重新索引。声明发生变化时重新导出即可。用 `Ctrl+Space` 查看当前作用域的字段，悬停查看参数类型和说明，输入左括号查看签名。编辑器按生成描述符检查字面量、范围和引用，游戏自己的跨字段规则仍由宿主执行。

首次扫描时，同一目录的配置共享最近清单的查询结果。打开已索引的普通 `.erc` 会直接使用编辑器缓冲区。连续编辑时只重建当前文件的索引项。键、引用位置和推断类型均未改变的普通字段更新，可直接替换生效的实体，保留旧查询结果和原有顺序。同名声明仍按路径顺序覆盖。

- 修改道具价格等字段会重新分析当前文件及通过 `includes` 等方式依赖它的文件。无关脚本和剧本继续复用分析结果与模块导出。
- 增删或改名导致某类配置的可用键发生变化时，语言服务还会向引用该类别的已打开配置重新发布诊断。引用方可复用原有分析，`ERA229` 根据最新键集合产生或清除。允许空目录的引用也会在该类别出现首个键时重新检查。
- 生效的 `chara` 或 `talent` 声明改变时，所有文档的全局补全或类型都可能变化，语义缓存会整体刷新。打开尚未索引的配置、关闭配置、编辑 `mod.erc`、收到配置或清单的磁盘变更通知时，工作区会重新扫描。关闭未保存的配置会恢复磁盘版本。嵌入式客户端应通过 `OnFileChangedOnDisk` 通知外部文件变化。

回归用例见[索引与补全测试](../tests/EraScript.Tests/LspConfigInferenceTests.cs)和[客户端诊断测试](../tests/EraScript.Tests/LspModuleTests.cs)。

`ConfigureCatalog` 显式提供的宿主目录优先。独立服务器找到有效目录后，未知块保留 `ERA217`，便于发现拼写错误。若仍显示 `value: any`，检查当前工作区是否包含目录文件以及描述符是否为最新。最近的文件损坏或版本未知时，编辑器不会套用上级同名文件。

**没有可用目录时**，以下结构可在[当前文件中识别](../src/EraScript.Lsp/Services/Configuration/ConfigKindInference.cs)为自定义配置块。

```eraconfig
activity("outing")
    set_title("去看展览")
    set_dp_change(-80)
```

块头接受一个字符串或标识符键，下一条语句需另起一行并增加缩进，使用 `set_*`、`add_*` 或 `remove_*`。编辑器提供大纲、块头悬停和显式继承导航。只有块头或首条字段与块头对齐时，未知调用仍可能触发 `ERA217`。推断只识别名称，无法核对项目类型名的拼写、字段约束或自定义复合动词。`erascript.actorConfigKinds` 仅用于需要参与剧本发言人导航的类型。

编译器和 `ers check` 仍使用各自注册的配置目录。编辑器目录只传递配置数据。自定义函数、口上命令和宿主代码需通过下方的嵌入方式提供。

[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.Catalog.cs) 为文档构建 `HostTypeCatalog`，为 `mod.erc` 注册 `EraModManifest`，并补齐未被宿主定义的通用舞台签名。要支持[生成器指南](GENERATORS_AND_LOCALIZATION.md)中的自定义类型，可在嵌入式语言服务中配置同一组声明。

```csharp
var workspace = new EraLspWorkspace
{
    ConfigureCatalog = catalog =>
    {
        RecipeConfig.RegisterToCatalog(catalog);
        Configure(catalog); // 注册 DuelTurnContext、DuelTurnHook 和 DuelStageCommands
    }
};
```

在编辑器中打开下面两份文档即可检查配方目录。新建文档还没有写入磁盘时也可以测试。

```erc
// base.erc
配方("latte")
    set_name("拿铁")
    set_ingredient("milk", 2)
```

```erc
// iced.erc
recipe("iced")
    extends("latte")
```

- 输入 `配` 可选择别名片段。悬停 `set_ingredient` 和输入第二个参数时会看到同一份字段说明。`defaults("配方")` 使用 `recipe` 的动词，并提示 `defaults_end()`。
- 在 `extends` 的第一个参数中补全 `latte`，跳转到 `base.erc` 的键名。在这个键名上重命名会更新同类配置的声明和 `extends` / `inherit`。同名的 `item` 和普通字符串保持原样。给跨类型字段加 `[EraReference]` 后，已注册的宿主实体支持按类型补全、悬停、跳转和重命名，包括映射键与映射值。没有声明目标类型的普通字符串不参加自定义实体的重命名。
- `[EraAllowedValues]` 提供可选值，列表签名用 `...` 标明多个参数。编辑器使用当前文档能解析出的值和已索引的键检查引用。目录默认值与跨文件继承的最终结果以 `EraWorkspace.CheckAsync` 为准。
- 在 `.erk` 中输入 `@` 查看公开指令。输入动作别名时，签名保留该拼写。`@CUTIN "标题", ` 和 `@CUTIN("标题", ` 都会选中第二个参数。钩子的具名参数可以改变顺序，提示使用当前钩子的说明。在 `@CHOICE` 的 `[` 后可以检查 `COST`。
- 在 `.ers` 中检查 `Result<int, string>` 的 `unwrap_or`，其 `fallback` 参数应为 `int`。数组和 `Result` 的成员类型与编译器共享。`params` 在签名和悬停里均显示 `...`。
- 角色显式指定 `set_expressions` 后，`.erk` 的发言片段和 `.ers` 的成员补全使用该角色的表情集合。`world.flags` 的成员会显示配置中声明的类型。
- 在 `build.ers` 中输入 `add_rules(` 查看 `EraRule` 常量，输入 `add_rules("` 查看相应字符串。两种写法共用运行时的构建常量表。

自定义目录属于所在进程。使用 [VS Code 扩展](../tooling/vscode-erascript/README.md)时可通过 `erascript.lsp.serverPath` 指向已接入这些注册逻辑的服务器。也可以在打开首个文档前调用生成的 `ContentRegistry.ConfigureLsp(workspace)` 追加注册回调。配置字段别名沿用原字段的类型、必填和范围说明。

### 1.3 同步生成三端语法高亮
当修改词法关键字、内置模块或 `.erk` 指令后，运行以下命令一键同步生成 VS Code/Shiki TextMate、CodeMirror 6 与 highlight.js 语法文件：

```powershell
dotnet run --project src/EraScript.Lsp/EraScript.Lsp.csproj -- --generate-grammars . --format all
```

[EraGrammarSpec](../src/EraScript.Lsp/Grammars/EraGrammarSpec.cs) 使用内置目录生成静态语法。`ConfigureCatalog` 影响文档分析，不会重写编辑器安装包中的语法文件。

### 1.4 首次打开文件时诊断迟迟未返回

如果升级后仍看到旧诊断或同一错误出现两次，先执行一次 `Developer: Reload Window`，再查看输出面板里的 `EraScript Language Server`。同一窗口的启动请求会依次执行，启动参数不变时会沿用正在运行的服务。需要手动重启时使用 `EraScript: Restart Language Server`。

请先确认编辑器打开的是项目目录。客户端未指定根目录时，[EraLspWorkspace](../src/EraScript.Lsp/Services/EraLspWorkspace.cs) 从首个文件的目录开始，最多检查五层，寻找 `build.ers`、`.luarc.json` 或 `*.sln`。没有匹配项时就索引文件所在目录。打开大型临时目录中的孤立文件可能导致首次索引耗时较长。

[目录扫描](../src/EraScript.Lsp/Services/LspWorkspaceScanner.cs)跳过重解析点和 `bin`、`obj`、`node_modules` 等输出或依赖目录。`dist` 下仅收集 `meta` 顶层的 `*.meta.lua` 声明。显式打开但尚未保存的 Era 文件也会参与查找引用。

[OmniSharp 端到端用例](../tests/EraScript.Tests/LspServerTests.cs) 在示例项目的 `content/scripts` 下打开虚拟文件，并在 5 秒内等待首条诊断。新增用例时选择小型项目根目录，或使用独立的虚拟子目录，避免索引共享临时目录。若仍然超时，检查 `DidOpen`、工作区索引和 `PublishDiagnostics` 的执行顺序。

#### 后台索引与取消

语言服务器在初始化、切换工作区目录及收到需要重建项目的磁盘通知时，后台扫描配置、宿主声明和元数据。初始化会等待首份索引就绪。已有工作区在扫描期间继续提供上一份完整索引。新索引与分析缓存一起发布。扫描期间若配置、挂载或宿主契约变化，会用新输入重建。普通剧本和脚本编辑无需重启项目扫描。

嵌入式宿主可保留同步调用 `SetWorkspaceRoots(roots)`，也可以等待 `await workspace.SetWorkspaceRootsAsync(roots, cancellationToken)`。成功发布返回 `true`，被更新的目录请求取代返回 `false`，调用方取消会抛出 `OperationCanceledException`。取消和失败都保留上一份索引。使用后台入口时，`ConfigureCatalog` 回调可能与前台分析并发执行，请只向传入的目录注册描述符。

#### 查找引用与重命名

第一次跨文件查询会读取可见文件并建立[名称到文件的索引](../src/EraScript.Lsp/Services/LspReferenceIndex.cs)。后续查询只核对候选文件中的具体位置。带标点的键保留全范围查找。片段按实际导入路径绑定，跨章 `@STATE` 改名还会检查只声明了新名称的章节。局部变量、标签和显式类型配置键继续使用各自的作用域规则。

编辑未保存的文件后，下一次查询会更新其名称。关闭缓冲区或收到磁盘通知时重新核对文件范围。嵌入式宿主需要对外部新增、修改和删除的文件调用 `OnFileChangedOnDisk(path)`，改名时分别通知旧路径和新路径。可向 `GetReferences(doc, position, includeDeclaration, token)` 和 `RenameSymbol(doc, position, newName, token)` 传入取消令牌。取消会抛出 `OperationCanceledException`。重命名期间工作区版本变化时返回 `null`，请重新分析最新文档后再发起请求。

### 1.5 跨文件更新与路径解析

在同一项目中打开下面两个文件。保持 `main.ers` 不动，只编辑 `library.ers`。

```ers
// library.ers
export const score = 1
```

```ers
// main.ers
import { score } from "./library"
export const total = score
```

把 `score` 改名为 `points`，引用方会收到 `ERA221`。把名字改回来，诊断会清空。新建但尚未保存的文件也可用于导入补全和跳转。关闭文件后恢复磁盘内容。若磁盘上没有这个文件，语言服务会重新查找其他候选。

- [候选规则](../src/EraScript/FileSystem/ImportCandidates.cs)先尝试原路径，再依次尝试 `.ers`、`.lua`、`.erc` 和 `.erk`。`./`、`../` 只相对于当前文件解析。无前缀路径先查工作区根，再查同目录。`@alias/path` 需要可用的挂载，挂载内部的相对导入留在该挂载内。
- [文件查询](../src/EraScript.Lsp/Services/Modules/LspProjectFiles.cs)通过 VFS 检查路径。补全、路径跳转和分析遵守同一边界。VS Code 扩展只同步三种 Era 文档的编辑缓冲区。原生 Lua 文件保存后通过文件监听通知刷新。嵌入式宿主也可通过 `OpenDocument`、`UpdateDocument`、`CloseDocument` 管理 Lua 缓冲区，对外部磁盘变更调用 `OnFileChangedOnDisk`。
- [缓存](../src/EraScript.Lsp/Services/Modules/LspDocumentCache.cs)记录选中的目标和它之前未命中的候选。改动普通脚本时，失效范围沿反向依赖传播。编辑 `.erc`、变更宿主声明或 Lua 元数据可能影响全局符号，需要重建工作区索引。更新工作区根、外部挂载或宿主目录回调也会重置分析缓存。

可以用以下命令验证[模块同步](../tests/EraScript.Tests/LspModuleTests.cs)、[描述符查询](../tests/EraScript.Tests/LspDescriptorTests.cs)与[客户端协议](../tests/EraScript.Tests/LspServerTests.cs)。

```powershell
dotnet test tests/EraScript.Tests/EraScript.Tests.csproj --filter "FullyQualifiedName~LspModuleTests|FullyQualifiedName~LspDescriptorTests|FullyQualifiedName~LspServerTests"
```

---

## 2. 统一源码格式化器（`ers fmt`）

```powershell
# 格式化整个目录（保留 //、--、/* */ 注释与空行节奏，严格幂等）
ers fmt content/

# CI 模式：仅检查是否存在未格式化文件（有差异返回退出码 1）
ers fmt content/ --check
```

---

## 3. 源码级断点调试器（`EraDebugger` & `EraDapSession`）

`EraScript.Debugging` 提供协议无关的 [EraDebugger.cs](../src/EraScript/Debugging/EraDebugger.cs) 与标准 DAP 协议会话 [EraDapServer.cs](../src/EraScript/Debugging/EraDapServer.cs)：

- **真实 `.ers` / `.erk` 行号与变量反混淆**：依托 `EraSourceMap` 自动将 Lua 行号映射回源文件行号，并将 `_u_xxxx` 还原为中文/Unicode 变量名；
- **完整步进与条件断点**：支持行断点、`ConditionEvaluator` 条件断点、`Continue`、`StepIn`、`StepOver`、`StepOut`、`Pause` 与多帧调用栈检视；
- **IDE 断连防死锁保护**：若 VS Code / Rider 异常断开连接，`DetachClient()` 会立即唤醒被挂起的虚拟机线程并将后续断点自动降级为无开销 no-op，绝不卡死游戏主循环。

宿主需把 `EraDapSession` 与执行端接到同一个 `EraDebugger`。注册 `RegisterSourceMap`，在函数出入时调用 `PushFrame` / `PopFrame`，执行到行时等待 `OnLineAsync(filePath, line, isLuaLine: true, currentLocals: locals)`。若提供的是源文件行号，使用 `isLuaLine: false`。条件表达式求值由宿主的 `ConditionEvaluator` 实现。可对照 [DAP 测试](../tests/EraScript.Tests/RoadmapV04ToV10Tests.cs)。

CLI 省略 `--port` 时使用标准输入输出。指定端口后在本机回环地址接受一次 TCP 会话。该命令只启动协议会话，运行中的游戏还需自行上报执行位置和变量。

```powershell
ers dap --port 4711
```

---

## 4. 打包和加载 EraBundle

以下示例打包数据目录，使用与 `EraRuntime` 匹配的 Lua 5.2。`--out` 以 `.cs` 结尾时生成 C#，其他扩展名输出二进制。

```powershell
ers pack example/content/data --out dist/data.erabundle --target lua52
ers pack example/content/data --out dist/CafeData.g.cs --target lua52 --namespace Cafe.Content --class CafeData
```

将生成的 C# 文件包含在宿主工程中，或直接读取二进制文件。两种路径最终都把 `EraBundle` 传给 `LoadBundleAsync`。

```csharp
using var runtime = new EraRuntime();
var bundle = Cafe.Content.CafeData.Load();
// 读取文件时改用 EraBundle.FromBytes(File.ReadAllBytes("dist/data.erabundle"))
await runtime.LoadBundleAsync(bundle);
```

需要自定义目录、依赖或脚本生成器时，先用工作台构建，检查 `build.Success`，再调用 `EraBundle.FromBuildResult(build, ws.Options.TargetLua)`。包内按单元保存虚拟路径、文件类型、Lua 源码与 SourceMap。读取器支持 ERAB v1 至 v4，写入时选择能保存所需信息的最低版本。

| 版本 | 增加的内容 |
| --- | --- |
| v1 | 编译产物和源码映射 |
| v2 | `@TEXT` 的键、原文和位置，可在加载 VM 前读取 `EraBundleEntry.KojoTexts` |
| v3 | `IsFragmentLibrary` 识别独立片段库，按导入方的虚拟路径区分同名库 |
| v4 | `entry.FileTags` 读取 `.erk`、`.ers` 和 `.erc` 的文件标签，保留 `KojoFileTags` 别名。界面用 `entry.GetVisibleKojoTexts(vm.EventFilter)` 读取可见文案 |

发布带文件标签的包之前先升级宿主读取器。只使用段落级 `@TAGS` 不会触发 v4。加载会跳过 EraScript 前端，VM 仍会执行 Lua。翻译、媒体和宿主函数需单独提供。详见 [EraBundle.cs](../src/EraScript/Packaging/EraBundle.cs)。
