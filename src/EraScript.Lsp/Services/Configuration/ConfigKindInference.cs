using EraScript.Ast;
using EraScript.Config;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>独立编辑器打开纯内容目录时，只从当前文件的顶层调用识别缺少宿主声明的配置块。</summary>
internal static class ConfigKindInference
{
    internal static HashSet<string>? Find(IReadOnlyList<EraDecl> declarations, HostTypeCatalog catalog)
    {
        HashSet<string>? kinds = null;
        var rules = catalog.ConfigDesugarCatalog;
        for (int i = 0; i + 1 < declarations.Count; i++)
        {
            if (ErcXmakeDesugarer.DirectCall(declarations[i]) is not
                {
                    Callee: IdentExpr { Name: var name },
                    Arguments: [{ Name: null, Value: StringLiteralExpr or IdentExpr }]
                } header) continue;

            if (rules.IsConfigKind(name) || catalog.Globals.ContainsKey(name) ||
                name is "mod" or "defaults" or "includes" or "no_auto_defaults" or "extends" or "inherit" ||
                name.EndsWith("_end", StringComparison.Ordinal) || EraConfigVerbs.FieldOperation(name) is not null ||
                rules.TryGetVerbDescriptor(null, name, out _)) continue;

            // 只有下一条语句是另起一行且进一步缩进的字段动词，才把前面的调用当作块头。
            if (ErcXmakeDesugarer.DirectCall(declarations[i + 1]) is { Callee: IdentExpr verb } field &&
                field.Span.Line > header.Span.Line && field.Span.Column > header.Span.Column &&
                EraConfigVerbs.FieldOperation(verb.Name) is not null)
                (kinds ??= new(StringComparer.Ordinal)).Add(name);
        }
        return kinds;
    }
}
