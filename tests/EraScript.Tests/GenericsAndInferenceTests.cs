using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using Lua;
using Xunit;

namespace EraScript.Tests;

/// <summary>
/// 验证 EraScript 的渐进式类型系统：
/// 1. 动态语言优势：类型完全非强制，变量、无标注函数返回值、调用点多态、对象字面量、record/class 默认值均自动推导；
/// 2. 泛型一等公民：泛型函数/record/class/interface/方法/约束与 Map&lt;K, V&gt;，支持显式与全自动类型实参推导，编译期零开销擦除；
/// 3. 静态语言提示：Inlay Type Hints 元数据、对象属性拼写告警 ERA214、类型不匹配 ERA204、泛型数量 ERA215 与约束校验 ERA216。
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

            // 无标注多态函数：按不同调用点自动推导精准返回结构！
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
        Assert.True(compiled.Success);
        Assert.Empty(compiled.Diagnostics);
        Assert.NotNull(compiled.TypeInfo);

        // 验证静态类型推导提示（Inlay Hints & TopLevelSymbols）全部精准推导！
        var syms = compiled.TypeInfo!.TopLevelSymbols;
        Assert.Equal(EraType.Int, syms["total_stat"]);
        Assert.Equal(EraType.Int, syms["after_bump"]);
        Assert.IsType<RecordType>(syms["r"]);
        var wCharaShape = Assert.IsType<ObjectShapeType>(syms["w_chara"]);
        Assert.Equal("Chara", Assert.IsType<HostObjectType>(wCharaShape.Fields["item"]).Name);
        var wNumShape = Assert.IsType<ObjectShapeType>(syms["w_num"]);
        Assert.Equal(EraType.Int, wNumShape.Fields["item"]);

        // 确认 Inlay Type Hints 包含变量、属性、方法返回等提示
        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "total_stat" && h.InferredType == EraType.Int);
        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "Counter.bump" && h.InferredType == EraType.Int);
        Assert.Contains(compiled.TypeInfo.TypeHints, h => h.Name == "Counter.total" && h.InferredType == EraType.Int);

        // 验证运行结果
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

        // 1. 即使 wrap(x) 未写任何类型，调用 wrap(dmg) 后拼错角色表情也能在编译期抓出 ERA206！
        var badChara = compiler.Compile("""
            function wrap(x) {
                return { actor: x }
            }
            const w = wrap(dmg)
            w.actor.nonexistent_expression("hi")
            """, "typo_inferred.ers");
        Assert.False(badChara.Success);
        Assert.Contains(badChara.Diagnostics, d => d.Code == "ERA206" && d.Severity == DiagnosticSeverity.Error);

        // 2. 对象字面量读取未声明属性 -> 非阻塞静态提示 Warning ERA214（仍可成功编译，保留动态灵活性！）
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
    public async Task Generics_FunctionsRecordsClassesMethodsAndMap_SupportAutoInferenceAndZeroOverheadErasure()
    {
        using var rt = new EraRuntime().UseCoreStd();
        rt.SetCharacter("dmg", new LuaTable { ["name"] = "黑魔导女孩", ["favor"] = 250 });

        string code = """
            // 1. 泛型记录（支持省略 <A, B> 自动推导，也支持显式 Pair<string, int>）
            record Pair<A, B>(first: A, second: B)
            record Box<T>(value: T)

            // 2. 泛型函数（支持自动推导 T，且与比较运算符 a < b && c > d 零歧义共存）
            function first_or_null<T>(items: T[]): T? {
                if (items.length == 0) return null
                return items[0]
            }

            // 3. 泛型高阶函数 + 函数类型参数：回调参数 c 无需手写类型，反向合一推导 R！
            function map_box<T, R>(box: Box<T>, fn: (x: T) => R): Box<R> {
                return Box(fn(box.value))
            }

            // 4. 泛型类 + 泛型实例方法 + 可选动态省略 <T>
            class Stack<T>() {
                private items: T[] = []

                public push(item: T) {
                    this.items.push(item)
                }

                public peek(): T? {
                    if (this.items.length == 0) return null
                    return this.items[^1]
                }

                public get size => this.items.length
            }

            class Holder<T>(public value: T) {
                public transform<R>(fn: (v: T) => R): Holder<R> {
                    return new Holder(fn(this.value))
                }
            }

            // 隐式推导 + 显式调用混用
            const p1 = Pair("ATK", 2500)
            const p2 = Pair<string, int>("DEF", 2000) with { second: 2100 }
            const head_num = first_or_null([10, 20, 30])
            const head_str = first_or_null<string>(["alpha", "beta"])
            const cmp_ok = (1 < 2 && 5 > 3)

            // 省略 <Chara, int> 与 c: Chara：由 Box(dmg) 自动推导出 T = Chara、c: Chara、R = int！
            const favor_box = map_box(Box(dmg), c => c.favor + 50)

            // 泛型类显式实例化 + 动态无参实例化
            const int_stack = new Stack<int>()
            int_stack.push(100)
            int_stack.push(200)
            const top_val = int_stack.peek() ?? 0

            const dyn_stack = new Stack()
            dyn_stack.push("anything")
            dyn_stack.push(999)

            // 泛型类构造函数自动推导 Holder<int> + 泛型方法自动推导 Holder<string>
            const held = new Holder(7).transform(n => `lv_${n * 2}`)

            // 内建泛型 Map<K, V>（整数键不发生 Lua +1 偏移！）
            let id_names: Map<int, string> = {}
            id_names[0] = "Zero"
            id_names[1] = "One"

            let scores: Map<string, int> = { kaiba: 3000 }
            scores["yugi"] = 2500

            return {
                p1_first: p1.first,
                p1_second: p1.second,
                p2_second: p2.second,
                head_num: head_num ?? -1,
                head_str: head_str ?? "",
                cmp_ok: cmp_ok,
                favor_val: favor_box.value,
                top_val: top_val,
                dyn_size: dyn_stack.size,
                held_val: held.value,
                id0: id_names[0],
                yugi_score: scores["yugi"]
            }
            """;

        var (compiled, res) = await rt.ExecuteAsync(code, "generics_full.ers");
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics));
        Assert.Empty(compiled.Diagnostics);
        Assert.NotNull(compiled.TypeInfo);

        // 验证所有泛型实例化类型与推导结果
        var syms = compiled.TypeInfo!.TopLevelSymbols;
        Assert.Equal("Pair<string, int>", syms["p1"].ToString());
        Assert.Equal("Pair<string, int>", syms["p2"].ToString());
        Assert.Equal("int?", syms["head_num"].ToString());
        Assert.Equal("string?", syms["head_str"].ToString());
        Assert.Equal("Box<int>", syms["favor_box"].ToString());
        Assert.Equal("Stack<int>", syms["int_stack"].ToString());
        Assert.Equal("Holder<string>", syms["held"].ToString());
        Assert.Equal("Map<int, string>", syms["id_names"].ToString());
        Assert.Equal("Map<string, int>", syms["scores"].ToString());

        // 验证编译产物零泛型运行时残留（纯擦除）
        Assert.DoesNotContain("<int>", compiled.LuaCode);
        Assert.DoesNotContain("<T>", compiled.LuaCode);

        // 验证运行结果
        var tbl = res[0].Read<LuaTable>();
        Assert.Equal("ATK", tbl["p1_first"].Read<string>());
        Assert.Equal(2500, tbl["p1_second"].Read<double>());
        Assert.Equal(2100, tbl["p2_second"].Read<double>());
        Assert.Equal(10, tbl["head_num"].Read<double>());
        Assert.Equal("alpha", tbl["head_str"].Read<string>());
        Assert.True(tbl["cmp_ok"].Read<bool>());
        Assert.Equal(300, tbl["favor_val"].Read<double>());
        Assert.Equal(200, tbl["top_val"].Read<double>());
        Assert.Equal(2, tbl["dyn_size"].Read<double>());
        Assert.Equal("lv_14", tbl["held_val"].Read<string>());
        Assert.Equal("Zero", tbl["id0"].Read<string>());
        Assert.Equal(2500, tbl["yugi_score"].Read<double>());
    }

    [Fact]
    public async Task GenericConstraints_And_ErrorDiagnostics_ERA204_ERA215_ERA216()
    {
        using var rt = new EraRuntime().UseCoreStd();

        // 1. 泛型接口 + 泛型约束 <T: INamed>：通过约束成员静态检查并成功执行
        string okCode = """
            interface INamed {
                get_name(): string
            }

            interface IRepository<T> {
                get_first(): T?
            }

            class Card(public title: string) : INamed {
                public get_name(): string {
                    return this.title
                }
            }

            class CardRepo(private card: Card) : IRepository<Card> {
                public get_first(): Card? {
                    return this.card
                }
            }

            function announce<T: INamed>(entity: T): string {
                return `召唤：${entity.get_name()}`
            }

            const repo = new CardRepo(new Card("青眼白龙"))
            const first = repo.get_first()
            if (first is null) return ""
            return announce(first)
            """;

        var (okCompiled, okRes) = await rt.ExecuteAsync(okCode, "generic_constraints_ok.ers");
        Assert.True(okCompiled.Success, string.Join("\n", okCompiled.Diagnostics));
        Assert.Equal("召唤：青眼白龙", okRes[0].Read<string>());

        // 2. 违反泛型约束 -> ERA216
        var badConstraint = rt.Compiler.Compile("""
            interface INamed {
                get_name(): string
            }
            function announce<T: INamed>(entity: T): string {
                return entity.get_name()
            }
            const x = announce(123)
            """, "bad_constraint.ers");
        Assert.False(badConstraint.Success);
        Assert.Contains(badConstraint.Diagnostics, d => d.Code == "ERA216");

        // 3. 泛型实参数量不匹配 -> ERA215
        var badArity = rt.Compiler.Compile("""
            record Pair<A, B>(first: A, second: B)
            const p = Pair<int>("a", 1)
            """, "bad_arity.ers");
        Assert.False(badArity.Success);
        Assert.Contains(badArity.Diagnostics, d => d.Code == "ERA215");

        // 4. 泛型容器与 Map<K, V> 类型实参不匹配 -> ERA204
        var badTypeArgUsage = rt.Compiler.Compile("""
            class Stack<T>() {
                private items: T[] = []
                public push(item: T) {
                    this.items.push(item)
                }
            }
            const s = new Stack<int>()
            s.push("not_an_int")

            let scores: Map<string, int> = {}
            scores["kaiba"] = "not_an_int"
            scores[999] = 100
            """, "bad_generic_usage.ers");
        Assert.False(badTypeArgUsage.Success);
        Assert.True(badTypeArgUsage.Diagnostics.Count(d => d.Code == "ERA204") >= 3);
    }

    [Fact]
    public async Task GenericsAndDynamicInference_RunIdenticallyAcrossAllLuaBackends()
    {
        string script = """
            record Pair<A, B>(first: A, second: B)

            function swap<A, B>(p: Pair<A, B>): Pair<B, A> {
                return Pair(p.second, p.first)
            }

            function double_val(x) {
                return x + x
            }

            const swapped = swap(Pair("DMG", 2000))
            return {
                num: double_val(swapped.first),
                label: swapped.second
            }
            """;

        Func<IEraLuaBackend>[] factories =
        [
            () => new LuaCSharpBackend(),
            () => new NLuaBackend(),
            () => new MoonSharpBackend(),
        ];

        foreach (var factory in factories)
        {
            using var engine = new EraEngine(factory());
            var (compiled, res) = await engine.ExecuteAsync(script, "cross_vm_generics.ers");
            Assert.True(compiled.Success);
            var map = engine.Backend.ReadDictionary(res[0]!);
            Assert.Equal(4000.0, map["num"]);
            Assert.Equal("DMG", map["label"]);
        }
    }
}
