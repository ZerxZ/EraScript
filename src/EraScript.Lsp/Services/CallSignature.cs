using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;

namespace EraScript.Lsp.Services;

/// <summary>领域查询保留解析时选中的说明。这里仅负责转换为编辑器协议。</summary>
internal sealed record CallSignature(
    string Name,
    FunctionType Type,
    string? Documentation,
    IReadOnlyList<string>? ParameterDocs = null)
{
    internal LspSignatureHelp ToHelp(int argument, string? argumentName = null)
    {
        if (argumentName is not null)
        {
            for (int i = 0; i < Type.Parameters.Count; i++)
            {
                if (!Type.Parameters[i].Name.Equals(argumentName, StringComparison.OrdinalIgnoreCase)) continue;
                argument = i;
                break;
            }
        }

        var parameters = Type.Parameters.Select((p, index) =>
        {
            string rest = Type.IsVariadic && index == Type.Parameters.Count - 1 ? "..." : "";
            string optional = p.Optional ? "?" : "";
            string? help = ParameterDocs is not null && index < ParameterDocs.Count ? ParameterDocs[index] : null;
            return new LspParameterInformation($"{rest}{p.Name}{optional}: {p.Type}", MakeDoc(help));
        }).ToArray();
        string label = $"{Name}({string.Join(", ", parameters.Select(p => p.Label))}): {Type.ReturnType}";
        var signature = new LspSignatureInformation(label, MakeDoc(Documentation), parameters);
        return new LspSignatureHelp([signature], 0, Math.Clamp(argument, 0, Math.Max(0, parameters.Length - 1)));
    }
}
