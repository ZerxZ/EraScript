using EraScript.CodeGen;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.NuLua;
using Xunit;

namespace EraScript.Tests;

public sealed class NuLuaBackendTests
{
    [Fact]
    public async Task NuLua_Lua54AndLuau_ExecuteEraScriptAsyncHostCallsAndSandboxIsolation()
    {
        const string script = """
            enum Rank { C, B, A, S }

            record Summary(label: string, total: int)

            function calc(xs: int[]): Summary {
                let sum = 0
                for (xs) {
                    if (it < 0) continue
                    sum += it * 2
                }
                const bonus = fetch_bonus(sum)
                const rank = bonus >= 25 ? "S" : "A"
                return Summary(rank, bonus)
            }

            const s = calc([3, -1, 7])
            return s.label + ":" + s.total
            """;

        Func<IEraLuaBackend>[] factories =
        [
            () => NuLuaBackend.CreateLua54(),
            () => NuLuaBackend.CreateLuau(),
        ];

        foreach (var makeBackend in factories)
        {
            using var backend = makeBackend();
            Assert.True(backend.SupportsAsyncHostCalls);
            Assert.True(backend.IsSandboxed);

            // 验证零内置库沙箱：os / io / debug / string / table / math 均不可用
            Assert.Null(backend.GetGlobal("os"));
            Assert.Null(backend.GetGlobal("io"));
            Assert.Null(backend.GetGlobal("debug"));
            Assert.Null(backend.GetGlobal("string"));
            Assert.Null(backend.GetGlobal("table"));
            Assert.Null(backend.GetGlobal("math"));

            using var engine = new EraEngine(backend).UseCoreStd();
            engine.RegisterFunction("fetch_bonus", async (args, ct) =>
            {
                await Task.Delay(5, ct);
                double baseVal = Convert.ToDouble(args[0]);
                return baseVal + 10.0;
            });

            var (compiled, results) = await engine.ExecuteAsync(script, "nulua_demo.ers");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

            if (backend.TargetLua == LuaTarget.Lua54)
            {
                Assert.Contains("<const>", compiled.LuaCode);
            }
            else if (backend.TargetLua == LuaTarget.Luau)
            {
                Assert.Contains("continue", compiled.LuaCode);
                Assert.Contains("+=", compiled.LuaCode);
                Assert.Contains("if (", compiled.LuaCode);
            }

            // (3 + 7) * 2 = 20; async bonus = 20 + 10 = 30 -> "S:30"
            Assert.Equal("S:30", results[0]?.ToString());
        }
    }

    [Fact]
    public async Task NuLua_Lua54AndLuau_RunAtDirectiveErkKojo()
    {
        const string kojo = """
            @TALK(PRIORITY: 250, ONCE: true)
            @KOJO evening_greeting
                夜风吹过咖啡馆的露台。
                aria(smile): 辛苦了，{player}！
                @IF aria.favor >= 50
                    (happy): 今天特别为你准备了特调！
                    @DO aria.favor += 5
                @RETURN true
            """;

        Func<IEraLuaBackend>[] factories =
        [
            () => NuLuaBackend.CreateLua54(),
            () => NuLuaBackend.CreateLuau(),
        ];

        foreach (var makeBackend in factories)
        {
            using var engine = new EraEngine(makeBackend()).UseCoreStd();
            var aria = engine.Backend.CreateTable();
            engine.Backend.SetTableField(aria, "favor", 60.0);
            engine.SetCharacter("aria", aria);

            var narrations = new List<string>();
            engine.RegisterFunction("nar", (args, _) =>
            {
                narrations.Add(args[0]?.ToString() ?? "");
                return ValueTask.FromResult<object?>(null);
            });

            var (compiled, _) = await engine.LoadKojoAsync(kojo, "kojo/aria/evening.erk");
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

            int fired = await engine.InvokeHooksAsync("Talk", [], stopOnHandled: true);
            Assert.Equal(1, fired);
            Assert.Single(narrations);
            Assert.Equal(2, engine.SayHistory.Count);
            Assert.Equal("smile", engine.SayHistory[0].Expression);
            Assert.Equal("happy", engine.SayHistory[1].Expression);
            Assert.Equal(65.0, Convert.ToDouble(engine.Backend.ReadDictionary(aria)["favor"]));
        }
    }
}
