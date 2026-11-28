using EraScript.CodeGen;
using EraScript.Semantics;

namespace EraScript.LuaInterop;

/// <summary>
/// Lua 标准内置库类型签名目录：
/// 当 <c>.ers</c> 作为独立带类型 Lua 超集面向外部 Lua 运行时（如 Love2D / LuaJIT / OpenResty / Luau / 自定义宿主）
/// 或通过 <c>.luarc.json</c> 的 <c>runtime.builtin</c> 启用标准库时，自动提供完整静态类型推导与检查。
/// </summary>
public static class LuaStdLibCatalog
{
    public static void Install(
        HostTypeCatalog catalog,
        LuaTarget target = LuaTarget.Lua54,
        IReadOnlyDictionary<string, string>? builtinOverrides = null)
    {
        bool IsEnabled(string libName, bool defaultEnabled)
        {
            if (builtinOverrides is not null && builtinOverrides.TryGetValue(libName, out var mode))
            {
                return !mode.Equals("disable", StringComparison.OrdinalIgnoreCase);
            }

            return defaultEnabled;
        }

        if (IsEnabled("basic", true))
        {
            catalog
                .RegisterGlobal("print", Fn([("...", EraType.Any, true)], EraType.Void))
                .RegisterGlobal("type", Fn([("v", EraType.Any, false)], EraType.String))
                .RegisterGlobal("tostring", Fn([("v", EraType.Any, false)], EraType.String))
                .RegisterGlobal("tonumber", Fn([("e", EraType.Any, false), ("base", EraType.Int, true)], EraType.Float.MakeNullable()))
                .RegisterGlobal("pairs", Fn([("t", EraType.Any, false)], EraType.Any))
                .RegisterGlobal("ipairs", Fn([("t", EraType.Any, false)], EraType.Any))
                .RegisterGlobal("next", Fn([("t", EraType.Any, false), ("index", EraType.Any, true)], EraType.Any))
                .RegisterGlobal("select", Fn([("index", EraType.Any, false), ("...", EraType.Any, true)], EraType.Any))
                .RegisterGlobal("assert", Fn([("v", EraType.Any, false), ("message", EraType.String, true)], EraType.Any))
                .RegisterGlobal("error", Fn([("message", EraType.Any, false), ("level", EraType.Int, true)], EraType.Void))
                .RegisterGlobal("pcall", Fn([("f", EraType.Any, false), ("...", EraType.Any, true)], EraType.Bool))
                .RegisterGlobal("xpcall", Fn([("f", EraType.Any, false), ("msgh", EraType.Any, false), ("...", EraType.Any, true)], EraType.Bool))
                .RegisterGlobal("rawget", Fn([("t", EraType.Any, false), ("index", EraType.Any, false)], EraType.Any))
                .RegisterGlobal("rawset", Fn([("t", EraType.Any, false), ("index", EraType.Any, false), ("value", EraType.Any, false)], EraType.Any))
                .RegisterGlobal("rawequal", Fn([("v1", EraType.Any, false), ("v2", EraType.Any, false)], EraType.Bool))
                .RegisterGlobal("rawlen", Fn([("v", EraType.Any, false)], EraType.Int))
                .RegisterGlobal("setmetatable", Fn([("t", EraType.Any, false), ("mt", EraType.Any, true)], EraType.Any))
                .RegisterGlobal("getmetatable", Fn([("obj", EraType.Any, false)], EraType.Any))
                .RegisterGlobal("require", Fn([("modname", EraType.String, false)], EraType.Any))
                .RegisterGlobal("_VERSION", EraType.String);
        }

        if (IsEnabled("string", true))
        {
            RegisterLib(catalog, "string", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["len"] = Fn([("s", EraType.String, false)], EraType.Int),
                ["sub"] = Fn([("s", EraType.String, false), ("i", EraType.Int, false), ("j", EraType.Int, true)], EraType.String),
                ["upper"] = Fn([("s", EraType.String, false)], EraType.String),
                ["lower"] = Fn([("s", EraType.String, false)], EraType.String),
                ["reverse"] = Fn([("s", EraType.String, false)], EraType.String),
                ["rep"] = Fn([("s", EraType.String, false), ("n", EraType.Int, false), ("sep", EraType.String, true)], EraType.String),
                ["format"] = Fn([("fmt", EraType.String, false), ("...", EraType.Any, true)], EraType.String),
                ["find"] = Fn([("s", EraType.String, false), ("pattern", EraType.String, false), ("init", EraType.Int, true), ("plain", EraType.Bool, true)], EraType.Int.MakeNullable()),
                ["match"] = Fn([("s", EraType.String, false), ("pattern", EraType.String, false), ("init", EraType.Int, true)], EraType.String.MakeNullable()),
                ["gmatch"] = Fn([("s", EraType.String, false), ("pattern", EraType.String, false)], EraType.Any),
                ["gsub"] = Fn([("s", EraType.String, false), ("pattern", EraType.String, false), ("repl", EraType.Any, false), ("n", EraType.Int, true)], EraType.String),
                ["byte"] = Fn([("s", EraType.String, false), ("i", EraType.Int, true), ("j", EraType.Int, true)], EraType.Int),
                ["char"] = Fn([("...", EraType.Int, true)], EraType.String),
            });
        }

