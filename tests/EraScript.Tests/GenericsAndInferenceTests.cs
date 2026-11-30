using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Runtime.NuLua;
using EraScript.Semantics;
using Lua;
using Xunit;

namespace EraScript.Tests;

/// <summary>
/// 验证 EraScript 面向沉浸式游戏脚本开发的渐进式类型体系与可读性护栏：
/// 1. 动态书写体验 + 静态推导提示：变量、无标注函数返回值、调用点多态、对象字面量、record/class 默认值全自动推导，产出 Inlay Type Hints 与 ERA214 拼写提示；
/// 2. 直观容器与契约：仅保留 T[]、T?、内建 Map&lt;K, V&gt;、enum、record、class、interface；
/// 3. 禁止自定义泛型与类型体操（ERA223）：明确拒绝 &lt;T&gt; 泛型声明/实参与 setmetatable/getmetatable/rawget/rawset/typeof/keyof 等晦涩操作。
/// </summary>
public sealed class GenericsAndInferenceTests
{
    [Fact]
    public async Task DynamicStyle_NoMandatoryTypes_AutoInfersFunctionsRecordsClassesAndObjectShapes()
    {
        using var rt = new EraRuntime().UseCoreStd();
        rt.SetCharacter("dmg", new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 120 });

        string code = """
            // 全程不写任何类型标注：享受动态语言的流畅书写 + 获得静态类型推导与提示！
            record Reward(dp = 100, rank = "A")

            class Counter(public count = 0) {
                private logs = ["init"]

                public get total => this.logs.length

                public bump(delta = 1) {
                    this.count += delta
                    this.logs.push("bump")
                    return this.count
                }
            }

            // 无标注多态函数：无需任何 <T> 泛型语法，按调用点自动推导精准返回结构！
            function wrap(x) {
                return { item: x, tag: "wrapped" }
            }

            const w_chara = wrap(dmg)
            const w_num = wrap(42)
            w_chara.item.smile("不写类型也能拿到完整的 Chara 静态提示！")

            // 对象字面量自动推导结构形状 + 支持动态追加属性并自动扩展形状（零告警！）
            let bag = { hp: 100 }
            bag.mp = 50
            const total_stat = bag.hp + bag.mp

            const r = Reward()
            const c = new Counter()
            const after_bump = c.bump(9)

            return {
                chara_favor: w_chara.item.favor,
                num_plus: w_num.item + 8,
                total_stat: total_stat,
                reward_dp: r.dp,
                reward_rank: r.rank,
                after_bump: after_bump,
                total_logs: c.total
            }
            """;

        var (compiled, res) = await rt.ExecuteAsync(code, "dynamic_infer.ers");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        Assert.Empty(compiled.Diagnostics);
        Assert.NotNull(compiled.TypeInfo);

