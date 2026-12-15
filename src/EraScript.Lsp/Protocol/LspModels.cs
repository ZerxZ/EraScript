using System.Text.Json;
using System.Text.Json.Serialization;

namespace EraScript.Lsp.Protocol;

public static class LspJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };
}

public sealed record LspPosition(int Line, int Character);

public sealed record LspRange(LspPosition Start, LspPosition End);

public sealed record LspLocation(string Uri, LspRange Range);

public sealed record LspTextEdit(LspRange Range, string NewText);

public sealed record LspWorkspaceEdit(IReadOnlyDictionary<string, IReadOnlyList<LspTextEdit>> Changes);

public sealed record LspCodeAction(string Title, LspWorkspaceEdit Edit);

public sealed record LspDiagnostic(
    LspRange Range,
    int Severity,
    string? Code,
    string Source,
    string Message);

public static class LspDiagnosticSeverity
{
    public const int Error = 1;
    public const int Warning = 2;
    public const int Information = 3;
    public const int Hint = 4;
}

public sealed record LspMarkupContent(string Kind, string Value);

public sealed record LspHover(LspMarkupContent Contents, LspRange? Range = null);

public sealed record LspCompletionItem(
    string Label,
    int Kind,
    string? Detail = null,
    LspMarkupContent? Documentation = null,
    string? InsertText = null,
    int? InsertTextFormat = null,
    string? SortText = null,
    string? FilterText = null,
    LspTextEdit? TextEdit = null);

public sealed record LspCompletionList(bool IsIncomplete, IReadOnlyList<LspCompletionItem> Items);

public static class LspCompletionItemKind
{
    public const int Text = 1;
    public const int Method = 2;
    public const int Function = 3;
    public const int Constructor = 4;
    public const int Field = 5;
    public const int Variable = 6;
    public const int Class = 7;
    public const int Interface = 8;
    public const int Module = 9;
    public const int Property = 10;
    public const int Value = 12;
    public const int Enum = 13;
    public const int Keyword = 14;
    public const int Snippet = 15;
    public const int File = 17;
    public const int EnumMember = 20;
    public const int Constant = 21;
    public const int Struct = 22;
    public const int Event = 23;
    public const int TypeParameter = 25;
}

public static class LspInsertTextFormat
{
    public const int PlainText = 1;
    public const int Snippet = 2;
}

public sealed record LspDocumentSymbol(
    string Name,
    string? Detail,
    int Kind,
    LspRange Range,
    LspRange SelectionRange,
    IReadOnlyList<LspDocumentSymbol>? Children = null);

public static class LspSymbolKind
{
    public const int File = 1;
    public const int Module = 2;
    public const int Namespace = 3;
    public const int Class = 5;
    public const int Method = 6;
    public const int Property = 7;
    public const int Field = 8;
    public const int Constructor = 9;
    public const int Enum = 10;
    public const int Interface = 11;
    public const int Function = 12;
    public const int Variable = 13;
    public const int Constant = 14;
    public const int Object = 19;
    public const int EnumMember = 22;
    public const int Struct = 23;
    public const int Event = 24;
}

public sealed record LspParameterInformation(string Label, LspMarkupContent? Documentation = null);

public sealed record LspSignatureInformation(
    string Label,
    LspMarkupContent? Documentation,
    IReadOnlyList<LspParameterInformation> Parameters);

public sealed record LspSignatureHelp(
    IReadOnlyList<LspSignatureInformation> Signatures,
    int ActiveSignature,
    int ActiveParameter);

public sealed record LspInlayHint(
    LspPosition Position,
    string Label,
    int Kind,
    bool PaddingLeft = false,
    bool PaddingRight = false);

public static class LspInlayHintKind
{
    public const int Type = 1;
    public const int Parameter = 2;
}

public sealed record LspSemanticTokens(int[] Data);

public static class LspSemanticTokenLegend
{
    public static readonly string[] TokenTypes =
    [
        "namespace",     // 0
        "type",          // 1
        "class",         // 2
        "enum",          // 3
        "interface",     // 4
        "struct",        // 5
        "typeParameter", // 6
        "parameter",     // 7
        "variable",      // 8
        "property",      // 9
        "enumMember",    // 10
        "function",      // 11
        "method",        // 12
        "macro",         // 13
        "decorator",     // 14
    ];

    public static readonly string[] TokenModifiers =
    [
        "declaration",   // bit 0 (1)
        "readonly",      // bit 1 (2)
        "static",        // bit 2 (4)
        "defaultLibrary",// bit 3 (8)
    ];

    public const int TypeNamespace = 0;
    public const int TypeType = 1;
    public const int TypeClass = 2;
    public const int TypeEnum = 3;
    public const int TypeInterface = 4;
    public const int TypeStruct = 5;
    public const int TypeTypeParameter = 6;
    public const int TypeParameter = 7;
    public const int TypeVariable = 8;
    public const int TypeProperty = 9;
    public const int TypeEnumMember = 10;
    public const int TypeFunction = 11;
    public const int TypeMethod = 12;
    public const int TypeMacro = 13;
    public const int TypeDecorator = 14;

    public const int ModDeclaration = 1 << 0;
    public const int ModReadonly = 1 << 1;
    public const int ModStatic = 1 << 2;
    public const int ModDefaultLibrary = 1 << 3;
}
