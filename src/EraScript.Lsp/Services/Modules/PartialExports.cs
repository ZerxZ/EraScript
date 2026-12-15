using EraScript.Ast;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Modules;

internal static class PartialExports
{
    /// <summary>
    /// 为标记了内置 <c>@AutoSummary</c> / 常见 <c>@AutoSnapshot</c> 的 <c>partial class</c>
    /// 补充静态生成的方法签名，避免跨文件调用 <c>tracker.describe()</c> 时缺少补全或误报。
    /// </summary>
    public static EraModuleExports Augment(EraScriptFile ast, EraModuleExports exports)
    {
        Dictionary<string, EraType>? updatedTypes = null;

        foreach (var cls in ast.Declarations.OfType<ClassDecl>())
        {
            if (!cls.IsPartial || !exports.NamedTypes.TryGetValue(cls.Name, out var existing) || existing is not ClassType ct)
            {
                continue;
            }

            bool hasAutoSummary = cls.Attributes.Any(a => a.Name == "AutoSummary");
            bool hasAutoSnapshot = cls.Attributes.Any(a => a.Name == "AutoSnapshot");
            if (!hasAutoSummary && !hasAutoSnapshot) continue;

            var members = new Dictionary<string, ClassMemberInfo>(ct.Members, StringComparer.Ordinal);
            if (hasAutoSummary)
            {
                members.TryAdd("describe", new ClassMemberInfo("describe", new FunctionType([], EraType.String), true, false, true, false, false));
            }

            if (hasAutoSnapshot)
            {
                members.TryAdd("to_snapshot", new ClassMemberInfo("to_snapshot", new FunctionType([], EraType.Any), true, false, true, false, false));
                members.TryAdd("snapshot_fields", new ClassMemberInfo("snapshot_fields", new FunctionType([], new ArrayType(EraType.String)), true, false, true, false, false));
            }

            updatedTypes ??= new Dictionary<string, EraType>(exports.NamedTypes, StringComparer.Ordinal);
            updatedTypes[cls.Name] = ct with { Members = members };
        }

        return updatedTypes is null
            ? exports
            : new EraModuleExports(exports.VirtualPath, exports.Values, updatedTypes, exports.ClassDecls, exports.FunctionDecls);
    }
}
