using System.Text;
using EraScript.Lexing;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;

namespace EraScript.Lsp.Grammars;

/// <summary>
/// 跨编辑器/网页高亮器共享的编译器单点真源词法规格快照：
/// 统一从 <see cref="EraLexer"/>、<see cref="ErkKojoParser"/>、<see cref="HostTypeCatalog"/>、
/// <see cref="EraMathModule"/>/<see cref="EraStrModule"/>/<see cref="EraRngModule"/> 与 <see cref="EraBuildDslGlobals"/> 采集，
/// 供 TextMate（VS Code / Rider / Shiki）、CodeMirror 6 与 highlight.js 同步生成。
/// </summary>
public sealed record EraGrammarSpec(
    IReadOnlyList<string> ControlFlowKeywords,
    IReadOnlyList<string> WordOperators,
    IReadOnlyList<string> StorageTypes,
    IReadOnlyList<string> StorageModifiers,
    IReadOnlyList<string> BoolLiterals,
    IReadOnlyList<string> NullLiterals,
    IReadOnlyList<string> Directives,
    IReadOnlyList<string> PrimitiveTypes,
    IReadOnlyList<string> BuiltInClasses,
    IReadOnlyList<string> BuildDslFunctions,
    IReadOnlyList<string> ConfigBlockKinds,
    IReadOnlyList<string> KojoHookDirectives,
    IReadOnlyList<string> KojoControlDirectives,
    IReadOnlyList<string> KojoChoiceMetaKeys)
{
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static EraGrammarSpec Capture()
    {
        var kw = EraLexer.KeywordKinds;

        static string[] Sorted(IEnumerable<string> src) =>
            src.Where(s => !string.IsNullOrWhiteSpace(s))
               .Distinct(StringComparer.Ordinal)
               .OrderBy(s => s, StringComparer.Ordinal)
               .ToArray();

        var controlFlow = Sorted(kw
            .Where(kv => kv.Value is EraTokenKind.If or EraTokenKind.Else or EraTokenKind.ElseIf or EraTokenKind.Then
                or EraTokenKind.End or EraTokenKind.Switch or EraTokenKind.Case or EraTokenKind.When
                or EraTokenKind.For or EraTokenKind.Of or EraTokenKind.While or EraTokenKind.Do
                or EraTokenKind.Repeat or EraTokenKind.Until or EraTokenKind.Return or EraTokenKind.Break
                or EraTokenKind.Continue or EraTokenKind.Defer or EraTokenKind.Using or EraTokenKind.With
                or EraTokenKind.Import or EraTokenKind.Export or EraTokenKind.From
                or EraTokenKind.Include or EraTokenKind.Defaults)
            .Select(kv => kv.Key));

        var wordOps = Sorted(kw
            .Where(kv => kv.Value is EraTokenKind.In or EraTokenKind.Not or EraTokenKind.And or EraTokenKind.Or or EraTokenKind.Is)
            .Select(kv => kv.Key));

        var storageTypes = Sorted(kw
            .Where(kv => kv.Value is EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local
                or EraTokenKind.Function or EraTokenKind.Class or EraTokenKind.Record
                or EraTokenKind.Interface or EraTokenKind.Enum)
            .Select(kv => kv.Key));

        var storageMods = Sorted(kw
            .Where(kv => kv.Value is EraTokenKind.Public or EraTokenKind.Private or EraTokenKind.ReadOnly
                or EraTokenKind.Static or EraTokenKind.Partial or EraTokenKind.Get or EraTokenKind.Set
                or EraTokenKind.Constructor or EraTokenKind.New)
            .Select(kv => kv.Key));

        var bools = Sorted(kw.Where(kv => kv.Value is EraTokenKind.True or EraTokenKind.False).Select(kv => kv.Key));
        var nulls = Sorted(kw.Where(kv => kv.Value is EraTokenKind.Null).Select(kv => kv.Key));
        var directives = Sorted(EraLexer.DirectiveKinds.Keys);

        var defaultCat = HostTypeCatalog.CreateDefault();
        EraMathModule.RegisterToCatalog(defaultCat);
        EraStrModule.RegisterToCatalog(defaultCat);
        EraRngModule.RegisterToCatalog(defaultCat);

        var primitives = Sorted(defaultCat.NamedTypes.Where(kv => kv.Value is PrimitiveType).Select(kv => kv.Key));
        var builtInClasses = Sorted(defaultCat.NamedTypes
            .Where(kv => kv.Value is not PrimitiveType)
            .Select(kv => kv.Key)
            .Concat(["Map"])
            .Concat(EraBuildDslGlobals.BuiltInConstantGroups.Keys)
            .Concat(defaultCat.Globals
                .Where(kv => kv.Value is HostObjectType { IsCharacter: false } && char.IsUpper(kv.Key[0]))
                .Select(kv => kv.Key)));

        var buildCat = HostTypeCatalog.CreateStandalone();
        EraBuildDslGlobals.RegisterToCatalog(buildCat);
        var buildDsl = Sorted(buildCat.Globals.Keys);

        return new EraGrammarSpec(
            controlFlow,
            wordOps,
            storageTypes,
            storageMods,
            bools,
            nulls,
            directives,
            primitives,
            builtInClasses,
            buildDsl,
            Sorted(EraLexer.BuiltInConfigKinds),
            Sorted(ErkKojoParser.BuiltInHookDirectiveNames),
            Sorted(ErkKojoParser.ReservedKojoDirectiveNames),
            Sorted(ErkKojoParser.ChoiceMetadataKeys));
    }
}
