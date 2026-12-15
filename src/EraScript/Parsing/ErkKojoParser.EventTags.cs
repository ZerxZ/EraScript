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
        state.FileTags = ReadDirectiveTags(header, state.Diagnostics);
        state.EventTags.UnionWith(state.FileTags);
    }

    private static IReadOnlyList<string> ReadDirectiveTags(EraAttribute directive, List<EraDiagnostic> diagnostics)
    {
        var tags = new List<string>();
        if (directive.Arguments.Count == 0)
            diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                $"@{directive.Name} 至少需要一个非空字符串标签。", directive.Span));
        foreach (var arg in directive.Arguments)
        {
            if (arg.Name != null || arg.Value is not StringLiteralExpr)
            {
                diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                    $"@{directive.Name} 只接受用逗号分隔的字符串字面量。", arg.Span));
                continue;
            }
            AddTag(tags, arg.Value, false, diagnostics);
        }
        return tags.AsReadOnly();
    }

    private static bool IsTagDirective(EraKojoCatalog rules, string name) =>
        rules.ControlsByName.TryGetValue(name, out var directive) && directive.Kind == EraKojoDirectiveKind.EventTags;

    // @TAGS 复用段头参数解析，但不注册为钩子。所有入口及直接调用都使用该段的标签并集。
    private static FunctionDecl BindEventTags(FunctionDecl function, ParserState state)
    {
        var diagnostics = state.Diagnostics;
        var tags = new List<string>(state.FileTags);
        var hooks = new List<EraAttribute>();
        foreach (var attribute in function.Attributes)
        {
            if (IsTagDirective(state.KojoRules, attribute.Name))
            {
                AddTags(ReadDirectiveTags(attribute, diagnostics));
                continue;
            }
            hooks.Add(attribute);
            bool supplied = false;
            foreach (var arg in attribute.Arguments)
            {
                if (arg.Name != "tags") continue;
                if (supplied)
                    diagnostics.Add(new("ERA100", DiagnosticSeverity.Error, "同一钩子只能声明一次 TAGS。", arg.Span));
                supplied = true;
                AddTags(ReadEventTags(arg.Value, diagnostics));
            }
        }
        if (tags.Count == 0)
            return hooks.Count == function.Attributes.Count ? function : function with { Attributes = hooks };

        state.EventTags.UnionWith(tags);
        var attributes = hooks.Select(WithTags).ToArray();
        return function with { Attributes = attributes, EventTags = tags.AsReadOnly() };

        void AddTags(IReadOnlyList<string> additions)
        {
            foreach (string tag in additions)
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
        }

        EraAttribute WithTags(EraAttribute attribute)
        {
            var args = attribute.Arguments.Where(a => a.Name != "tags").ToList();
            var span = attribute.Arguments.FirstOrDefault(a => a.Name == "tags")?.Span ?? attribute.Span;
            var elements = tags.Select(tag => new ArrayElement(false, new StringLiteralExpr(tag, span))).ToArray();
            args.Add(new("tags", new ArrayLiteralExpr(elements, span), span));
            return attribute with { Arguments = args };
        }
    }

    internal static IReadOnlyList<string> ReadEventTags(EraExpr expression, List<EraDiagnostic> diagnostics)
    {
        var tags = new List<string>();
        if (expression is ArrayLiteralExpr { Elements.Count: > 0 } array)
        {
            foreach (var element in array.Elements)
                AddTag(tags, element.Expression, element.IsSpread, diagnostics);
        }
        else AddTag(tags, expression, false, diagnostics);
        return tags;
    }

    private static void AddTag(List<string> tags, EraExpr value, bool spread, List<EraDiagnostic> diagnostics)
    {
        if (spread || value is not StringLiteralExpr literal || string.IsNullOrWhiteSpace(literal.Value) ||
            literal.Value.Any(char.IsControl))
        {
            diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                "TAGS 需要非空字符串字面量或非空字符串列表，例如 TAGS: [\"日常\", \"纯爱\"]。", value.Span));
            return;
        }
        string tag = literal.Value.Trim();
        if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
    }
}
