using EraScript.Ast;
using EraScript.Config;
using EraScript.Semantics;

namespace EraScript.Workspace.HotReload;

/// <summary>判断一次配置修改是否只改变当前文件发射的值，不改变项目符号、继承结果或跨文件检查。</summary>
internal sealed class ConfigValueEdits(EraConfigDesugarCatalog descriptors, IEnumerable<string> baseFiles)
{
    private readonly HashSet<string> _bases = new(baseFiles, StringComparer.OrdinalIgnoreCase);

    public bool CanReuseIndex(EraScriptFile before, EraScriptFile after)
    {
        if (_bases.Contains(before.FilePath) || before.Declarations.Count != after.Declarations.Count)
            return false;

        for (int i = 0; i < before.Declarations.Count; i++)
        {
            if (before.Declarations[i] is not ConfigDecl original ||
                after.Declarations[i] is not ConfigDecl edited ||
                !SameSchema(original, edited)) return false;
        }
        return true;
    }

    private bool SameSchema(ConfigDecl before, ConfigDecl after)
    {
        if (before.Kind != after.Kind || before.Key != after.Key ||
            before.Methods.Count != 0 || after.Methods.Count != 0 ||
            before.Entries.Count != after.Entries.Count) return false;

        // 这些声明还会根据字段值构造表情白名单、素质定义或标志类型。
        string kind = before.Kind.ToLowerInvariant();
        if (kind is "chara" or "talent" or "flag") return false;
        if (descriptors.TryGetDescriptor(kind, out var descriptor) &&
            descriptor.Fields.Values.Any(field => field.KeyReference != null || field.ValueReference != null))
            return false;

        for (int i = 0; i < before.Entries.Count; i++)
        {
            var old = before.Entries[i];
            var current = after.Entries[i];
            if (old.Key != current.Key || old.Key == "extends") return false;
            if (old.Key == "id" && (!HostTypeCatalog.TryReadConstInt(old.Value, out int id) ||
                !HostTypeCatalog.TryReadConstInt(current.Value, out int next) || id != next)) return false;

            if (!IsLiteral(old.Value) || !IsLiteral(current.Value) ||
                HostTypeCatalog.InferStaticConfigExprType(old.Value) != HostTypeCatalog.InferStaticConfigExprType(current.Value))
                return false;
        }
        return true;
    }

    private static bool IsLiteral(EraExpr value) => value is IntLiteralExpr or FloatLiteralExpr
        or BoolLiteralExpr or StringLiteralExpr or NullLiteralExpr;
}
