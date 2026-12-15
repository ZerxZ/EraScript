using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Configuration;

/// <summary>默认值块有自己的结束符，字段目录则由可选的目标类型决定。</summary>
internal readonly record struct ConfigScope(string? Kind, bool IsDefaults)
{
    internal static ConfigScope At(AnalyzedDocument doc, int line)
    {
        // 当前文件可能还没有可用的 AST。只从完整的块边界恢复光标所在作用域。
        for (int i = Math.Min(line, doc.Lines.Length - 1); i >= 0; i--)
        {
            string text = doc.Lines[i].TrimStart();
            var match = Regex.Match(text, @"^([\p{L}_][\p{L}\p{Nd}_]*)\s*\(");
            if (!match.Success) continue;

            string head = match.Groups[1].Value;
            if (head is "includes" or "no_auto_defaults") return default;
            if (head == "defaults")
            {
                var target = Regex.Match(text[match.Length..], @"^\s*(?:""([^""]+)""|([\p{L}_][\p{L}\p{Nd}_]*))?\s*\)");
                if (!target.Success) continue;
                string name = target.Groups[1].Success ? target.Groups[1].Value : target.Groups[2].Value;
                return new(name.Length == 0 ? null : CanonicalKind(doc.Catalog, name), true);
            }

            var catalog = doc.Catalog.ConfigDesugarCatalog;
            if (head.EndsWith("_end", StringComparison.Ordinal) &&
                (head == "defaults_end" || catalog.IsConfigKind(head[..^4])) &&
                Regex.IsMatch(text[match.Length..], @"^\s*\)"))
                return default;

            string kind = CanonicalKind(doc.Catalog, head);
            if (catalog.IsConfigKind(kind)) return new(kind, false);
        }

        return default;
    }

    internal static string CanonicalKind(HostTypeCatalog catalog, string name) =>
        catalog.CustomConfigKindAliases.GetValueOrDefault(name, name);
}
