using EraScript.Ast;
using EraScript.Lsp.Protocol;
using EraScript.Semantics;
using static EraScript.Lsp.Services.LspPresentation;
using static EraScript.Lsp.Services.Scripting.ScriptSyntax;
using static EraScript.Lsp.Services.Scripting.ScriptDocumentation;

namespace EraScript.Lsp.Services.Scripting;

internal sealed class ScriptSymbols(EraLspWorkspace workspace, ScriptTypeResolver types, ScriptMembers members)
{
    internal LspHover? MemberHover(AnalyzedDocument doc, string before, string word, LspRange range)
    {
        int line = range.Start.Line;
        if (!TryExtractMemberAccessReceiverMultiline(doc.Lines, line, before, out string receiver)) return null;
        if (types.ResolveExpressionTypeForCursor(doc, line, receiver) is not { } target) return null;
        var type = ScriptMembers.Receiver(target);
        if (members.Resolve(type, word, doc) is not { } memberType) return null;
        return Hover("erascript", $"({ScriptMembers.Owner(type)}) {word}: {memberType}",
            members.Documentation(type, word), range);
    }

    internal LspHover? LocalHover(AnalyzedDocument doc, string word, LspRange range)
    {
        var scope = types.CollectScopeSymbols(doc, range.Start.Line);
        if (scope.TryGetValue(word, out var symbol))
            return Hover("erascript", $"{word}: {symbol.Type}", symbol.Doc, range);
        if (doc.CompileResult.TypeInfo is not { } info) return null;
        if (info.Functions.TryGetValue(word, out var fn))
            return Hover("erascript", $"function {word}{fn}", null, range);
        if (info.Classes.TryGetValue(word, out var cls))
            return Hover("erascript", $"class {cls}", BuiltInDocs.GetValueOrDefault(word), range);
        if (info.Records.TryGetValue(word, out var record))
        {
            string fields = string.Join(", ", record.Fields.Select(kv => $"{kv.Key}: {kv.Value}"));
            return Hover("erascript", $"record {record}({fields})", null, range);
        }

        return info.TopLevelSymbols.TryGetValue(word, out var top)
            ? Hover("erascript", $"{word}: {top}", null, range) : null;
    }

    internal static LspHover? GlobalHover(AnalyzedDocument doc, string word, LspRange range)
    {
        string? help = ResolveSymbolDocumentation(doc.Catalog, word);
        if (doc.Catalog.Globals.TryGetValue(word, out var global))
            return Hover("erascript", $"(global) {word}: {global}", help, range);
        if (doc.Catalog.NamedTypes.TryGetValue(word, out var named))
            return Hover("erascript", $"(type) {named}", help, range);
        return string.IsNullOrWhiteSpace(help) ? null :
            new LspHover(new LspMarkupContent("markdown", $"**`{word}`**\n\n{help}"), range);
    }

    internal CallSignature? Signature(AnalyzedDocument doc, int line, string name)
    {
        if (name.StartsWith("new ", StringComparison.Ordinal))
            return Constructor(doc, name[4..]);

        int dot = name.LastIndexOf('.');
        if (dot >= 0)
        {
            string receiver = name[..dot].TrimEnd('?');
            string method = name[(dot + 1)..];
            if (receiver.Length == 0 &&
                !TryExtractMemberAccessReceiverMultiline(doc.Lines, line, ".", out receiver))
                return null;
            if (types.ResolveExpressionTypeForCursor(doc, line, receiver) is not { } target) return null;
            var type = ScriptMembers.Receiver(target);
            return members.Resolve(type, method, doc) is FunctionType fn
                ? new(method, fn, members.Documentation(type, method)) : null;
        }

        FunctionType? signature = types.ResolveExpressionTypeForCursor(doc, line, name) switch
        {
            FunctionType function => function,
            RecordType record => new FunctionType(record.Fields.Select(kv => (kv.Key, kv.Value, false)).ToArray(), record),
            _ => null,
        };
        return signature is null ? null : new(name, signature, ResolveSymbolDocumentation(doc.Catalog, name));
    }

    private CallSignature? Constructor(AnalyzedDocument doc, string name)
    {
        if (name == "StringBuilder" && doc.Catalog.NamedTypes.TryGetValue(name, out var builder))
            return new("new " + name, new([("initial", EraType.Any, true)], builder), BuiltInDocs.GetValueOrDefault(name));
        if (FindClassDeclInDocOrImports(doc, name) is not { } cls) return null;

        var parameters = cls.PrimaryCtorParams.Select(p =>
            (p.Name, p.Type is null ? EraType.Any : new PrimitiveType(FormatTypeRef(p.Type)), p.DefaultValue is not null));
        return new("new " + name, new(parameters.ToArray(), new PrimitiveType(name)), null);
    }

    private ClassDecl? FindClassDeclInDocOrImports(AnalyzedDocument doc, string className)
    {
        if (doc.CompileResult.Ast is { } ast)
        {
            var found = ast.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        foreach (var (_, targetPath) in doc.ResolvedImportPaths)
        {
            var tAst = workspace.GetParsedAst(targetPath);
            var found = tAst?.Declarations.OfType<ClassDecl>().FirstOrDefault(c => c.Name == className);
            if (found is not null) return found;
        }

        return null;
    }
}
