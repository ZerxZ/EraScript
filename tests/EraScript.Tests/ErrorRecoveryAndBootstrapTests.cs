using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Runtime.MoonSharp;
using EraScript.Runtime.NLua;
using EraScript.Semantics;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class ErrorRecoveryAndBootstrapTests
{
    [Fact]
    public void ErrorRecovery_TopLevelDeclarations_ReportsAllSyntaxErrorsAndPreservesValidDecls()
    {
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        const string source = """
            let bad1 = +
            function good_one(x: int): int {
                return x + 1
            }
            const bad2 = *
            function good_two(y: int): int {
                return y * 2
            }
            let bad3 = /
            """;

        var result = compiler.Compile(source, "multi_top.ers");

        Assert.False(result.Success);
        Assert.Equal("", result.LuaCode);

        var syntaxErrors = result.Diagnostics.Where(d => d.Code == "ERA100").ToList();
        Assert.True(syntaxErrors.Count >= 3, $"期望至少 3 个顶层 ERA100，实际 {syntaxErrors.Count}: {string.Join("; ", syntaxErrors)}");

        Assert.NotNull(result.Ast);
        var validFunctions = result.Ast!.Declarations.OfType<FunctionDecl>().Select(f => f.Name).ToArray();
        Assert.Contains("good_one", validFunctions);
        Assert.Contains("good_two", validFunctions);
    }

    [Fact]
    public void ErrorRecovery_InsideFunctionBody_RecoversMultipleStatementErrorsAndValidStatements()
    {
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        const string source = """
            function broken_body(x: int): int {
                let a = +
                let valid_one = x + 10
                const c = *
                return valid_one
            }
            """;

        var result = compiler.Compile(source, "body_recovery.ers");

        Assert.False(result.Success);
        var syntaxErrors = result.Diagnostics.Where(d => d.Code == "ERA100").ToList();
        Assert.True(syntaxErrors.Count >= 2, $"期望函数体内至少恢复出 2 个 ERA100，实际 {syntaxErrors.Count}: {string.Join("; ", syntaxErrors)}");

        Assert.NotNull(result.Ast);
        var fn = Assert.Single(result.Ast!.Declarations.OfType<FunctionDecl>());
        Assert.Equal("broken_body", fn.Name);
        Assert.Contains(fn.Body.Statements, s => s is VarDeclStmt { Name: "valid_one" });
        Assert.Contains(fn.Body.Statements, s => s is ReturnStmt);
    }

    [Fact]
    public void ErrorRecovery_CombinedSyntaxAndSemanticErrors_InSingleCompilePass()
    {
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        const string source = """
            function broken_fn() {
                let x = +
            }

            function wrong_return(): int {
                return "not_an_int"
            }
            """;

        var result = compiler.Compile(source, "syntax_and_semantic.ers");

        Assert.False(result.Success);
        Assert.Equal("", result.LuaCode);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA204" && d.Severity == DiagnosticSeverity.Error);

        // 诊断按行号升序排列
        for (int i = 1; i < result.Diagnostics.Count; i++)
        {
            Assert.True(result.Diagnostics[i - 1].Span.Line <= result.Diagnostics[i].Span.Line);
        }
    }

    [Fact]
    public void ErrorRecovery_ErcConfigBlocks_RecoversValidBlocksAfterBrokenBlock()
    {
        var compiler = new EraCompiler();
        const string source = """
            chara broken_one {
                name: ==
            }

            chara aria {
                name: "艾莉娅",
                favor: 50
            }

            item broken_two {
                price: *
            }
            """;

        var result = compiler.Compile(source, "data/chara/mixed.erc");

        Assert.False(result.Success);
        var syntaxErrors = result.Diagnostics.Where(d => d.Code == "ERA100").ToList();
        Assert.True(syntaxErrors.Count >= 2, $"期望 .erc 恢复出至少 2 个 ERA100，实际 {syntaxErrors.Count}: {string.Join("; ", syntaxErrors)}");
        Assert.NotNull(result.Ast);
        Assert.Contains(result.Ast!.Declarations.OfType<ConfigDecl>(), c => c.Kind == "chara" && c.Key == "aria");
    }

    [Fact]
    public void ErrorRecovery_UnclosedFunctionBrace_ReportsMissingBraceWithoutHanging()
    {
        var compiler = new EraCompiler(HostTypeCatalog.CreateStandalone());
        const string source = """
            function unclosed(x: int): int {
                let bad = +
                let ok = x + 1
                return ok
            """;

        var result = compiler.Compile(source, "unclosed.ers");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100" && d.Message.Contains("闭合花括号"));
        Assert.True(result.Diagnostics.Count(d => d.Code == "ERA100") >= 2);
    }

    [Fact]
    public void ErrorRecovery_ErkKojo_ReportsParseAndSemanticErrorsTogether()
    {
        var catalog = HostTypeCatalog.CreateDefault();
        catalog.RegisterGlobal("aria", catalog.NamedTypes["Chara"]);
        var compiler = new EraCompiler(catalog);
        const string source = """
            chara forbidden_in_erk {
                name: "非法块"
            }

            @TALK(PRIORITY: 100)
            @KOJO demo
                @DO let bad = +
                aria(not_a_real_expr): 这句应触发语义表情校验
            """;

        var result = compiler.Compile(source, "kojo/aria/broken.erk");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA218");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA100");
        Assert.Contains(result.Diagnostics, d => d.Code == "ERA206");
    }

    [Fact]
    public void BootstrapSingleSource_PureLuaChunkMatchesManifestExact1To1()
    {
        var definedGlobals = Regex
            .Matches(EraRuntimeBootstrap.PureLuaIntrinsicsChunk, @"(?m)^function\s+(__era_[a-zA-Z0-9_]+)\s*\(")
            .Select(m => m.Groups[1].Value)
            .ToArray();

        Assert.Equal(
            EraRuntimeBootstrap.PureLuaIntrinsicNames.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            definedGlobals.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        // 确保 AllIntrinsicNames 无重复且等于 PureLua + HostBridge
        Assert.Equal(
            EraRuntimeBootstrap.AllIntrinsicNames.Count,
            EraRuntimeBootstrap.AllIntrinsicNames.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            EraRuntimeBootstrap.PureLuaIntrinsicNames.Count + EraRuntimeBootstrap.HostBridgeIntrinsicNames.Count,
            EraRuntimeBootstrap.AllIntrinsicNames.Count);
    }

    [Fact]
    public async Task BootstrapSingleSource_AllIntrinsicsPresentAcrossEraRuntimeAndAllThreeBackends()
    {
        // 1. EraRuntime (LuaCSharp)
        using (var rt = EraRuntime.CreateStandalone())
        {
            foreach (string name in EraRuntimeBootstrap.AllIntrinsicNames)
            {
                Assert.NotEqual(Lua.LuaValueType.Nil, rt.GetGlobal(name).Type);
            }

            // 验证安全边界：编译期 ERA223 禁止 getmetatable，且底层 Lua VM 同样保护 string 元表（防止元表逃逸）
            var blocked = rt.Compiler.Compile("return getmetatable(\"hello\")", "mt_guard.ers");
            Assert.False(blocked.Success);
            Assert.Contains(blocked.Diagnostics, d => d.Code == "ERA223");

            var rawMtRes = await rt.State.DoStringAsync("return getmetatable(\"hello\")");
            Assert.Equal(Lua.LuaValueType.Nil, rawMtRes[0].Type);
        }

        // 2. EraEngine + 三大可插拔 VM 后端（LuaCSharp / NLua 5.4 / MoonSharp）
        IEraLuaBackend[] backends =
        [
            new LuaCSharpBackend(LuaTarget.Lua52),
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(LuaTarget.Lua52),
        ];

        foreach (var backend in backends)
        {
            using var engine = EraEngine.CreateStandalone(backend);
            var (compiled, _) = await engine.ExecuteAsync("const ok = 1; return ok", "boot_check.ers");
            Assert.True(compiled.Success, backend.BackendName);

            foreach (string name in EraRuntimeBootstrap.AllIntrinsicNames)
            {
                Assert.True(
                    engine.Backend.GetGlobal(name) is not null,
                    $"后端 {backend.BackendName} 缺少单源内建原语 '{name}'。");
            }
        }
    }

    [Fact]
    public async Task BootstrapSingleSource_EraRuntimeAsyncCallbacksWorkThroughUnifiedPureLuaIntrinsics()
    {
        using var rt = EraRuntime.CreateStandalone();
        rt.RegisterFunction("async_double", async (ctx, ct) =>
        {
            double v = ctx.GetArgument<double>(0);
            await Task.Delay(1, ct);
            return ctx.Return(v * 2);
        });
        rt.RegisterFunction("async_is_big", async (ctx, ct) =>
        {
            double v = ctx.GetArgument<double>(0);
            await Task.Yield();
            return ctx.Return(v >= 6);
        });

        var (compiled, results) = await rt.ExecuteAsync("""
            const nums = [1, 2, 3, 4]
            const doubled = nums.map(x => async_double(x))
            const big = doubled.filter(x => async_is_big(x))
            return { len: big.length, first: big[0], last: big[^1] }
            """, "async_intrinsics.ers");

        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));
        var tbl = results[0].Read<Lua.LuaTable>();
        Assert.Equal(2, tbl["len"].Read<double>());
        Assert.Equal(6, tbl["first"].Read<double>());
        Assert.Equal(8, tbl["last"].Read<double>());
    }

    [Fact]
    public async Task BootstrapSingleSource_CrossVmIdenticalSemanticsForEdgeCaseIntrinsics()
    {
        const string script = """
            const arr = [10, 20, 30, 40]
            const sliced = arr[1..3]
            const last = arr[^1]
            const negTake = arr |> take(-5)
            const coalFalse = false ?? true
            const coalNull = null ?? 99
            const strIn = "cd" in "abcdef"
            const spreadArr = [...sliced, 99]
            const baseObj = { a: 1, b: 2 }
            const nextObj = baseObj with { b: 20 }
            const sorted = [{ k: 2, v: "first" }, { k: 1, v: "min" }, { k: 2, v: "second" }]
                |> sort_by(x => x.k)
            return {
                slicedLen: sliced.length,
                last: last,
                negTakeLen: negTake.length,
                coalFalse: coalFalse,
                coalNull: coalNull,
                strIn: strIn,
                spreadLen: spreadArr.length,
                baseB: baseObj.b,
                nextB: nextObj.b,
                s1: sorted[1].v,
                s2: sorted[2].v
            }
            """;

        // EraRuntime
        using (var rt = EraRuntime.CreateStandalone())
        {
            var (c, r) = await rt.ExecuteAsync(script, "edge_rt.ers");
            Assert.True(c.Success, string.Join("; ", c.Diagnostics));
            var t = r[0].Read<Lua.LuaTable>();
            Assert.Equal(2, t["slicedLen"].Read<double>());
            Assert.Equal(40, t["last"].Read<double>());
            Assert.Equal(0, t["negTakeLen"].Read<double>());
            Assert.False(t["coalFalse"].Read<bool>());
            Assert.Equal(99, t["coalNull"].Read<double>());
            Assert.True(t["strIn"].Read<bool>());
            Assert.Equal(3, t["spreadLen"].Read<double>());
            Assert.Equal(2, t["baseB"].Read<double>());
            Assert.Equal(20, t["nextB"].Read<double>());
            Assert.Equal("first", t["s1"].Read<string>());
            Assert.Equal("second", t["s2"].Read<string>());
        }

        // EraEngine across all 3 backends
        IEraLuaBackend[] backends =
        [
            new LuaCSharpBackend(LuaTarget.Lua52),
            new NLuaBackend(LuaTarget.Lua54),
            new MoonSharpBackend(LuaTarget.Lua52),
        ];

        foreach (var backend in backends)
        {
            using var engine = EraEngine.CreateStandalone(backend);
            var (c, r) = await engine.ExecuteAsync(script, "edge_vm.ers");
            Assert.True(c.Success, $"{backend.BackendName}: {string.Join("; ", c.Diagnostics)}");
            var d = engine.Backend.ReadDictionary(r[0]!);
            Assert.Equal(2.0, Convert.ToDouble(d["slicedLen"]));
            Assert.Equal(40.0, Convert.ToDouble(d["last"]));
            Assert.Equal(0.0, Convert.ToDouble(d["negTakeLen"]));
            Assert.Equal(false, d["coalFalse"]);
            Assert.Equal(99.0, Convert.ToDouble(d["coalNull"]));
            Assert.Equal(true, d["strIn"]);
            Assert.Equal(3.0, Convert.ToDouble(d["spreadLen"]));
            Assert.Equal(2.0, Convert.ToDouble(d["baseB"]));
            Assert.Equal(20.0, Convert.ToDouble(d["nextB"]));
            Assert.Equal("first", d["s1"]);
            Assert.Equal("second", d["s2"]);
        }
    }
}
