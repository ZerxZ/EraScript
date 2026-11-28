using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.LuaInterop;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

public sealed class LuaInteropAndLuaRcTests
{
    [Fact]
    public void LuaAnnotationLoader_ParsesEmmyLuaAndLuaLsMeta_And_ValidatesInTypeChecker()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        catalog.LoadLuaSource("""
            ---@meta
            ---@alias TraitKey "starlight" | "veteran"
            ---@alias ExprKey "calm" | "wink"

            ---@class CardInfo
            ---@field code integer
            ---@field name string
            ---@field atk integer
            ---@field owner? string
            local CardInfo = {}

            ---@class CardDb
            CardDb = {}

            ---@param code integer
            ---@return CardInfo?
            function CardDb.find(code) end

            ---@generic T
            ---@param items T[]
            ---@return T?
            function first_item(items) end
            """, "meta/cards.meta.lua");

        Assert.Contains("starlight", catalog.TraitKeys);
        Assert.Contains("wink", catalog.DefaultExpressions);

        var compiler = new EraCompiler(catalog);

        string validErs = """
            const card = CardDb.find(38033121)
            if (card is null) return 0
            const atk = card.atk + 500
            const title = card.name
            const top = first_item([card])
            return atk
            """;

        var ok = compiler.Compile(validErs, "deck_check.ers");
        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));
        Assert.Equal(EraType.Int, ok.TypeInfo!.TopLevelSymbols["atk"]);
        Assert.Equal(EraType.String, ok.TypeInfo!.TopLevelSymbols["title"]);

        // 拼错 CardInfo 字段（atkk）与参数类型不匹配（传 string 给 integer）直接静态拦截
        string badErs = """
            const card = CardDb.find("not_an_int")
            if (card is not null) {
                const x = card.atkk
            }
            """;

        var bad = compiler.Compile(badErs, "deck_bad.ers");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA204");
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA206");
    }

    [Fact]
    public void LuaAnnotationLoader_InfersPlainUnannotatedLuaFiles_Automatically()
    {
        var catalog = HostTypeCatalog.CreateStandalone();
        catalog.LoadLuaSource("""
            -- 纯普通 Lua 模块（零任何 ---@ 注解），EraScript 自动推导成员与函数返回类型！
            local M = {}
            M.VERSION = "2.5"
            M.MAX_LEVEL = 99
            M.RATE = 1.25
            M.DEBUG = false

            function M.greet(name)
                return "Hello, " .. name
            end

            function M.is_ready(v)
                return v >= 10
            end

            function M.add(a, b)
                return a + b
            end

            return M
            """, "libs/game_helper.lua");

        var compiler = new EraCompiler(catalog);
        var ok = compiler.Compile("""
            const ver = game_helper.VERSION
            const lv = game_helper.MAX_LEVEL
            const msg = game_helper.greet("Alice")
            const ready = game_helper.is_ready(20)
            const sum = game_helper.add(3, 4)
            """, "use_plain_lua.ers");

        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));
        Assert.Equal(EraType.String, ok.TypeInfo!.TopLevelSymbols["ver"]);
        Assert.Equal(EraType.Int, ok.TypeInfo!.TopLevelSymbols["lv"]);
        Assert.Equal(EraType.String, ok.TypeInfo!.TopLevelSymbols["msg"]);
        Assert.Equal(EraType.Bool, ok.TypeInfo!.TopLevelSymbols["ready"]);
        Assert.Equal(EraType.Float, ok.TypeInfo!.TopLevelSymbols["sum"]);

        // 拼错无注解 Lua 模块的成员名也会立即静态报错 ERA206！
        var bad = compiler.Compile("const x = game_helper.VERSOIN", "typo_lua.ers");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA206");
    }

    [Fact]
    public void LuaStdLibCatalog_InfersBuiltins_And_RespectsDisableOverrides()
    {
        var catalog = HostTypeCatalog.CreateStandalone()
            .UseLuaStdLib(LuaTarget.Lua54, new Dictionary<string, string>
            {
                ["os"] = "disable",
                ["string"] = "enable",
                ["math"] = "enable",
                ["utf8"] = "enable",
            });

        var compiler = new EraCompiler(catalog);
        var ok = compiler.Compile("""
            const s = string.sub("EraScript", 1, 3)
            const n = math.floor(3.9)
            const u = utf8.len("现代语言")
            const pi = math.pi
            """, "stdlib_check.ers");

        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));
        Assert.Equal(EraType.String, ok.TypeInfo!.TopLevelSymbols["s"]);
        Assert.Equal(EraType.Int, ok.TypeInfo!.TopLevelSymbols["n"]);
        Assert.Equal(EraType.Int.MakeNullable(), ok.TypeInfo!.TopLevelSymbols["u"]);
        Assert.Equal(EraType.Float, ok.TypeInfo!.TopLevelSymbols["pi"]);

        // 传入错误类型给 string.sub(123, 1) 报 ERA204，且 os 被禁用不在全局表中
        Assert.False(catalog.Globals.ContainsKey("os"));
        var bad = compiler.Compile("const s = string.sub(123, 1)", "stdlib_bad.ers");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Code == "ERA204");
    }

    [Fact]
    public async Task EraWorkspace_ReadsLuaRcJson_InfersLuaLibraries_And_EmitsMetaLuaAndAnnotatedLua()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"erascript_luarc_{Guid.NewGuid():N}");
        string libDir = Path.Combine(tempRoot, "lua_libs");
        string srcDir = Path.Combine(tempRoot, "scripts");
        string outDir = Path.Combine(tempRoot, "dist");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(srcDir);

        try
        {
            // 1) 在 lua_libs/ 放入一个 EmmyLua/LuaLS 注解库
            await File.WriteAllTextAsync(Path.Combine(libDir, "audio_api.lua"), """
                ---@meta
                ---@class AudioApi
                AudioApi = {}

                ---@param track string
                ---@param volume? number
                ---@return boolean
                function AudioApi.play(track, volume) end
                """);

            // 2) 写一份标准 LuaLS/EmmyLua .luarc.json（含注释与尾逗号、混合扁平/嵌套风格）
            await File.WriteAllTextAsync(Path.Combine(tempRoot, ".luarc.json"), """
                {
                  // 目标为 Lua 5.4
                  "runtime.version": "Lua 5.4",
                  "runtime.builtin": {
                    "string": "enable",
                    "math": "enable",
                    "os": "disable",
                  },
                  "workspace.library": [
                    "lua_libs"
                  ],
                  "diagnostics.globals": [
                    "ENGINE_TAG"
                  ],
                }
                """);

            // 3) 写一份 .ers 脚本，同时消费 lua_libs 中的 AudioApi、Lua 内置 string 库与泛型/记录
            await File.WriteAllTextAsync(Path.Combine(srcDir, "score.ers"), """
                export enum Rank { B, A, S }
                export record ScoreCard<T>(owner: string, value: T)

                export function format_score(name: string, raw: float): string {
                    const floored = math.floor(raw)
                    const ok = AudioApi.play("fanfare", 0.8)
                    return string.upper(name)
                }
                """);

            var ws = EraWorkspace.Create("luarc_proj", new EraWorkspaceOptions
            {
                BaseDirectory = tempRoot,
                OutputDirectory = outDir,
                EmitLuaFiles = true,
                EmitLuaAnnotations = true,
                EmitMetaLuaFile = true,
                EmitLuaRcJson = true,
            });
            ws.UseLuaRc(".luarc.json");
            ws.AddScriptDirectory("scripts");

            Assert.Equal(LuaTarget.Lua54, ws.Options.TargetLua);

            var report = await ws.BuildAsync();
            Assert.True(report.Success, string.Join("; ", report.Diagnostics));

            // 验证编译出的 .lua 产物内联了 EmmyLua / LuaLS 注解且用了 Lua 5.4 <const>
            string emittedLua = report.Units[0].CompileResult.LuaCode;
            Assert.Contains("---@enum Rank", emittedLua);
            Assert.Contains("---@class ScoreCard<T>", emittedLua);
            Assert.Contains("---@param name string", emittedLua);
            Assert.Contains("---@param raw number", emittedLua);
            Assert.Contains("---@return string", emittedLua);
            Assert.Contains("local floored <const>", emittedLua);

            // 验证自动导出了标准 ---@meta Lua 文件与 .luarc.json（零 .d.ers！）
            Assert.NotNull(report.EmittedMetaLuaPath);
            Assert.True(File.Exists(report.EmittedMetaLuaPath));
            string metaLua = await File.ReadAllTextAsync(report.EmittedMetaLuaPath!);
            Assert.Contains("---@meta luarc_proj", metaLua);
            Assert.Contains("---@class AudioApi", metaLua);
            Assert.Contains("function AudioApi.play(track, volume) end", metaLua);

            Assert.NotNull(report.EmittedLuaRcPath);
            Assert.True(File.Exists(report.EmittedLuaRcPath));
            string emittedRc = await File.ReadAllTextAsync(report.EmittedLuaRcPath!);
            Assert.Contains("\"Lua 5.4\"", emittedRc);
            Assert.Contains("\"meta\"", emittedRc);

            // 验证导出的 meta.lua 可以被重新无损回灌进一个全新的 standalone HostTypeCatalog！
            var roundTripCatalog = HostTypeCatalog.CreateStandalone().LoadLuaFile(report.EmittedMetaLuaPath!);
            Assert.True(roundTripCatalog.Globals.ContainsKey("AudioApi"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task AnnotatedLuaOutput_ExecutesCleanlyAcrossAllThreeVms()
    {
        string source = """
            interface IValued {
                get_val(): int
            }

            record Box<T>(value: T)

            class Counter(public count = 10) : IValued {
                public get_val(): int {
                    return this.count
                }
            }

            function add_box<T: IValued>(b: Box<T>, extra: int): int {
                return b.value.get_val() + extra
            }

            return add_box(Box(new Counter(30)), 12)
            """;

        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        var compiled54 = compiler.Compile(source, "annotated.ers", emitOptions: EraEmitOptions.ForTarget(LuaTarget.Lua54, emitLuaAnnotations: true));
        Assert.True(compiled54.Success, string.Join("; ", compiled54.Diagnostics));
        Assert.Contains("---@class IValued", compiled54.LuaCode);
        Assert.Contains("---@class Box<T>", compiled54.LuaCode);
        Assert.Contains("---@class Counter : IValued", compiled54.LuaCode);
        Assert.Contains("---@generic T : IValued", compiled54.LuaCode);
        Assert.Contains("---@return integer", compiled54.LuaCode);

        // 带内联 EmmyLua/LuaLS 注解的产物在 3 大 Lua 后端均 100% 正常运行
        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(LuaTarget.Lua52),
            () => new NLuaBackend(LuaTarget.Lua54),
            () => new MoonSharpBackend(LuaTarget.Lua51),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = EraEngine.CreateStandalone(makeBackend());
            var c = engine.Compiler.Compile(source, "annotated.ers", emitOptions: EraEmitOptions.ForTarget(engine.TargetLua, emitLuaAnnotations: true));
            Assert.True(c.Success, string.Join("; ", c.Diagnostics));
            // 确保引导后直接执行带注解 Lua 代码
            await engine.ExecuteAsync("const _init = 1", "init.ers");
            var res = await engine.Backend.ExecuteLuaAsync(c.LuaCode, "annotated.ers");
            Assert.Equal(42.0, Convert.ToDouble(res[0]));
        }
    }
}
