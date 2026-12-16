using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Semantics;

namespace EraScript.Parsing;

internal static class ContentTagSyntax
{
    internal static readonly FunctionType Signature = new([("tag", EraType.String, false)], EraType.Void,
        VariadicElementType: EraType.String);

    internal static EraScriptFile BindFile(EraScriptFile file, List<EraDiagnostic> diagnostics)
    {
        if (file.FileKind == EraFileKind.Kojo) return file;
        var tags = new HashSet<string>(file.FileTags, StringComparer.OrdinalIgnoreCase);
        var declarations = file.Declarations.ToArray();
        for (int i = 0; i < declarations.Length; i++)
        {
            if (declarations[i] is FunctionDecl fn && file.FileKind == EraFileKind.Script &&
                (file.FileTags.Count > 0 || fn.Attributes.Count > 0))
            {
                var bound = BindFunction(fn, EraBuiltInKojo.DefaultCatalog, file.FileTags, diagnostics);
                declarations[i] = bound;
                tags.UnionWith(bound.EventTags);
            }
            else if (declarations[i] is DefaultsDecl defaults && file.FileTags.Count > 0)
            {
                declarations[i] = defaults with
                {
                    Entries = defaults.Entries.Select(e => e with { DefaultTags = file.FileTags }).ToArray()
                };
            }
            else if (declarations[i] is ConfigDecl cfg)
            {
                tags.UnionWith(cfg.EventTags);
                if (file.FileTags.Count > 0)
                    declarations[i] = cfg with
                    {
                        EventTags = file.FileTags.Union(cfg.EventTags, StringComparer.OrdinalIgnoreCase).ToArray()
                    };
            }
        }
        return file with { Declarations = declarations, EventTags = tags.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    internal static IReadOnlyList<string> ReadConfigTags(CallExpr call, List<EraDiagnostic> diagnostics)
    {
        if (call.Arguments is [{ Name: null, Value: ArrayLiteralExpr array }])
            return ReadEventTags(array, diagnostics);
        var verb = ((IdentExpr)call.Callee).Name;
        return ReadLiteralTags(verb, call.Arguments, call.Span, diagnostics);
    }

    internal static IReadOnlyList<string> ReadDirectiveTags(EraAttribute directive, List<EraDiagnostic> diagnostics) =>
        ReadLiteralTags("@" + directive.Name, directive.Arguments, directive.Span, diagnostics);

    private static IReadOnlyList<string> ReadLiteralTags(string spelling, IReadOnlyList<EraCallArg> arguments,
        SourceSpan span, List<EraDiagnostic> diagnostics)
    {
        var tags = new List<string>();
        if (arguments.Count == 0)
            diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                $"{spelling} 至少需要一个非空字符串标签。", span));
        foreach (var arg in arguments)
        {
            if (arg.Name != null || arg.Value is not StringLiteralExpr)
            {
                diagnostics.Add(new("ERA100", DiagnosticSeverity.Error,
                    $"{spelling} 只接受用逗号分隔的字符串字面量。", arg.Span));
                continue;
            }
            AddTag(tags, arg.Value, false, diagnostics);
        }
        return tags.AsReadOnly();
    }

    internal static bool IsTagDirective(EraKojoCatalog rules, string name) =>
        rules.ControlsByName.TryGetValue(name, out var directive) && directive.Kind == EraKojoDirectiveKind.EventTags;

    // @TAGS 复用段头参数解析，但不注册为钩子。所有入口及直接调用都使用该段的标签并集。
    internal static FunctionDecl BindFunction(FunctionDecl function, EraKojoCatalog rules,
        IReadOnlyList<string> fileTags, List<EraDiagnostic> diagnostics)
    {
        var tags = new List<string>(fileTags);
        var hooks = new List<EraAttribute>();
        foreach (var attribute in function.Attributes)
        {
            if (IsTagDirective(rules, attribute.Name))
            {
                AddTags(ReadDirectiveTags(attribute, diagnostics));
                continue;
            }
            hooks.Add(attribute);
            bool supplied = false;
            foreach (var arg in attribute.Arguments)
            {
                if (arg.Name is not ("tags" or "TAGS")) continue;
                if (supplied)
                    diagnostics.Add(new("ERA100", DiagnosticSeverity.Error, "同一钩子只能声明一次 TAGS。", arg.Span));
                supplied = true;
                AddTags(ReadEventTags(arg.Value, diagnostics));
            }
        }
        if (tags.Count == 0)
            return hooks.Count == function.Attributes.Count ? function : function with { Attributes = hooks };

        var attributes = hooks.Select(WithTags).ToArray();
        return function with { Attributes = attributes, EventTags = tags.AsReadOnly() };

        void AddTags(IReadOnlyList<string> additions)
        {
            foreach (string tag in additions)
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
        }

        EraAttribute WithTags(EraAttribute attribute)
        {
            var args = attribute.Arguments.Where(a => a.Name is not ("tags" or "TAGS")).ToList();
            var span = attribute.Arguments.FirstOrDefault(a => a.Name is "tags" or "TAGS")?.Span ?? attribute.Span;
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
