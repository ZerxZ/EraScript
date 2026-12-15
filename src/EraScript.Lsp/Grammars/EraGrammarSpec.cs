using System.Text;
using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Lexing;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;

namespace EraScript.Lsp.Grammars;

/// <summary>
/// 跨编辑器/网页高亮器共享的编译器单点真源词法规格快照：
/// 统一从 <see cref="EraLexer"/>、<see cref="EraBuiltInKojo"/>、<see cref="HostTypeCatalog"/>、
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
    IReadOnlyList<string> KojoActionDirectives,
    IReadOnlyList<string> KojoScriptTailDirectives,
    IReadOnlyList<string> KojoBareDirectives,
    IReadOnlyList<string> KojoChoiceMetaKeys,
    IReadOnlyList<string> KojoPacingTagPatterns)
{
    public IReadOnlyList<string> KojoTextDirectives { get; init; } = [];
    public IReadOnlyList<string> KojoAliasDirectives { get; init; } = [];
    public IReadOnlyList<string> KojoSections { get; init; } = [];
    public IReadOnlyList<string> KojoLiteralActions { get; init; } = [];
    public IReadOnlyList<string> KojoDialogueMetaKeys { get; init; } = [];
    public IReadOnlyList<string> KojoBranchMetaKeys { get; init; } = [];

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
                or EraTokenKind.Import or EraTokenKind.Export or EraTokenKind.From)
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
            .Concat(["Map", "Result"])
            .Concat(EraBuildDslGlobals.BuiltInConstantGroups.Keys)
            .Concat(defaultCat.Globals
                .Where(kv => kv.Value is HostObjectType { IsCharacter: false } && char.IsUpper(kv.Key[0]))
                .Select(kv => kv.Key)));

        var buildCat = HostTypeCatalog.CreateStandalone();
        EraBuildDslGlobals.RegisterToCatalog(buildCat);
        var buildDsl = Sorted(buildCat.Globals.Keys);

        var kojoCat = EraBuiltInKojo.DefaultCatalog;
        var kojoHooks = Sorted(kojoCat.Hooks.Select(h => h.DirectiveName));
        var kojoControls = Sorted(kojoCat.ControlDirectives
            .Where(c => c.Kind != EraKojoDirectiveKind.SectionHeader)
            .Select(c => c.Name));
        var kojoActions = Sorted(kojoCat.Commands
            .Where(c => c.ExposeDirective && !string.IsNullOrWhiteSpace(c.DirectiveName))
            .Select(c => c.DirectiveName!));
        var kojoScriptTail = Sorted(kojoCat.ControlDirectives
            .Where(c => c.HasScriptTail &&
                        c.Kind is not (EraKojoDirectiveKind.CaseBranch or EraKojoDirectiveKind.DoAction or EraKojoDirectiveKind.ReturnAction))
            .SelectMany(c => new[] { c.Name }.Concat(c.Aliases)));
        var kojoBare = Sorted(kojoCat.ControlDirectives
            .Where(c => !c.HasScriptTail && !c.IsTopLevel && c.Kind != EraKojoDirectiveKind.ChoiceItem)
            .Select(c => c.Name));
        var kojoMeta = Sorted(kojoCat.MetaKeys.Select(m => m.Name));
        var inlineTags = kojoCat.ActionsByDirectiveOrAlias
            .Where(item => item.Value.SupportsInline)
            .Select(item => "@" + item.Key + (item.Value.Signature.Parameters.Count == 0 ? "" : @"(?:[ \t]+[^\]&\r\n]+)?"))
            .ToArray();
        string inline = "(?:" + string.Join("|", inlineTags) + ")";
        var kojoPacing = kojoCat.PacingTags
            .Select(t => t.RegexPattern)
            .Concat(inlineTags.Length == 0 ? [] : new[] { inline + @"(?:[ \t]*&[ \t]*" + inline + ")*" })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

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
            kojoHooks,
            kojoControls,
            kojoActions,
            kojoScriptTail,
            kojoBare,
            kojoMeta,
            kojoPacing)
        {
            KojoBranchMetaKeys = Sorted(kojoCat.MetaKeys
                .Where(m => (m.Targets & ~EraKojoMetaTarget.Dialogue) != 0)
                .Select(m => m.Name)),
            KojoDialogueMetaKeys = Sorted(kojoCat.MetaKeys
                .Where(m => m.Targets.HasFlag(EraKojoMetaTarget.Dialogue))
                .Select(m => m.Name)),
            KojoLiteralActions = Sorted(kojoCat.Commands
                .Where(c => c.ExposeDirective && c.ArgumentStyle != EraKojoArgumentStyle.Script)
                .Select(c => c.DirectiveName!)),
            KojoSections = Sorted(kojoCat.ControlDirectives
                .Where(c => c.Kind is EraKojoDirectiveKind.SectionHeader or EraKojoDirectiveKind.Fragment or EraKojoDirectiveKind.Preset)
                .SelectMany(c => new[] { c.Name }.Concat(c.Aliases))),
            KojoAliasDirectives = Sorted(kojoCat.ControlDirectives
                .Where(c => c.Kind == EraKojoDirectiveKind.SpeakerAlias)
                .SelectMany(c => new[] { c.Name }.Concat(c.Aliases))),
            KojoTextDirectives = Sorted(kojoCat.ControlDirectives
                .Where(c => c.Kind == EraKojoDirectiveKind.TextBlock)
                .SelectMany(c => new[] { c.Name }.Concat(c.Aliases)))
        };
    }
}