        var syms = compiled.TypeInfo!.TopLevelSymbols;
        Assert.Equal(EraType.Int, syms["total_stat"]);
        Assert.Equal(EraType.Int, syms["after_bump"]);
        Assert.IsType<RecordType>(syms["r"]);
        var wCharaShape = Assert.IsType<ObjectShapeType>(syms["w_chara"]);
        Assert.Equal("Chara", Assert.IsType<HostObjectType>(wCharaShape.Fields["item"]).Name);
        var wNumShape = Assert.IsType<ObjectShapeType>(syms["w_num"]);
        Assert.Equal(EraType.Int, wNumShape.Fields["item"]);

        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "total_stat" && h.InferredType == EraType.Int);
        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "Counter.bump" && h.InferredType == EraType.Int);
        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "Counter.total" && h.InferredType == EraType.Int);

        var tbl = res[0].Read<LuaTable>();
        Assert.Equal(120, tbl["chara_favor"].Read<double>());
        Assert.Equal(50, tbl["num_plus"].Read<double>());
        Assert.Equal(150, tbl["total_stat"].Read<double>());
        Assert.Equal(100, tbl["reward_dp"].Read<double>());
        Assert.Equal("A", tbl["reward_rank"].Read<string>());
        Assert.Equal(9, tbl["after_bump"].Read<double>());
        Assert.Equal(2, tbl["total_logs"].Read<double>());
    }

    [Fact]
    public void StaticHints_CatchTyposOnInferredTypes_And_WarnOnUnknownObjectLiteralFieldERA214()
    {
        var compiler = new EraCompiler();
        compiler.Catalog.RegisterGlobal("dmg", compiler.Catalog.NamedTypes["Chara"]);

        var badChara = compiler.Compile("""
            function wrap(x) {
                return { actor: x }
            }
            const w = wrap(dmg)
            w.actor.nonexistent_expression("hi")
            """, "typo_inferred.ers");
        Assert.False(badChara.Success);
        Assert.Contains(badChara.Diagnostics, d => d.Code == "ERA206" && d.Severity == DiagnosticSeverity.Error);

        var warnObj = compiler.Compile("""
            const bag = { hp: 100, mp: 50 }
            const typo = bag.hpp
            """, "obj_hint.ers");
        Assert.True(warnObj.Success);
        Assert.Contains(warnObj.Diagnostics, d =>
            d.Code == "ERA214" &&
            d.Severity == DiagnosticSeverity.Warning &&
            d.Message.Contains("hpp") &&
            d.Message.Contains("hp"));
    }

    [Fact]
    public async Task BuiltInMapAndConcreteInterfacePolymorphism_WorkAcrossAllBackends()
    {
        string code = """
            interface INamed {
                label(): string
            }

            class Npc(public name: string) : INamed {
                public label(): string {
                    return `[NPC] ${this.name}`
                }
            }

            function announce(actor: INamed): string {
                return actor.label()
            }

            let id_names: Map<int, string> = {}
            id_names[0] = "Zero"
            id_names[1] = "One"

            let scores: Map<string, int> = { kaiba: 3000 }
            scores["yugi"] = 2500

            const tag = announce(new Npc("Aria"))
            return `${tag}:${id_names[0]}:${scores["yugi"]}`
            """;

        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(),
            () => new NLuaBackend(),
            () => new MoonSharpBackend(),
            () => NuLuaBackend.CreateLua54(),
            () => NuLuaBackend.CreateLuau(),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var (compiled, res) = await engine.ExecuteAsync(code, "readable_concrete.ers");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
            Assert.Equal("[NPC] Aria:Zero:2500", res[0]?.ToString());
        }
    }

    [Fact]
    public void ReadabilityGuard_ForbidsCustomGenericsAndMetaTypeGymnasticsWithERA223()
    {
        var compiler = new EraCompiler();

        string[] forbiddenSnippets =
        [
            // 自定义泛型函数 / record / class / 方法 / interface
            "function first<T>(items: T[]): T? { return null }",
            "record Pair<A, B>(first: A, second: B)",
            "class Stack<T>() { private items: T[] = [] }",
            "class Holder(public v: int) { public map<R>(x: R): R { return x } }",
            "interface IRepo<T> { get(id: int): T? }",
            "interface ICalc { run<T>(x: T): T }",

            // 调用点泛型实参与泛型构造/引用（仅内建 Map<K, V> 允许）
            "function id(x: int): int { return x }\nconst a = id<int>(1)",
            "class Box(public v: int) {}\nconst b = new Box<int>(1)",
            "function f(x: Box<int>): int { return 1 }",

            // 底层元表与类型反射操作
            "let t = {}\nsetmetatable(t, {})",
            "let t = {}\nlet m = getmetatable(t)",
            "let t = { a: 1 }\nlet v = rawget(t, \"a\")",
            "let t = {}\nrawset(t, \"a\", 1)",
            "let eq = rawequal(1, 1)",
            "let n = rawlen([1, 2])",
            "let ty = typeof(123)",
            "let ks = keyof({ a: 1 })",
        ];

        foreach (string snippet in forbiddenSnippets)
        {
            var res = compiler.Compile(snippet, "forbidden_type_ops.ers");
            Assert.False(res.Success, $"预期被 ERA223 拦截：{snippet}");
            Assert.Contains(res.Diagnostics, d => d.Code == "ERA223" && d.Severity == DiagnosticSeverity.Error);
        }

        // 内建 Map<K, V> 传错实参数量依然精准报 ERA215
        var badMap = compiler.Compile("let m: Map<string> = {}", "bad_map.ers");
        Assert.False(badMap.Success);
        Assert.Contains(badMap.Diagnostics, d => d.Code == "ERA215");
    }
}
