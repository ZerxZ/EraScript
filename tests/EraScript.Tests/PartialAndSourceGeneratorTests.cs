using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class PartialAndSourceGeneratorTests
{
    [Fact]
    public async Task Partial_SingleFile_ClassInterfaceEnum_And_ContextualIdent_WorkEndToEnd()
    {
        const string source = """
            partial interface IGreeter {
                greet(): string
            }

            partial interface IGreeter {
                tag(): string
            }

            partial enum Phase {
                Start,
            }

            partial enum Phase {
                Finish,
            }

            partial class Hero(public name: string) : IGreeter {
                public hp: int = 100
                public greet(): string {
                    return `Hello, ${this.name}`
                }
            }

            partial class Hero {
                public mp: int = 50
                public tag(): string {
                    return `[${this.name}:${this.hp}/${this.mp}]`
                }
            }

            // partial 作为上下文关键字仍可作普通变量名
            const partial = 7
            const h = new Hero("Aria")
            return `${h.greet()}|${h.tag()}|${Phase.Finish}|${partial}`
            """;

        using var rt = EraRuntime.CreateStandalone();
        var (compiled, results) = await rt.ExecuteAsync(source, "partial_single.ers");
        Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));
        Assert.Equal("Hello, Aria|[Aria:100/50]|1|7", results[0].Read<string>());
    }

    [Fact]
    public void Partial_DuplicateWithoutPartial_Or_DuplicateMember_ReportsERA224()
    {
        var compiler = new EraCompiler();

        string missingPartial = """
            class Foo {
                public a: int = 1
            }
            partial class Foo {
                public b: int = 2
            }
            """;

        var r1 = compiler.Compile(missingPartial, "missing_partial.ers", useCache: false);
        Assert.False(r1.Success);
        Assert.Contains(r1.Diagnostics, d => d.Code == "ERA224");

        string dupMember = """
            partial class Bar(public x: int) {
                public score(): int { return this.x }
            }
            partial class Bar {
                public score(): int { return 99 }
            }
            """;

        var r2 = compiler.Compile(dupMember, "dup_member.ers", useCache: false);
        Assert.False(r2.Success);
        Assert.Contains(r2.Diagnostics, d => d.Code == "ERA224" && d.Message.Contains("score"));

        string dupCtor = """
            partial class Baz(public a: int) {}
            partial class Baz(public b: int) {}
            """;

        var r3 = compiler.Compile(dupCtor, "dup_ctor.ers", useCache: false);
        Assert.False(r3.Success);
        Assert.Contains(r3.Diagnostics, d => d.Code == "ERA224");
    }

    [Fact]
    public async Task SourceGenerator_BuiltInAutoSummary_And_ErcCatalog_WorkWithCrossFilePartial()
    {
        var ws = EraWorkspace.Create("gen_demo", new EraWorkspaceOptions
        {
            TargetLua = LuaTarget.Lua52,
            StrictFileSeparation = true,
        })
            .AddGenerator(new AutoSummaryGenerator())
            .AddGenerator(new ErcCatalogGenerator());

        ws.AddBuildString("data/world.erc", """
            game("demo_world")
                set_version("0.5.0")

            talent("brave")
                set_name("勇敢")

            chara("aria")
                set_name("艾莉娅")
            """);

        ws.AddBuildString("scripts/hero.ers", """
            export interface IDescribable {
                describe(): string
            }

            @AutoSummary
            export partial class HeroCard(
                public name: string,
                public level: int = 1,
            ) : IDescribable {
                public title: string = "Novice"
            }
            """);

        ws.AddBuildString("scripts/consumer.ers", """
            import { HeroCard } from "./hero.ers"
            import { GAME_KEY, GAME_VERSION, CHARA_KEYS } from "../generated/erc_catalog.g.ers"

            export function run_check(): string {
                const c = new HeroCard("Aria", 5)
                return `${c.describe()}|${GAME_KEY}@${GAME_VERSION}|charas=${CHARA_KEYS.length}`
            }
            """);

        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join('\n', build.Diagnostics));
        Assert.NotNull(build.GeneratedSources);
        Assert.Equal(2, build.GeneratedSources!.Count);
        Assert.Contains(build.GeneratedSources, g => g.VirtualPath == "generated/HeroCard.summary.g.ers");
        Assert.Contains(build.GeneratedSources, g => g.VirtualPath == "generated/erc_catalog.g.ers");

        using var rt = EraRuntime.CreateStandalone();
        var heroUnit = build.Units.Single(u => u.VirtualPath == "scripts/hero.ers");
        var catUnit = build.Units.Single(u => u.VirtualPath == "generated/erc_catalog.g.ers");
        var consumerUnit = build.Units.Single(u => u.VirtualPath == "scripts/consumer.ers");

        var heroExp = await rt.State.DoStringAsync(heroUnit.CompileResult.LuaCode, heroUnit.VirtualPath);
        var catExp = await rt.State.DoStringAsync(catUnit.CompileResult.LuaCode, catUnit.VirtualPath);
        rt.RegisterModule("./hero.ers", heroExp[0]);
        rt.RegisterModule("../generated/erc_catalog.g.ers", catExp[0]);

        var consumerExp = await rt.State.DoStringAsync(consumerUnit.CompileResult.LuaCode, consumerUnit.VirtualPath);
        var runFn = consumerExp[0].Read<LuaTable>()["run_check"].Read<LuaFunction>();
        var res = await rt.CallAsync(runFn, [], consumerUnit.VirtualPath);
        Assert.Equal("HeroCard(name=Aria, level=5, title=Novice)|demo_world@0.5.0|charas=1", res[0].Read<string>());
    }

    [Fact]
    public async Task SourceGenerator_AutoSummary_ReportsERA225_WhenClassIsNotPartial()
    {
        var ws = EraWorkspace.Create("missing_partial_gen")
            .AddGenerator(new AutoSummaryGenerator());

        ws.AddBuildString("scripts/bad.ers", """
            @AutoSummary
            export class ForgotPartial(public name: string) {
            }
            """);

        var build = await ws.BuildAsync();
        Assert.False(build.Success);
        Assert.Contains(build.Diagnostics, d => d.Code == "ERA225");
    }

    [Fact]
    public async Task BuildErs_ZeroFooter_AutoBuilds_And_RunsScriptDefinedSourceGenerator()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_gen_build_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "dist");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "scripts"));

            File.WriteAllText(Path.Combine(tempRoot, "scripts", "npc.ers"), """
                @AutoGreet
                @AutoSummary
                export partial class CafeNpc(public name: string) {
                }
                """);

            File.WriteAllText(Path.Combine(tempRoot, "scripts", "use_npc.ers"), """
                import { CafeNpc } from "./npc.ers"
                export function test_npc(): string {
                    const n = new CafeNpc("Leo")
                    return `${n.greet()} / ${n.describe()}`
                }
                """);

            // 注意：末尾完全没有 build_all() 与 return { ... } 样板！
            string buildPath = Path.Combine(tempRoot, "build.ers");
            File.WriteAllText(buildPath, """
                set_project("auto_gen_pack")
                set_version("2.0.0")
                set_target_lua("lua52")
                add_rules("era.strict_roles")

                generator("auto_greet")
                    on_generate(ctx => {
                        const targets = ctx.classes("AutoGreet")
                        for (targets) {
                            ctx.add_source(`${it.name}.greet.g.ers`,
                                `export partial class ${it.name} {\n    public greet(): string {\n        return "Hi, I am " + this.name\n    }\n}\n`)
                        }
                    })
                generator_end()

                target("auto_gen_pack")
                    set_outdir(OUTPUT_DIR ?? "dist", true)
                    add_files("scripts/**/*.ers")
                    add_generators("auto_greet", "era.auto_summary")
                target_end()
                """);

            using var rt = new EraRuntime().UseCoreStd();
            var (compiled, report) = await rt.RunBuildScriptAsync(buildPath, outDir);
            Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));
            Assert.True(report["success"].Read<bool>());
            Assert.Equal("auto_gen_pack", report["project"].Read<string>());
            Assert.Equal("2.0.0", report["version"].Read<string>());
            Assert.Equal(2, (int)report["generated_count"].Read<double>());
            Assert.True(File.Exists(Path.Combine(outDir, "generated", "CafeNpc.greet.g.ers")));
            Assert.True(File.Exists(Path.Combine(outDir, "generated", "CafeNpc.summary.g.ers")));

            // 在运行时验证自动合并的 greet() 与 describe() 均可直接执行
            var luaByFile = report["lua_by_file"].Read<LuaTable>();
            using var runRt = EraRuntime.CreateStandalone();
            var npcExp = await runRt.State.DoStringAsync(luaByFile["scripts/npc.ers"].Read<string>(), "scripts/npc.ers");
            runRt.RegisterModule("./npc.ers", npcExp[0]);

            var useExp = await runRt.State.DoStringAsync(luaByFile["scripts/use_npc.ers"].Read<string>(), "scripts/use_npc.ers");
            var fn = useExp[0].Read<LuaTable>()["test_npc"].Read<LuaFunction>();
            var callRes = await runRt.CallAsync(fn, [], "scripts/use_npc.ers");
            Assert.Equal("Hi, I am Leo / CafeNpc(name=Leo)", callRes[0].Read<string>());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BuiltInStringBuilder_WorksIdenticallyAcrossAllZeroStdlibVmBackends()
    {
        const string script = """
            function build_code(sb: StringBuilder, fields: string[]): string {
                sb.append_line("class Demo {")
                  .indent()
                  .append_indent("fields = [")
                  .append_join(", ", fields)
                  .append_line("]")
                  .dedent()
                  .append("}")
                return sb.to_string()
            }

            const sb = new StringBuilder()
            const empty_before = sb.is_empty
            const code = build_code(sb, ["a", "b", "c"])
            const len_after = sb.length
            const empty_after = sb.is_empty

            sb.clear()
            const empty_cleared = sb.is_empty && sb.length == 0 && sb.indent_level == 0
            sb.append("你好").append_join("-", [1, 2, 3])
            const unicode_len = sb.length
            const tail = sb.to_string()

            return `${empty_before}|${empty_after}|${empty_cleared}|${len_after}|${unicode_len}|${tail}|${code}`
            """;

        const string expected = "true|false|true|37|7|你好1-2-3|class Demo {\n    fields = [a, b, c]\n}";

        // 1. EraRuntime (LuaCSharp)
        using (var rt = EraRuntime.CreateStandalone())
        {
            var (compiled, results) = await rt.ExecuteAsync(script, "sb_test.ers");
            Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));
            Assert.Equal(expected, results[0].Read<string>());
        }

        // 2. 全后端零标准库一致执行（LuaCSharp / NLua / MoonSharp / NuLua Lua54 / NuLua Luau）
        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
            () => NuLuaBackend.CreateLua54(),
            () => NuLuaBackend.CreateLuau(),
        ];

        foreach (var factory in factories)
        {
            using var engine = EraEngine.CreateStandalone(factory());
            var (compiled, results) = await engine.ExecuteAsync(script, "sb_backend.ers");
            Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));
            Assert.Equal(expected, results[0]?.ToString());
        }
    }
}
