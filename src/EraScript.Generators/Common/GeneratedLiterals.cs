using Microsoft.CodeAnalysis.CSharp;

namespace EraScript.Generators;

internal static class GeneratedLiterals
{
    internal static string Quote(string value) => SymbolDisplay.FormatLiteral(value, true);
    internal static string BoolLit(bool value) => value ? "true" : "false";
}
