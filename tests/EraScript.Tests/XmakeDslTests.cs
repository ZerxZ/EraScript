using EraScript.Ast;
using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Lsp.Protocol;
using EraScript.Lsp.Services;
using EraScript.Parsing;
using EraScript.Runtime;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;
using EraScript.Visual;
using EraScript.Workspace;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class XmakeDslTests
{
    [Fact]
    public async Task XmakeBuildDsl_DeclarativeProject_Globs_Options_Hooks_And_EmitAll()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_xmake_build_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "dist");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "data", "chara"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "scripts"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "kojo", "aria"));

            File.WriteAllText(Path.Combine(tempRoot, "data", "base_defaults.erc"), """
                set_stamina(1000)
                add_talents("cheerful")
                """);

            File.WriteAllText(Path.Combine(tempRoot, "data", "world.erc"), """
                talent("bravery")
                    set_name("胆量")
                    set_kind("graded")
                    set_range(-1, 1)
                    set_default(0)

                talent("barista_ace")
                    set_name("首席咖啡师")
                """);

            File.WriteAllText(Path.Combine(tempRoot, "data", "chara", "aria.erc"), """
                includes("../base_defaults.erc")

                chara("aria")
                    set_name("艾莉娅")
                    add_talents("barista_ace")
                    set_talent("bravery", 1)
                """);

            File.WriteAllText(Path.Combine(tempRoot, "scripts", "logic.ers"), """
                export function double_favor(v: int): int {
                    return v * 2
                }
                """);

            File.WriteAllText(Path.Combine(tempRoot, "kojo", "aria", "opening.erk"), """
                @TALK(priority: 100)
                @KOJO opening
                aria.smile: 早安！
                """);

            File.WriteAllText(Path.Combine(tempRoot, "kojo", "aria", "debug_test.erk"), """
                @TALK(priority: 10)
                @KOJO debug_only
                aria.smile: 调试用台词。
                """);

            const string buildScript = """
                set_project("demo_cafe")
                set_version("1.2.3")
                set_target_lua("lua54")
                add_rules("era.strict_roles", "era.emit_annotations", "era.emit_meta")
                add_defines({ PACK_VERSION: 2 })

                option("include_debug_kojo")
                    set_default(false)
                    set_values(false, true)
                    set_description("是否打包调试用口上")
                option_end()

                let lifecycle = []

                target("demo_cafe")
                    set_outdir(OUT_DIR, true)
                    add_files("data/**/*.erc", "scripts/**/*.ers", "kojo/**/*.erk")
                    remove_files("kojo/**/debug_*.erk")
                    add_i18n("json", "godot_csv")

                    if (has_config("include_debug_kojo")) {
                        add_files("kojo/**/debug_*.erk")
                    }

                    before_build(ctx => {
                        lifecycle.push(`before:${ctx.target}`)
                    })

                    on_file_parsed(msg => {
                        if (msg.file == "data/world.erc") {
                            add_build_string("generated/manifest.ers",
                                "#assert(PACK_VERSION == 2, \"version mismatch\")\nexport const BUILD_TAG = \"demo\"\n")
                        }
                    })

                    after_build(rep => {
                        lifecycle.push(`after:${rep.file_count}`)
                    })
                target_end()

                const rep = build_all()
                return {
                    success: rep.success,
                    project: rep.project,
                    version: rep.version,
                    file_count: rep.file_count,
                    kojo_count: rep.kojo_count,
                    debug_flag: get_config("include_debug_kojo"),
                    lifecycle_count: lifecycle.length,
                    first_event: lifecycle[0],
                    last_event: lifecycle[1],
                    meta_lua_path: rep.meta_lua_path,
                    luarc_path: rep.luarc_path,
                }
                """;

            // 1. 默认关闭 include_debug_kojo：应排除 debug_test.erk（kojo_count == 1，总文件 3 erc + 2 ers + 1 erk = 6）
            using (var rt = new EraRuntime().UseCoreStd().UseWorkspace(tempRoot))
            {
                rt.SetGlobal("OUT_DIR", outDir);
                var (compiled, results) = await rt.ExecuteAsync(buildScript, "build.ers");
                Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));

                var tbl = results[0].Read<LuaTable>();
                Assert.True(tbl["success"].Read<bool>());
                Assert.Equal("demo_cafe", tbl["project"].Read<string>());
                Assert.Equal("1.2.3", tbl["version"].Read<string>());
                Assert.Equal(6, (int)tbl["file_count"].Read<double>());
                Assert.Equal(1, (int)tbl["kojo_count"].Read<double>());
                Assert.False(tbl["debug_flag"].Read<bool>());
                Assert.Equal(2, (int)tbl["lifecycle_count"].Read<double>());
                Assert.Equal("before:demo_cafe", tbl["first_event"].Read<string>());
                Assert.Equal("after:6", tbl["last_event"].Read<string>());
                Assert.True(File.Exists(tbl["meta_lua_path"].Read<string>()));
                Assert.True(File.Exists(tbl["luarc_path"].Read<string>()));
                Assert.True(File.Exists(Path.Combine(outDir, "demo_cafe.paratranz.json")));
                Assert.True(File.Exists(Path.Combine(outDir, "demo_cafe.godot.csv")));
            }

            // 2. 通过宿主覆写 include_debug_kojo = true：应重新包含 debug_test.erk（kojo_count == 2，总文件 7）
            using (var rtWithDebug = new EraRuntime().UseCoreStd().UseWorkspace(
                tempRoot,
                new Dictionary<string, object?> { ["include_debug_kojo"] = true }))
            {
                rtWithDebug.SetGlobal("OUT_DIR", outDir);
                var (compiled, results) = await rtWithDebug.ExecuteAsync(buildScript, "build.ers");
                Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));

                var tbl = results[0].Read<LuaTable>();
                Assert.True(tbl["success"].Read<bool>());
                Assert.Equal(7, (int)tbl["file_count"].Read<double>());
                Assert.Equal(2, (int)tbl["kojo_count"].Read<double>());
                Assert.True(tbl["debug_flag"].Read<bool>());
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task XmakeBuildDsl_MultiTarget_CustomRule_And_Includes()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_xmake_multi_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "sub"));
            File.WriteAllText(Path.Combine(tempRoot, "sub", "mod_a.ers"), """
                #assert(RULE_TAG == 42, "custom rule define must apply")
                export const A = 1
                """);
            File.WriteAllText(Path.Combine(tempRoot, "sub", "build.ers"), """
                target("sub_mod")
                    add_files("*.ers")
                    remove_files("build.ers")
                target_end()
                """);

            File.WriteAllText(Path.Combine(tempRoot, "core.ers"), """
                #assert(RULE_TAG == 42, "custom rule define must apply")
                #assert(CORE_ONLY == true, "target define must apply")
                export const CORE = 2
                """);

            const string rootBuild = """
                set_project("workspace_multi")
                set_target_lua("lua54")

                rule("common_meta")
                    add_defines({ RULE_TAG: 42 })
                    add_rules("era.emit_annotations")
                rule_end()

                add_rules("common_meta")

                target("core")
                    add_defines("CORE_ONLY", true)
                    add_files("core.ers")
                target_end()

                includes("sub")

                const rep = build_all()
                return {
                    success: rep.success,
                    file_count: rep.file_count,
                    core_ok: rep.targets.core.success,
                    sub_ok: rep.targets.sub_mod.success,
                }
                """;

            using var rt = new EraRuntime().UseCoreStd().UseWorkspace(tempRoot);
            var (compiled, results) = await rt.ExecuteAsync(rootBuild, "build.ers");
            Assert.True(compiled.Success, string.Join('\n', compiled.Diagnostics));

            var tbl = results[0].Read<LuaTable>();
            Assert.True(tbl["success"].Read<bool>());
            Assert.Equal(2, (int)tbl["file_count"].Read<double>());
            Assert.True(tbl["core_ok"].Read<bool>());
            Assert.True(tbl["sub_ok"].Read<bool>());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task XmakeErc_DesugarsToStandardAst_InheritsDefaults_And_MergesTalentsAtRuntime()
    {
        var ws = EraWorkspace.Create("xmake_erc_test", new EraWorkspaceOptions
        {
            TargetLua = LuaTarget.Lua52,
            StrictFileSeparation = true,
        });

        ws.AddBuildString("data/base_defaults.erc", """
            set_stamina(1000)
            set_energy(900)
            add_talents("cheerful", "shy")
            set_schedule({ morning: "counter", evening: "terrace" })
            """);

        ws.AddBuildString("data/world.erc", """
            game("starlight")
                set_name("星光")
                set_version("0.2.0")

            talent("barista_ace")
                set_name("首席咖啡师")
                set_category("skill")

            talent("shy")
                set_name("害羞")
                set_category("personality")

            talent("bravery")
                set_name("胆量")
                set_kind("graded")
                set_range(-1, 1)
                set_default(0)

            talent("element")
                set_name("属性")
                set_kind("enum")
                set_values("light", "dark", "fire")
            talent_end()

            item("beans")
                set_name("咖啡豆")
                set_price(120)

            location("counter")
                set_name("吧台")

            location("terrace")
                set_name("露台")

            flag("vip")
                set_name("贵宾")
                set_scope("global")
                set_default(false)
            """);

        ws.AddBuildString("data/chara/aria.erc", """
            includes("../base_defaults.erc")

            chara("aria")
                set_id(1001)
                set_name("艾莉娅")
                add_talents("barista_ace", "gentle")
                set_talent("bravery", 1)
                set_talent("element", "light")
                remove_talents("shy")
            chara_end()
            """);

        var build = await ws.BuildAsync();
        Assert.True(build.Success, string.Join('\n', build.Diagnostics));
        Assert.Equal(3, build.Units.Count);

        using var rt = new EraRuntime()
            .UseCoreStd()
            .UseModuleResolver(spec => spec.EndsWith("base_defaults.erc", StringComparison.OrdinalIgnoreCase) ? "" : null);
        foreach (var unit in build.Units)
        {
            await rt.State.DoStringAsync(unit.CompileResult.LuaCode, unit.VirtualPath);
        }

        var aria = rt.Configs.Find("chara", "aria");
        Assert.NotNull(aria);
        Assert.Equal(1001, (int)aria!.Data["id"].Read<double>());
        Assert.Equal(1000, (int)aria.Data["stamina"].Read<double>());
        Assert.Equal(900, (int)aria.Data["energy"].Read<double>());
        Assert.Equal("艾莉娅", aria.Data["name"].Read<string>());

        var talents = aria.Data["talents"].Read<LuaTable>();
        Assert.True(talents["cheerful"].Read<bool>());
        Assert.True(talents["barista_ace"].Read<bool>());
        Assert.True(talents["gentle"].Read<bool>());
        Assert.Equal(1, (int)talents["bravery"].Read<double>());
        Assert.Equal("light", talents["element"].Read<string>());
        Assert.Equal(LuaValueType.Nil, talents["shy"].Type);
    }

    [Fact]
    public void XmakeErc_EnforcesERA207_ERA222_ERA217_And_CoexistsWithBraceStyleAndCustomKind()
    {
        var catalog = HostTypeCatalog.CreateDefault();
        catalog.RegisterConfigKind("recipe");
        var compiler = new EraCompiler(catalog);

        // 1. 纯 Xmake 风格 DSL + 宿主自定义 recipe 块（同时确认旧式花括号语法已被拒绝）
        string pureXmakeErc = """
            talent("bravery")
                set_kind("graded")
                set_range(-1, 1)

            talent("element")
                set_kind("enum")
                set_values("light", "dark")

            recipe("star_latte")
                set_name("星光拿铁")
                set_price(68)
            recipe_end()

            chara("aria")
                set_name("艾莉娅")
                set_talent("bravery", -1)
                set_talent("element", "dark")

            chara("leo")
                set_name("雷欧")
                set_talent(bravery, 1)
                set_talent(element, light)
            """;

        var ok = compiler.Compile(pureXmakeErc, "pure_xmake.erc", useCache: false);
        Assert.True(ok.Success, string.Join('\n', ok.Diagnostics));

        var rejectedBrace = compiler.Compile("chara leo { name: \"雷欧\" }", "legacy_brace.erc", useCache: false);
        Assert.False(rejectedBrace.Success);
        Assert.Contains(rejectedBrace.Diagnostics, d => d.Code == "ERA100");

        // 2. Xmake 风格 .erc 同样触发 ERA222（分级越界 & 非法枚举）和 ERA207（未知素質）
        string badTalentErc = """
            talent("bravery")
                set_kind("graded")
                set_range(-1, 1)

            talent("element")
                set_kind("enum")
                set_values("light", "dark")

            chara("bad")
                set_talent("bravery", 5)
                set_talent("element", "plasma")
                add_talents("nonexistent_talent")
            """;

        var bad = compiler.Compile(badTalentErc, "bad_talent.erc", useCache: false);
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA222" && d.Message.Contains("bravery"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA222" && d.Message.Contains("element"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA207" && d.Message.Contains("nonexistent_talent"));

        // 3. 运行期函数调用仍被 .erc 严格拒绝（ERA217）
        string runtimeInErc = """
            chara("aria")
                set_name("艾莉娅")
            chara_end()
            nar("不能在 .erc 中执行运行期逻辑")
            """;

        var rejected = compiler.Compile(runtimeInErc, "bad_runtime.erc", useCache: false);
        Assert.False(rejected.Success);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "ERA217");
    }

    [Fact]
    public void ErcVisualCodec_ParsesXmakeStyleErc_IntoVisualDocument()
    {
        const string xmakeErc = """
            // Xmake 风格角色配置
            includes("../base_defaults.erc")

            chara("aria")
                set_id(1001)
                set_name("艾莉娅")
                add_talents("cheerful")
            """;

        var doc = ErcVisualCodec.FromSource(xmakeErc, "data/chara/aria.erc");
        Assert.Empty(doc.Diagnostics);
        Assert.Single(doc.Includes);
        Assert.Equal("../base_defaults.erc", doc.Includes[0]);
        Assert.Single(doc.Blocks);
        Assert.Equal("chara", doc.Blocks[0].Kind);
        Assert.Equal("aria", doc.Blocks[0].Key);
        Assert.Contains(doc.Blocks[0].Fields, f => f.Key == "id" && f.NumberValue == 1001);
        Assert.Contains(doc.Blocks[0].Fields, f => f.Key == "name" && f.StringValue == "艾莉娅");
        Assert.Contains(doc.Blocks[0].Fields, f => f.Key == "add_talents" && f.ArrayValues is ["cheerful"]);
    }

    [Fact]
    public void ErcBareIdentifiers_CompileAndValidate_EquivalentToStrings()
    {
        const string ercSrc = """
            const DEFAULT_ORDER = 10

            talent(barista_ace)
                set_name("首席咖啡师")
                set_category(skill)
                set_order(DEFAULT_ORDER)

            talent(bravery)
                set_name("胆量")
                set_category(personality)
                set_kind(graded)
                set_range(-1, 1)
                set_default(0)

            talent(element)
                set_name("属性")
                set_category(faction)
                set_kind(enum)
                set_values(light, dark)
                set_default(light)

            flag(cafe_open)
                set_name("营业中")
                set_scope(global)
                set_type(bool)
                set_default(true)

            location(counter)
                set_name("吧台")
                set_connections(lobby)

            chara(aria)
                set_name("艾莉娅")
                set_kojo_style(gentle)
                set_talents(barista_ace)
                add_talents({ element: light })
                set_talent(bravery, 1)
                set_talent(element, dark)
                set_schedule({ morning: counter })
            """;

        var compiler = new EraCompiler();
        var compiled = compiler.Compile(ercSrc, "world_bare.erc", useCache: false);
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.ToString())));

        // 确认 const DEFAULT_ORDER 没有被转成字符串，而裸标识符已被规约为字符串字面量
        Assert.Contains("[\"order\"] = DEFAULT_ORDER", compiled.LuaCode);
        Assert.Contains("[\"kind\"] = \"enum\"", compiled.LuaCode);
        Assert.Contains("[\"values\"] = { \"light\", \"dark\" }", compiled.LuaCode);
        Assert.Contains("[\"default\"] = \"light\"", compiled.LuaCode);
        Assert.Contains("[\"scope\"] = \"global\"", compiled.LuaCode);
        Assert.Contains("[\"type\"] = \"bool\"", compiled.LuaCode);
        Assert.Contains("[\"morning\"] = \"counter\"", compiled.LuaCode);

        // 非法枚举值 / 未知素質仍触发编译期强类型检查 ERA222 / ERA207
        const string badErc = """
            talent(element)
                set_kind(enum)
                set_values(light, dark)

            chara(aria)
                set_talent(element, invalid_elem)
                add_talents(not_registered_talent)
            """;
        var bad = compiler.Compile(badErc, "bad_bare.erc", useCache: false);
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA222");
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA207");
    }

    [Fact]
    public async Task BuildErs_TypedConstantEnums_RunAndTypeCheck()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_const_enums_{Guid.NewGuid():N}");
        string outDir = Path.Combine(tempRoot, "dist");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "data"));
            File.WriteAllText(Path.Combine(tempRoot, "data", "world.erc"), """
                chara(aria)
                    set_name("艾莉娅")
                """);

            const string buildScript = """
                set_project("typed_consts_demo")
                set_version("1.0.0")
                set_target_lua(LuaTarget.Lua54)
                add_rules(EraRule.StrictRoles, EraRule.EmitMeta)

                generator("count_charas")
                    on_generate(ctx => {
                        let charas = ctx.configs(ConfigKind.Chara)
                        ctx.add_source("count.g.ers", `export const CHARA_COUNT = ${charas.length}`)
                    })
                generator_end()

                target("app")
                    set_outdir(OUT_DIR, true)
                    add_files("data/**/*.erc")
                    add_generators("count_charas", EraGenerator.AutoSummary)
                    add_i18n(I18n.Json, I18n.Po)
                target_end()

                const rep = build_all()
                return {
                    success: rep.success,
                    project: rep.project,
                    file_count: rep.file_count,
                }
                """;

            using (var rt = new EraRuntime().UseCoreStd().UseWorkspace(tempRoot))
            {
                rt.SetGlobal("OUT_DIR", outDir);
                var (compile, values) = await rt.ExecuteAsync(buildScript, "build.ers");
                Assert.True(compile.Success, string.Join("; ", compile.Diagnostics.Select(d => d.ToString())));
                var tbl = values[0].Read<LuaTable>();
                Assert.True(tbl["success"].Read<bool>());
                Assert.Equal("typed_consts_demo", tbl["project"].Read<string>());
                Assert.True(Directory.GetFiles(outDir, "*count*.lua", SearchOption.AllDirectories).Length > 0);
            }

            // 编译期校验：拼错 LuaTarget.Lua99 直接报 ERA206
            var catalog = HostTypeCatalog.CreateStandalone();
            EraBuildDslGlobals.RegisterToCatalog(catalog);
            EraBuildDslGlobals.RegisterConstantsToCatalog(catalog);
            var compiler = new EraCompiler(catalog);
            var typoResult = compiler.Compile("set_target_lua(LuaTarget.Lua99)", "build.ers", useCache: false);
            Assert.False(typoResult.Success);
            Assert.Contains(typoResult.Diagnostics, d => d.Code == "ERA206");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EraConfigGenerator_CustomConfig_Desugar_Hydration_Workspace_VisualCodec_And_Lsp()
    {
        const string ercSrc = """
            defaults("recipe")
                set_tags(hot, cafe)
                set_temp_range(60, 80)

            recipe("latte")
                set_name("焦糖拿铁")
                set_price(42)
                set_category(classic)
                add_tags(creamy)
                set_ingredient("milk", 2)
                set_ingredient("espresso", 1)

            配方("iced_mocha")
                extends("latte")
                set_name("冰摩卡")
                set_price(48)
                set_category(seasonal)
                remove_tags(hot)
                add_tags(iced)
                set_temp_range(4, 10)
                set_ingredient("chocolate", 2)
            """;

        // 1. 单点真源注册：零手写去糖表、零反射反序列化
        var catalog = HostTypeCatalog.CreateDefault();
        RecipeTestConfig.RegisterToCatalog(catalog);

        var (ast, diags) = EraParser.Parse(ercSrc, "data/recipes.erc", catalog);
        Assert.Empty(diags);
        Assert.NotNull(ast);

        var defaultsDecl = Assert.Single(ast!.Declarations.OfType<DefaultsDecl>());
        var configs = ast.Declarations.OfType<ConfigDecl>().ToArray();
        Assert.Equal(2, configs.Length);
        Assert.All(configs, c => Assert.Equal("recipe", c.Kind));

        var latte = RecipeTestConfig.FromConfigDecl(configs[0], defaultsDecl.Entries);
        Assert.Equal("latte", latte.Key);
        Assert.Equal("焦糖拿铁", latte.Name);
        Assert.Equal(42, latte.Price);
        Assert.Equal("classic", latte.Category);
        Assert.Equal(["hot", "cafe", "creamy"], latte.Tags);
        Assert.Equal(60, latte.MinTemp);
        Assert.Equal(80, latte.MaxTemp);
        Assert.Equal(2, latte.Ingredients["milk"]);
        Assert.Equal(1, latte.Ingredients["espresso"]);

        var icedMocha = RecipeTestConfig.FromConfigDecl(configs[1], defaultsDecl.Entries);
        Assert.Equal("iced_mocha", icedMocha.Key);
        Assert.Equal("latte", icedMocha.Extends);
        Assert.Equal("seasonal", icedMocha.Category);
        Assert.Equal(["cafe", "iced"], icedMocha.Tags);
        Assert.Equal(4, icedMocha.MinTemp);
        Assert.Equal(10, icedMocha.MaxTemp);
        Assert.Equal(2, icedMocha.Ingredients["chocolate"]);

        // 2. ErcVisualCodec 自动从 ConfigDescriptor 识别 Tags 为数组字段
        var visualDoc = ErcVisualCodec.FromSource(ercSrc, "data/recipes.erc", catalog);
        Assert.Empty(visualDoc.Diagnostics);
        Assert.Equal(2, visualDoc.Blocks.Count);
        Assert.Contains(visualDoc.Blocks[0].Fields, f => f.Key == "add_tags" && f.ArrayValues is ["creamy"]);

        // 3. EraWorkspace 自动导出强类型 Recipes.<key> Schema 至 .ers，并静态拦截拼写错误
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_eraconfig_gen_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "data"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "scripts"));
            File.WriteAllText(Path.Combine(tempRoot, "data", "recipes.erc"), ercSrc);
            File.WriteAllText(Path.Combine(tempRoot, "scripts", "menu.ers"), """
                export function total_featured_price(): int {
                    return Recipes.latte.price + Recipes.iced_mocha.price + Recipes.iced_mocha.min_temp
                }
                """);

            var ws = EraWorkspace.Create("recipe_demo", new EraWorkspaceOptions { BaseDirectory = tempRoot });
            RecipeTestConfig.RegisterToCatalog(ws.Compiler.Catalog);
            ws.AddBuildDirectory(tempRoot);

            var report = await ws.BuildAsync();
            Assert.True(report.Success, string.Join("; ", report.Diagnostics.Select(d => d.ToString())));

            // 拼写错误的配方键在编译期直接报 ERA206
            var checkCompiler = new EraCompiler(ws.Compiler.Catalog);
            var badCheck = checkCompiler.Compile("const p = Recipes.unknown_drink.price", "bad_menu.ers", useCache: false);
            Assert.False(badCheck.Success);
            Assert.Contains(badCheck.Diagnostics, d => d.Code == "ERA206");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }

        // 4. EraLspFeatures 自动共享同一份 [EraConfig] 描述符（顶层块补全、块内动词补全、悬停文档、参数签名提示）
        var lspWs = new EraLspWorkspace { ConfigureCatalog = RecipeTestConfig.RegisterToCatalog };
        var lsp = new EraLspFeatures(lspWs);
        string uri = EraLspWorkspace.FilePathToUri(Path.Combine(Path.GetTempPath(), "EraScript-" + Guid.NewGuid().ToString("N"), "lsp_recipes.erc"));
        const string lspSrc = """
            recipe("latte")
                set_temp_range(65, 85)
                set_ingredient("milk", 
            """;
        lspWs.OpenDocument(uri, lspSrc);
        var doc = lspWs.AnalyzeDocument(uri)!;

        var topComp = lsp.GetCompletions(doc, new LspPosition(0, 2));
        Assert.Contains(topComp.Items, i => i.Label == "recipe");

        var innerComp = lsp.GetCompletions(doc, new LspPosition(1, 4));
        Assert.Contains(innerComp.Items, i => i.Label == "set_temp_range");
        Assert.Contains(innerComp.Items, i => i.Label == "set_ingredient");
        Assert.Contains(innerComp.Items, i => i.Label == "remove_tags");
        Assert.Contains(innerComp.Items, i => i.Label == "recipe_end");

        var hover = lsp.GetHover(doc, new LspPosition(1, 8));
        Assert.NotNull(hover);
        Assert.Contains("set_temp_range(min_temp: int, max_temp: int) => void", hover!.Contents.Value);
        Assert.Contains("设置最佳饮用温度区间", hover.Contents.Value);

        var sigHelp = lsp.GetSignatureHelp(doc, new LspPosition(2, 27));
        Assert.NotNull(sigHelp);
        Assert.Equal(1, sigHelp!.ActiveParameter);
        Assert.Contains("amount: int", sigHelp.Signatures[0].Label);
    }

    [Fact]
    public void EraConfigGenerator_BuiltInConfigs_Hydrate_Chara_And_Location_ZeroReflection()
    {
        const string ercSrc = """
            chara("aria")
                set_id(1001)
                set_name("艾莉娅")
                set_call_name("小艾")
                set_kojo_style(gentle)
                add_talents(barista_ace, night_owl)
                set_talent(bravery, 2)
                set_talent(element, light)
                set_skill("barista", 4)
                set_relation(leo, 55)
                set_schedule_slot(morning, counter)

            location("counter")
                set_name("主吧台")
                set_connections(terrace, lobby)
                add_tags(indoor, public)
            """;

        var (ast, diags) = EraParser.Parse(ercSrc, "data/world.erc");
        Assert.Empty(diags);
        Assert.NotNull(ast);

        var decls = ast!.Declarations.OfType<ConfigDecl>().ToArray();
        var chara = EraCharaConfig.FromConfigDecl(decls[0]);
        Assert.Equal("aria", chara.Key);
        Assert.Equal(1001, chara.Id);
        Assert.Equal("艾莉娅", chara.Name);
        Assert.Equal("小艾", chara.CallName);
        Assert.Equal("gentle", chara.KojoStyle);
        Assert.Equal(true, chara.Talents["barista_ace"]);
        Assert.Equal(true, chara.Talents["night_owl"]);
        Assert.Equal(2, chara.Talents["bravery"]);
        Assert.Equal("light", chara.Talents["element"]);
        Assert.Equal(4, chara.Skills["barista"]);
        Assert.Equal(55, chara.Relations["leo"]);
        Assert.Equal("counter", chara.Schedule["morning"]);

        var loc = EraLocationConfig.FromConfigDecl(decls[1]);
        Assert.Equal("counter", loc.Key);
        Assert.Equal("主吧台", loc.Name);
        Assert.Equal(["terrace", "lobby"], loc.Connections);
        Assert.Equal(["indoor", "public"], loc.Tags);
    }
}

[EraConfig(
    "recipe",
    RegistryName = "Recipes",
    Aliases = ["配方"],
    Description = "声明咖啡馆饮品配方配置块。")]
[EraConfigCompositeVerb(
    "set_temp_range",
    "min_temp",
    "max_temp",
    Description = "设置最佳饮用温度区间",
    Snippet = "set_temp_range(${1:60}, ${2:85})")]
public sealed partial class RecipeTestConfig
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

    [EraConfigField(Description = "设置原料用量表")]
    [EraConfigMapVerb(
        "set_ingredient",
        KeyParam = "item",
        ValueParam = "amount",
        Description = "设置单种原料用量",
        Snippet = "set_ingredient(\"${1:milk}\", ${2:1})")]
    public Dictionary<string, int> Ingredients { get; set; } = new(StringComparer.Ordinal);

    [EraConfigField(Description = "最佳饮用最低温度")]
    public int MinTemp { get; set; }

    [EraConfigField(Description = "最佳饮用最高温度")]
    public int MaxTemp { get; set; }
}