        if (IsEnabled("table", true))
        {
            var members = new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["insert"] = Fn([("list", EraType.Any, false), ("pos", EraType.Any, false), ("value", EraType.Any, true)], EraType.Void),
                ["remove"] = Fn([("list", EraType.Any, false), ("pos", EraType.Int, true)], EraType.Any),
                ["concat"] = Fn([("list", EraType.Any, false), ("sep", EraType.String, true), ("i", EraType.Int, true), ("j", EraType.Int, true)], EraType.String),
                ["sort"] = Fn([("list", EraType.Any, false), ("comp", EraType.Any, true)], EraType.Void),
                ["pack"] = Fn([("...", EraType.Any, true)], EraType.Any),
                ["unpack"] = Fn([("list", EraType.Any, false), ("i", EraType.Int, true), ("j", EraType.Int, true)], EraType.Any),
            };
            if (target is LuaTarget.Lua53 or LuaTarget.Lua54 or LuaTarget.Luau)
            {
                members["move"] = Fn([("a1", EraType.Any, false), ("f", EraType.Int, false), ("e", EraType.Int, false), ("t", EraType.Int, false), ("a2", EraType.Any, true)], EraType.Any);
            }

            RegisterLib(catalog, "table", members);
        }

        if (IsEnabled("math", true))
        {
            var members = new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["pi"] = EraType.Float,
                ["huge"] = EraType.Float,
                ["abs"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["floor"] = Fn([("x", EraType.Float, false)], EraType.Int),
                ["ceil"] = Fn([("x", EraType.Float, false)], EraType.Int),
                ["sqrt"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["sin"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["cos"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["tan"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["min"] = Fn([("x", EraType.Float, false), ("...", EraType.Float, true)], EraType.Float),
                ["max"] = Fn([("x", EraType.Float, false), ("...", EraType.Float, true)], EraType.Float),
                ["random"] = Fn([("m", EraType.Int, true), ("n", EraType.Int, true)], EraType.Float),
                ["randomseed"] = Fn([("x", EraType.Int, true)], EraType.Void),
                ["exp"] = Fn([("x", EraType.Float, false)], EraType.Float),
                ["log"] = Fn([("x", EraType.Float, false), ("base", EraType.Float, true)], EraType.Float),
                ["fmod"] = Fn([("x", EraType.Float, false), ("y", EraType.Float, false)], EraType.Float),
            };
            if (target is LuaTarget.Lua53 or LuaTarget.Lua54)
            {
                members["maxinteger"] = EraType.Int;
                members["mininteger"] = EraType.Int;
                members["tointeger"] = Fn([("x", EraType.Any, false)], EraType.Int.MakeNullable());
                members["type"] = Fn([("x", EraType.Any, false)], EraType.String.MakeNullable());
            }

            if (target == LuaTarget.Luau)
            {
                members["clamp"] = Fn([("x", EraType.Float, false), ("min", EraType.Float, false), ("max", EraType.Float, false)], EraType.Float);
                members["round"] = Fn([("x", EraType.Float, false)], EraType.Int);
                members["sign"] = Fn([("x", EraType.Float, false)], EraType.Int);
            }

            RegisterLib(catalog, "math", members);
        }

        if (IsEnabled("utf8", target is LuaTarget.Lua53 or LuaTarget.Lua54 or LuaTarget.Luau))
        {
            RegisterLib(catalog, "utf8", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["char"] = Fn([("...", EraType.Int, true)], EraType.String),
                ["codes"] = Fn([("s", EraType.String, false)], EraType.Any),
                ["codepoint"] = Fn([("s", EraType.String, false), ("i", EraType.Int, true), ("j", EraType.Int, true)], EraType.Int),
                ["len"] = Fn([("s", EraType.String, false), ("i", EraType.Int, true), ("j", EraType.Int, true)], EraType.Int.MakeNullable()),
                ["offset"] = Fn([("s", EraType.String, false), ("n", EraType.Int, false), ("i", EraType.Int, true)], EraType.Int.MakeNullable()),
            });
        }

        if (IsEnabled("coroutine", true))
        {
            RegisterLib(catalog, "coroutine", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["create"] = Fn([("f", EraType.Any, false)], EraType.Any),
                ["resume"] = Fn([("co", EraType.Any, false), ("...", EraType.Any, true)], EraType.Bool),
                ["yield"] = Fn([("...", EraType.Any, true)], EraType.Any),
                ["status"] = Fn([("co", EraType.Any, false)], EraType.String),
                ["wrap"] = Fn([("f", EraType.Any, false)], EraType.Any),
                ["running"] = Fn([], EraType.Any),
            });
        }

        if (IsEnabled("bit32", target is LuaTarget.Lua52 or LuaTarget.Luau))
        {
            RegisterLib(catalog, "bit32", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["band"] = Fn([("...", EraType.Int, true)], EraType.Int),
                ["bor"] = Fn([("...", EraType.Int, true)], EraType.Int),
                ["bxor"] = Fn([("...", EraType.Int, true)], EraType.Int),
                ["bnot"] = Fn([("x", EraType.Int, false)], EraType.Int),
                ["lshift"] = Fn([("x", EraType.Int, false), ("disp", EraType.Int, false)], EraType.Int),
                ["rshift"] = Fn([("x", EraType.Int, false), ("disp", EraType.Int, false)], EraType.Int),
            });
        }

        if (IsEnabled("os", false))
        {
            RegisterLib(catalog, "os", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["clock"] = Fn([], EraType.Float),
                ["time"] = Fn([("table", EraType.Any, true)], EraType.Int),
                ["difftime"] = Fn([("t2", EraType.Int, false), ("t1", EraType.Int, false)], EraType.Float),
                ["date"] = Fn([("format", EraType.String, true), ("time", EraType.Int, true)], EraType.String),
                ["getenv"] = Fn([("varname", EraType.String, false)], EraType.String.MakeNullable()),
            });
        }

        if (IsEnabled("io", false))
        {
            RegisterLib(catalog, "io", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["open"] = Fn([("filename", EraType.String, false), ("mode", EraType.String, true)], EraType.Any),
                ["close"] = Fn([("file", EraType.Any, true)], EraType.Bool),
                ["write"] = Fn([("...", EraType.Any, true)], EraType.Any),
                ["read"] = Fn([("...", EraType.Any, true)], EraType.String.MakeNullable()),
            });
        }

        if (IsEnabled("package", false))
        {
            RegisterLib(catalog, "package", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["path"] = EraType.String,
                ["cpath"] = EraType.String,
                ["loaded"] = EraType.Any,
            });
        }

        if (IsEnabled("debug", false))
        {
            RegisterLib(catalog, "debug", new Dictionary<string, EraType>(StringComparer.Ordinal)
            {
                ["traceback"] = Fn([("message", EraType.String, true), ("level", EraType.Int, true)], EraType.String),
                ["getinfo"] = Fn([("f", EraType.Any, false), ("what", EraType.String, true)], EraType.Any),
            });
        }
    }

    private static FunctionType Fn((string Name, EraType Type, bool Optional)[] parameters, EraType ret) =>
        new(parameters, ret);

    private static void RegisterLib(HostTypeCatalog catalog, string name, Dictionary<string, EraType> members)
    {
        var objType = new HostObjectType($"lua_{name}", members);
        catalog.RegisterGlobal(name, objType);
    }
}
