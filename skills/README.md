# EraScript AI Agent Skills

`skills/` 包含五个可以独立复制的 Skill。每个子目录的入口是含 YAML 元数据的 `SKILL.md`，配套资料放在同目录的 `references/`。仓库使用的 [`.agents/skills/`](../.agents/skills/) 与这五个子目录内容一致。此安装说明只保留在 `skills/`。

剧本局部变量、跨章 `@STATE`、布尔条件与 `@PRESET` 组合的写法见[语法参考](erascript/references/syntax-and-generics.md)。进度快照与语言资源的查找顺序见[宿主接入](erascript/references/csharp-interop-and-backends.md)，多语言清单验证见[工具技能](erascript-modding-and-tooling/SKILL.md)。

[编辑器操作](erascript-modding-and-tooling/SKILL.md)包括导入修复、跨文件重命名、项目角色类型与舞台资源提示。修改这些能力时参考[上游开发](erascript-dev/SKILL.md)。

## 按任务选择

| Skill | 适用任务 | 可直接交给助手的任务示例 |
| --- | --- | --- |
| [erascript](erascript/SKILL.md) | 编写三类脚本、C# 绑定、配置与口上生成器、工作台、本地化和诊断 | 给配方增加 `set_ingredient`，再为 `@CUTIN` 安装带本地化的演出函数 |
| [xmake-dsl-design](xmake-dsl-design/SKILL.md) | `build.ers`、`.erc`、`mod.erc` 的作用域、默认值、构建规则与脚本生成器 | 将角色默认值移到 `_defaults.erc`，配置正式构建跳过调试口上 |
| [era-game-architecture](era-game-architecture/SKILL.md) | 设计角色、三种素質、存档、日程与口上分层 | 把角色 CSV 拆成独立定义，保留等级、关系和日程 |
| [erascript-modding-and-tooling](erascript-modding-and-tooling/SKILL.md) | 社区 Mod、挂载、配额、热重载、CLI、LSP、DAP 与打包 | 核对两个 Mod 的依赖、覆写路径和钩子顺序，打包 Lua 5.2 产物 |
| [erascript-dev](erascript-dev/SKILL.md) | 上游编译器、Roslyn、运行时和工具链维护 | 新增一种内置口上命令，检查去糖、格式化、LSP 和语法产物 |

## 安装到另一个项目

从 EraScript 仓库根运行以下 PowerShell 示例。把 `../MyGame` 换成实际项目路径。默认选择四个创作和集成 Skill。维护编译器时可加上 `erascript-dev`。按助手支持的发现路径选择 `.agents/skills` 或 `.claude/skills`，也可以把 `$destination` 改成用户级目录。

```powershell
$destination = Join-Path '../MyGame' '.agents/skills'
$names = 'erascript', 'xmake-dsl-design', 'era-game-architecture', 'erascript-modding-and-tooling'
New-Item -ItemType Directory -Force -Path $destination | Out-Null
foreach ($name in $names) {
    Copy-Item -LiteralPath (Join-Path 'skills' $name) -Destination $destination -Recurse -Force
}
```

复制会覆盖目标中同名文件。保留完整目录，确保入口里的相对链接能找到参考资料。安装后检查助手能否发现对应的 `name`，例如让它用 `erascript` 解释一个 `.erk` 文件中的 `@CHOICE`。

## 更新与检查

改动入口或参考资料后，同步对应的两个子目录。下面的命令逐个比较五个 Skill，`git diff --no-index` 无差异时返回 0。

```powershell
foreach ($skill in Get-ChildItem -Directory skills) {
    git diff --no-index -- $skill.FullName (Join-Path '.agents/skills' $skill.Name)
    if ($LASTEXITCODE -ne 0) { throw "Skill mismatch $($skill.Name)" }
}
```

仓库内的命令和示例以[生成器指南](../docs/GENERATORS_AND_LOCALIZATION.md)、[工具链指南](../docs/LSP_AND_DEBUGGER.md)及[示例工程](../example/README.md)为准。
