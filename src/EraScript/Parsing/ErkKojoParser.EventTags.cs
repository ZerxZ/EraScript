using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;

namespace EraScript.Parsing;

public static partial class ErkKojoParser
{
    private static bool IsFileTags(EraKojoCatalog rules, string line) =>
        rules.TryStripDirective(line, EraKojoDirectiveKind.FileTags, out _, allowEmptyTail: true, extraDelimiter: '(');

    private static void ReadFileTags(ParserState state)
    {
        SkipBlankAndComments(state);
        if (state.Eof || state.Current.Indent != 0 || !IsFileTags(state.KojoRules, state.Current.Trimmed)) return;
        var line = state.Current;
        state.Index++;
        var (attributes, errors) = EraParser.ParseAttributesSnippet(line.Trimmed, state.FilePath, line.LineNumber);
        state.Diagnostics.AddRange(errors);
        if (attributes is not [var header])
        {
            state.Diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                "@FILE_TAGS 需要单独占一行，例如 @FILE_TAGS(\"NTR\")。", state.LineSpan(line)));
            return;
        }
        state.FileTags = ContentTagSyntax.ReadDirectiveTags(header, state.Diagnostics);
        state.EventTags.UnionWith(state.FileTags);
    }
}
