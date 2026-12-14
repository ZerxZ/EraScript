using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using static EraScript.Generators.MethodAnalyzer;

namespace EraScript.Generators;

internal static class BindingEmitter
{
    internal static string BuildFunctionTypeExpr(MethodModel method)
    {
        var parameters = method.Parameters.Where(p => !p.IsCancellationToken).ToArray();
        var ps = parameters.Select(p => $"({SymbolDisplay.FormatLiteral(p.Name, true)}, {p.EraTypeExpr}, {(p.HasDefault ? "true" : "false")})");
        string variadic = parameters.LastOrDefault() is { IsParams: true } last
            ? $", VariadicElementType: {last.EraTypeExpr}" : "";
        return $"new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] {{ {string.Join(", ", ps)} }}, {method.EraReturnTypeExpr}{variadic})";
    }

    private static string ReadElement(ParamModel parameter, string index, bool lua)
    {
        string read = lua ? BuildLuaArgReadExpr(parameter.UnderlyingType, index)
            : BuildBackendValueReadExpr(parameter.UnderlyingType, index);
        if (!parameter.IsNullable) return read;
        string missing = lua ? $"ctx.GetArgument({index}).Type == global::Lua.LuaValueType.Nil" : $"{index} is null";
        return $"{missing} ? default({parameter.ParamsElementType}) : {read}";
    }

