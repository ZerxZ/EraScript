using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Config;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Lexing;
using Pidgin;
using static Pidgin.Parser<EraScript.Lexing.EraToken>;

namespace EraScript.Parsing;

public static partial class EraParser
{
    // 文件头独占首个有代码的行。保留后续 token 的源位置，避免把文件标签误绑到第一个函数。
    private static IReadOnlyList<string> ReadScriptFileTags(ref IReadOnlyList<EraToken> tokens,
        List<EraDiagnostic> diagnostics)
    {
        var catalog = EraBuiltInKojo.DefaultCatalog;
        int headerLength = 0;
        IReadOnlyList<string> tags = [];
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind != EraTokenKind.At ||
                !catalog.ControlsByName.TryGetValue(tokens[i + 1].Text, out var control) ||
                control.Kind != EraKojoDirectiveKind.FileTags) continue;

            var span = tokens[i].Span;
            if (i != 0)
            {
                diagnostics.Add(new("ERA100", DiagnosticSeverity.Error, "@FILE_TAGS 只能在文件开头声明一次。", span));
                continue;
            }
            var header = tokens.TakeWhile(t => t.Span.Line == span.Line).ToArray();
            var parsed = AttributesParser.Before(End).Parse(header);
            if (parsed.Success && parsed.Value is [var attribute])
                tags = ContentTagSyntax.ReadDirectiveTags(attribute, diagnostics);
            else
                diagnostics.Add(new("ERA100", DiagnosticSeverity.Error, "@FILE_TAGS 需要单独占一行。", span));
            headerLength = header.Length;
            i = headerLength - 1;
        }
        if (headerLength > 0) tokens = tokens.Skip(headerLength).ToArray();
        return tags;
    }

    private static bool ValidTagTarget(IReadOnlyList<EraAttribute> attributes, EraDecl declaration) =>
        declaration is FunctionDecl || !attributes.Any(a =>
            ContentTagSyntax.IsTagDirective(EraBuiltInKojo.DefaultCatalog, a.Name));

    private static IReadOnlyList<string> ReadConfigFileTags(ref IReadOnlyList<EraDecl> declarations,
        List<EraDiagnostic> diagnostics)
    {
        if (declarations.Count == 0 || ErcXmakeDesugarer.DirectCall(declarations[0]) is not
            { Callee: IdentExpr name } call || name.Name != ConfigTagVerbs.File.Name) return [];
        declarations = declarations.Skip(1).ToArray();
        return ContentTagSyntax.ReadConfigTags(call, diagnostics);
    }
}