    internal static void EmitBackendCallbackRegistration(
        StringBuilder sb,
        string targetTableExpr,
        MethodModel m,
        bool isGlobal,
        bool isHostInstance)
    {
        string asyncKw = m.IsAsync ? "async " : "";
        string ctParam = m.IsAsync || m.Parameters.Any(p => p.IsCancellationToken) ? "ct" : "_";
        string lambdaHead = $"{asyncKw}(global::System.Object?[] args, global::System.Threading.CancellationToken {ctParam}) =>";

        if (isGlobal)
        {
            sb.AppendLine($"        backend.RegisterFunction({SymbolDisplay.FormatLiteral(m.ScriptName, true)}, {lambdaHead}");
        }
        else
        {
            sb.AppendLine($"        backend.SetTableField({targetTableExpr}, {SymbolDisplay.FormatLiteral(m.ScriptName, true)}, (global::System.Func<global::System.Object?[], global::System.Threading.CancellationToken, global::System.Threading.Tasks.ValueTask<global::System.Object?>>)({lambdaHead}");
        }

        sb.AppendLine("        {");

        var callArgs = new List<string>();
        int argIdx = 0;
        foreach (var p in m.Parameters)
        {
            if (p.IsCancellationToken)
            {
                callArgs.Add("ct");
                continue;
            }

            string argVar = $"_a{argIdx}";
            if (p.IsParams)
            {
                sb.AppendLine($"            int _varCount{argIdx} = args.Length > {argIdx} ? args.Length - {argIdx} : 0;");
                sb.AppendLine($"            var {argVar} = new {p.ParamsElementType}[_varCount{argIdx}];");
                sb.AppendLine($"            for (int _vi = 0; _vi < _varCount{argIdx}; _vi++)");
                sb.AppendLine("            {");
                sb.AppendLine($"                {argVar}[_vi] = {ReadElement(p, $"args[{argIdx} + _vi]", lua: false)};");
                sb.AppendLine("            }");
                callArgs.Add(argVar);
                argIdx++;
                continue;
            }

            string readExpr = BuildBackendArgReadExpr(p, $"args[{argIdx}]");
            if (p.HasDefault)
            {
                sb.AppendLine($"            {p.CsType} {argVar} = args.Length > {argIdx} && args[{argIdx}] is not null ? {readExpr} : {p.DefaultLiteral};");
            }
            else
            {
                sb.AppendLine($"            {p.CsType} {argVar} = {readExpr};");
            }

            callArgs.Add(argVar);
            argIdx++;
        }

        string receiver = isHostInstance ? "this." : "";
        string invoke = $"{receiver}{m.CsName}({string.Join(", ", callArgs)})";

        if (m.IsAsync)
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            await {invoke};");
                sb.AppendLine("            return null;");
            }
            else
            {
                sb.AppendLine($"            return await {invoke};");
            }
        }
        else
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            {invoke};");
                sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
            }
            else
            {
                sb.AppendLine($"            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>({invoke});");
            }
        }

        sb.AppendLine(isGlobal ? "        });" : "        }));");
    }

    internal static string BuildBackendArgReadExpr(ParamModel p, string rawExpr) =>
        BuildBackendValueReadExpr(p.UnderlyingType, rawExpr);

    internal static string BuildBackendValueReadExpr(string underlyingType, string rawExpr)
    {
        return underlyingType switch
        {
            "int" => $"global::System.Convert.ToInt32({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "uint" => $"global::System.Convert.ToUInt32({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "ushort" => $"global::System.Convert.ToUInt16({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "long" => $"global::System.Convert.ToInt64({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "float" => $"global::System.Convert.ToSingle({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "double" => $"global::System.Convert.ToDouble({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "bool" => $"global::System.Convert.ToBoolean({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "string" => $"global::System.Convert.ToString({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture) ?? \"\"",
            _ => $"({underlyingType}){rawExpr}!",
        };
    }

    internal static void EmitLuaFunctionAssignment(StringBuilder sb, string targetTable, MethodModel m, bool isHostInstance)
    {
        string asyncKw = m.IsAsync ? "async " : "";
        string ctParam = m.IsAsync || m.Parameters.Any(p => p.IsCancellationToken) ? "ct" : "_";
        sb.AppendLine($"        {targetTable}[{SymbolDisplay.FormatLiteral(m.ScriptName, true)}] = new global::Lua.LuaFunction({asyncKw}(ctx, {ctParam}) =>");
        sb.AppendLine("        {");

        var callArgs = new List<string>();
        int luaArgIdx = 0;

        foreach (var p in m.Parameters)
        {
            if (p.IsCancellationToken)
            {
                callArgs.Add("ct");
                continue;
            }

            string argVar = $"_a{luaArgIdx}";
            if (p.IsParams)
            {
                sb.AppendLine($"            int _varCount{luaArgIdx} = ctx.ArgumentCount > {luaArgIdx} ? ctx.ArgumentCount - {luaArgIdx} : 0;");
                sb.AppendLine($"            var {argVar} = new {p.ParamsElementType}[_varCount{luaArgIdx}];");
                sb.AppendLine($"            for (int _vi = 0; _vi < _varCount{luaArgIdx}; _vi++)");
                sb.AppendLine("            {");
                sb.AppendLine($"                {argVar}[_vi] = {ReadElement(p, $"{luaArgIdx} + _vi", lua: true)};");
                sb.AppendLine("            }");
                callArgs.Add(argVar);
                luaArgIdx++;
                continue;
            }

            string readExpr = BuildLuaArgReadExpr(p.UnderlyingType, luaArgIdx.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (p.HasDefault)
            {
                sb.AppendLine($"            {p.CsType} {argVar} = ctx.HasArgument({luaArgIdx}) && ctx.GetArgument({luaArgIdx}).Type != global::Lua.LuaValueType.Nil ? {readExpr} : {p.DefaultLiteral};");
            }
            else
            {
                sb.AppendLine($"            {p.CsType} {argVar} = {readExpr};");
            }

            callArgs.Add(argVar);
            luaArgIdx++;
        }

        string receiver = isHostInstance ? "this." : "";
        string invoke = $"{receiver}{m.CsName}({string.Join(", ", callArgs)})";

        string returnValue = m.NullableReturn
            ? "_res is { } _present ? (global::Lua.LuaValue)_present : global::Lua.LuaValue.Nil"
            : "_res";
        if (m.IsAsync)
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            await {invoke};");
                sb.AppendLine("            return ctx.Return();");
            }
            else
            {
                sb.AppendLine($"            var _res = await {invoke};");
                sb.AppendLine($"            return ctx.Return({returnValue});");
            }
        }
        else
        {
            if (m.ReturnsVoid)
            {
                sb.AppendLine($"            {invoke};");
                sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
            }
            else
            {
                sb.AppendLine($"            var _res = {invoke};");
                sb.AppendLine($"            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return({returnValue}));");
            }
        }

        sb.AppendLine("        });");
    }

    internal static string BuildLuaArgReadExpr(string underlyingType, string indexExpr)
    {
        return underlyingType switch
        {
            "global::Lua.LuaValue" => $"ctx.GetArgument({indexExpr})",
            "global::Lua.LuaTable" => $"ctx.GetArgument<global::Lua.LuaTable>({indexExpr})",
            "global::Lua.LuaFunction" => $"ctx.GetArgument<global::Lua.LuaFunction>({indexExpr})",
            "uint" or "ushort" => $"checked(({underlyingType})ctx.GetArgument<double>({indexExpr}))",
            "int" => $"(int)ctx.GetArgument<double>({indexExpr})",
            "long" => $"(long)ctx.GetArgument<double>({indexExpr})",
            "float" => $"(float)ctx.GetArgument<double>({indexExpr})",
            "double" => $"ctx.GetArgument<double>({indexExpr})",
            "bool" => $"ctx.GetArgument<bool>({indexExpr})",
            "string" => $"ctx.GetArgument<string>({indexExpr})",
            _ => $"ctx.GetArgument<{underlyingType}>({indexExpr})",
        };
    }
}
