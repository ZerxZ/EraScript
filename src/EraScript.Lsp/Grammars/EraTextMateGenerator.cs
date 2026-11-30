using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using EraScript.Lexing;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;

namespace EraScript.Lsp.Grammars;

/// <summary>
/// 编译器单点真源 TextMate 语法生成器：
/// 直接从 <see cref="EraLexer"/>、<see cref="ErkKojoParser"/>、<see cref="HostTypeCatalog"/>、
/// <see cref="EraMathModule"/>/<see cref="EraStrModule"/>/<see cref="EraRngModule"/> 与 <see cref="EraBuildDslGlobals"/>
/// 自动派生 <c>erascript.tmLanguage.json</c>、<c>eraconfig.tmLanguage.json</c> 与 <c>erakojo.tmLanguage.json</c>，
/// 彻底消除语法演进与编辑器高亮之间的漂移。
/// </summary>
public static class EraTextMateGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>生成全部 3 份 TextMate 语法文件内容（键为文件名，值为标准化 LF 的 JSON 文本）。</summary>
    public static IReadOnlyDictionary<string, string> GenerateAll()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["erascript.tmLanguage.json"] = Serialize(BuildEraScriptGrammar()),
            ["eraconfig.tmLanguage.json"] = Serialize(BuildEraConfigGrammar()),
            ["erakojo.tmLanguage.json"] = Serialize(BuildEraKojoGrammar()),
        };
    }

    /// <summary>将生成的 3 份 <c>.tmLanguage.json</c> 写入目标目录（默认 <c>tooling/vscode-erascript/syntaxes</c>）。</summary>
    public static IReadOnlyList<string> WriteAllToDirectory(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var written = new List<string>();
        foreach (var (fileName, content) in GenerateAll())
        {
            string fullPath = Path.Combine(outputDirectory, fileName);
            File.WriteAllText(fullPath, content, Utf8NoBom);
            written.Add(fullPath);
        }

        return written;
    }

    private static string Serialize(object grammar)
    {
        string json = JsonSerializer.Serialize(grammar, JsonOptions);
        return json.Replace("\r\n", "\n") + "\n";
    }

    private static string Alt(IEnumerable<string> items)
    {
        // 长词优先 + 字典序保证正则匹配无前缀吞噬且输出 100% 确定性
        return string.Join("|", items
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length)
            .ThenBy(s => s, StringComparer.Ordinal)
            .Select(Regex.Escape));
    }

    private static object BuildEraScriptGrammar()
    {
        var kw = EraLexer.KeywordKinds;

        var controlFlowKeywords = kw
            .Where(kv => kv.Value is EraTokenKind.If or EraTokenKind.Else or EraTokenKind.ElseIf or EraTokenKind.Then
                or EraTokenKind.End or EraTokenKind.Switch or EraTokenKind.Case or EraTokenKind.When
                or EraTokenKind.For or EraTokenKind.Of or EraTokenKind.While or EraTokenKind.Do
                or EraTokenKind.Repeat or EraTokenKind.Until or EraTokenKind.Return or EraTokenKind.Break
                or EraTokenKind.Continue or EraTokenKind.Defer or EraTokenKind.Using or EraTokenKind.With
                or EraTokenKind.Import or EraTokenKind.Export or EraTokenKind.From
                or EraTokenKind.Include or EraTokenKind.Defaults)
            .Select(kv => kv.Key);

        var wordOperators = kw
            .Where(kv => kv.Value is EraTokenKind.In or EraTokenKind.Not or EraTokenKind.And or EraTokenKind.Or or EraTokenKind.Is)
            .Select(kv => kv.Key);

        var storageTypes = kw
            .Where(kv => kv.Value is EraTokenKind.Let or EraTokenKind.Const or EraTokenKind.Local
                or EraTokenKind.Function or EraTokenKind.Class or EraTokenKind.Record
                or EraTokenKind.Interface or EraTokenKind.Enum)
            .Select(kv => kv.Key);

        var storageModifiers = kw
            .Where(kv => kv.Value is EraTokenKind.Public or EraTokenKind.Private or EraTokenKind.ReadOnly
                or EraTokenKind.Static or EraTokenKind.Partial or EraTokenKind.Get or EraTokenKind.Set
                or EraTokenKind.Constructor or EraTokenKind.New)
            .Select(kv => kv.Key);

        var boolKeywords = kw
            .Where(kv => kv.Value is EraTokenKind.True or EraTokenKind.False)
            .Select(kv => kv.Key);

        var nullKeywords = kw
            .Where(kv => kv.Value is EraTokenKind.Null)
            .Select(kv => kv.Key);

        var directiveAlt = Alt(EraLexer.DirectiveKinds.Keys);

        // 从单源 HostTypeCatalog + CoreStd + BuildDsl 收集内置标量类型、内置类/模块与构建 DSL 函数
        var defaultCat = HostTypeCatalog.CreateDefault();
        EraMathModule.RegisterToCatalog(defaultCat);
        EraStrModule.RegisterToCatalog(defaultCat);
        EraRngModule.RegisterToCatalog(defaultCat);

        var primitiveTypes = defaultCat.NamedTypes
            .Where(kv => kv.Value is PrimitiveType)
            .Select(kv => kv.Key);

        var builtInClasses = defaultCat.NamedTypes
            .Where(kv => kv.Value is not PrimitiveType)
            .Select(kv => kv.Key)
            .Concat(["Map"])
            .Concat(EraBuildDslGlobals.BuiltInConstantGroups.Keys)
            .Concat(defaultCat.Globals
                .Where(kv => kv.Value is HostObjectType { IsCharacter: false } && char.IsUpper(kv.Key[0]))
                .Select(kv => kv.Key));

        var buildCat = HostTypeCatalog.CreateStandalone();
        EraBuildDslGlobals.RegisterToCatalog(buildCat);
        var buildDslFunctions = buildCat.Globals.Keys;

        return new Dictionary<string, object>
        {
            ["$schema"] = "https://raw.githubusercontent.com/martinring/tmlanguage/master/tmlanguage.json",
            ["$comment"] = "AUTO-GENERATED by EraScript.Lsp --generate-grammars from EraLexer / HostTypeCatalog / EraBuildDslGlobals. Do not edit manually.",
            ["name"] = "EraScript",
            ["scopeName"] = "source.erascript",
            ["patterns"] = new object[]
            {
                Include("#comments"),
                Include("#strings"),
                Include("#directives"),
                Include("#decorators"),
                Include("#declarations"),
                Include("#build-dsl"),
                Include("#keywords"),
                Include("#constants"),
                Include("#types"),
                Include("#numbers"),
                Include("#function-calls"),
                Include("#member-access"),
                Include("#operators"),
                Include("#punctuation"),
            },
            ["repository"] = new Dictionary<string, object>
            {
                ["comments"] = Patterns(
                    MatchRule("comment.line.double-slash.erascript", "//.*$"),
                    new Dictionary<string, object>
                    {
                        ["name"] = "comment.block.erascript",
                        ["begin"] = "/\\*",
                        ["end"] = "\\*/",
                        ["beginCaptures"] = Captures(("0", "punctuation.definition.comment.erascript")),
                        ["endCaptures"] = Captures(("0", "punctuation.definition.comment.erascript")),
                    },
                    new Dictionary<string, object>
                    {
                        ["name"] = "comment.block.lua.erascript",
                        ["begin"] = "--\\[\\[",
                        ["end"] = "\\]\\]",
                    },
                    MatchRule("comment.line.double-dash.erascript", "--.*$")),

                ["strings"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["name"] = "string.template.erascript",
                        ["begin"] = "`",
                        ["end"] = "`",
                        ["beginCaptures"] = Captures(("0", "punctuation.definition.string.template.begin.erascript")),
                        ["endCaptures"] = Captures(("0", "punctuation.definition.string.template.end.erascript")),
                        ["patterns"] = new object[]
                        {
                            MatchRule("constant.character.escape.erascript", "\\\\."),
                            new Dictionary<string, object>
                            {
                                ["name"] = "meta.template.expression.erascript",
                                ["begin"] = "\\$\\{",
                                ["end"] = "\\}",
                                ["beginCaptures"] = Captures(("0", "punctuation.definition.template-expression.begin.erascript")),
                                ["endCaptures"] = Captures(("0", "punctuation.definition.template-expression.end.erascript")),
                                ["patterns"] = new object[] { Include("$self") },
                            },
                        },
                    },
                    new Dictionary<string, object>
                    {
                        ["name"] = "string.quoted.double.erascript",
                        ["begin"] = "\"",
                        ["end"] = "\"",
                        ["beginCaptures"] = Captures(("0", "punctuation.definition.string.begin.erascript")),
                        ["endCaptures"] = Captures(("0", "punctuation.definition.string.end.erascript")),
                        ["patterns"] = new object[]
                        {
                            MatchRule("constant.character.escape.erascript", "\\\\."),
                            MatchRule("variable.other.placeholder.erascript", "\\{[A-Za-z_][A-Za-z0-9_]*\\}"),
                        },
                    },
                    new Dictionary<string, object>
                    {
                        ["name"] = "string.quoted.single.erascript",
                        ["begin"] = "'",
                        ["end"] = "'",
                        ["beginCaptures"] = Captures(("0", "punctuation.definition.string.begin.erascript")),
                        ["endCaptures"] = Captures(("0", "punctuation.definition.string.end.erascript")),
                        ["patterns"] = new object[]
                        {
                            MatchRule("constant.character.escape.erascript", "\\\\."),
                        },
                    }),

                ["directives"] = Patterns(
                    MatchRule("keyword.other.directive.erascript", $"#(?:{directiveAlt})\\b")),

                ["decorators"] = Patterns(
                    CaptureRule("(@)([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "punctuation.decorator.erascript"),
                        ("2", "entity.name.tag.decorator.erascript"))),

                ["declarations"] = Patterns(
                    CaptureRule("\\b(function)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "storage.type.function.erascript"),
                        ("2", "entity.name.function.erascript")),
                    CaptureRule("\\b(class)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "storage.type.class.erascript"),
                        ("2", "entity.name.type.class.erascript")),
                    CaptureRule("\\b(record)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "storage.type.struct.erascript"),
                        ("2", "entity.name.type.struct.erascript")),
                    CaptureRule("\\b(interface)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "storage.type.interface.erascript"),
                        ("2", "entity.name.type.interface.erascript")),
                    CaptureRule("\\b(enum)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "storage.type.enum.erascript"),
                        ("2", "entity.name.type.enum.erascript")),
                    CaptureRule("\\b(new)\\s+([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "keyword.operator.new.erascript"),
                        ("2", "entity.name.type.class.erascript"))),

                ["build-dsl"] = Patterns(
                    MatchRule("support.function.dsl.erascript", $"\\b(?:{Alt(buildDslFunctions)})\\b(?=\\s*\\()")),

                ["keywords"] = Patterns(
                    MatchRule("keyword.control.flow.erascript", $"\\b(?:{Alt(controlFlowKeywords)})\\b"),
                    MatchRule("keyword.operator.word.erascript", $"\\b(?:{Alt(wordOperators)})\\b"),
                    MatchRule("storage.type.erascript", $"\\b(?:{Alt(storageTypes)})\\b"),
                    MatchRule("storage.modifier.erascript", $"\\b(?:{Alt(storageModifiers)})\\b"),
                    MatchRule("variable.language.this.erascript", "\\bthis\\b"),
                    MatchRule("variable.language.implicit.erascript", "\\b(?:it_index|it)\\b")),

                ["constants"] = Patterns(
                    MatchRule("constant.language.boolean.erascript", $"\\b(?:{Alt(boolKeywords)})\\b"),
                    MatchRule("constant.language.null.erascript", $"\\b(?:{Alt(nullKeywords)})\\b"),
                    MatchRule("constant.other.caps.erascript", "\\b[A-Z][A-Z0-9_]{2,}\\b")),

                ["types"] = Patterns(
                    MatchRule("support.type.primitive.erascript", $"\\b(?:{Alt(primitiveTypes)})\\b"),
                    MatchRule("support.class.builtin.erascript", $"\\b(?:{Alt(builtInClasses)})\\b"),
                    MatchRule("entity.name.type.erascript", "\\b[A-Z][A-Za-z0-9_]*\\b")),

                ["numbers"] = Patterns(
                    MatchRule("constant.numeric.hex.erascript", "\\b0[xX][0-9a-fA-F_]+\\b"),
                    MatchRule("constant.numeric.float.erascript", "\\b[0-9][0-9_]*\\.[0-9][0-9_]*\\b"),
                    MatchRule("constant.numeric.integer.erascript", "\\b[0-9][0-9_]*\\b")),

                ["function-calls"] = Patterns(
                    CaptureRule("\\b([a-z_][A-Za-z0-9_]*)\\s*(?=\\()",
                        ("1", "entity.name.function.call.erascript"))),

                ["member-access"] = Patterns(
                    CaptureRule("(\\?\\.|\\.)\\s*([A-Za-z_][A-Za-z0-9_]*)\\s*(?=\\()",
                        ("1", "punctuation.accessor.erascript"),
                        ("2", "entity.name.function.method.erascript")),
                    CaptureRule("(\\?\\.|\\.)\\s*([A-Za-z_][A-Za-z0-9_]*)",
                        ("1", "punctuation.accessor.erascript"),
                        ("2", "variable.other.property.erascript"))),

                ["operators"] = Patterns(
                    MatchRule("keyword.operator.arrow.erascript", "=>"),
                    MatchRule("keyword.operator.pipe.erascript", "\\|>"),
                    MatchRule("keyword.operator.range.erascript", "\\.\\.\\.|\\.\\.=|\\.\\."),
                    MatchRule("keyword.operator.coalesce.erascript", "\\?\\?=|\\?\\?|\\?\\."),
                    MatchRule("keyword.operator.comparison.erascript", "==|!=|~=|<=|>=|<|>"),
                    MatchRule("keyword.operator.logical.erascript", "&&|\\|\\||!"),
                    MatchRule("keyword.operator.assignment.erascript", "\\+=|-=|\\*=|/=|="),
                    MatchRule("keyword.operator.arithmetic.erascript", "[+\\-*/%^#]")),

                ["punctuation"] = Patterns(
                    MatchRule("punctuation.separator.erascript", "[,;:]")),
            },
        };
    }

    private static object BuildEraConfigGrammar()
    {
        string configKindsAlt = Alt(EraLexer.BuiltInConfigKinds);
        string directivesAlt = Alt(EraLexer.DirectiveKinds.Keys.Where(k => k is "assert" or "run"));
        var boolKeywords = EraLexer.KeywordKinds
            .Where(kv => kv.Value is EraTokenKind.True or EraTokenKind.False)
            .Select(kv => kv.Key);
        var nullKeywords = EraLexer.KeywordKinds
            .Where(kv => kv.Value is EraTokenKind.Null)
            .Select(kv => kv.Key);

        return new Dictionary<string, object>
        {
            ["$schema"] = "https://raw.githubusercontent.com/martinring/tmlanguage/master/tmlanguage.json",
            ["$comment"] = "AUTO-GENERATED by EraScript.Lsp --generate-grammars from EraLexer.BuiltInConfigKinds. Do not edit manually.",
            ["name"] = "EraConfig",
            ["scopeName"] = "source.eraconfig",
            ["patterns"] = new object[]
            {
                Include("#comments"),
                Include("#directives"),
                Include("#block-headers"),
                Include("#dsl-verbs"),
                Include("#strings"),
                Include("#object-keys"),
                Include("#constants"),
                Include("#numbers"),
                Include("source.erascript#keywords"),
                Include("source.erascript#operators"),
                Include("source.erascript#punctuation"),
            },
            ["repository"] = new Dictionary<string, object>
            {
                ["comments"] = Patterns(
                    MatchRule("comment.line.double-slash.eraconfig", "//.*$"),
                    new Dictionary<string, object>
                    {
                        ["name"] = "comment.block.eraconfig",
                        ["begin"] = "/\\*",
                        ["end"] = "\\*/",
                    },
                    MatchRule("comment.line.double-dash.eraconfig", "--.*$")),

                ["directives"] = Patterns(
                    MatchRule("keyword.other.directive.eraconfig", $"#(?:{directivesAlt})\\b")),

                ["block-headers"] = Patterns(
                    CaptureRule($"^\\s*({configKindsAlt})\\s*(\\()\\s*(\"[^\"]*\")\\s*(\\))",
                        ("1", "storage.type.block.eraconfig"),
                        ("2", "punctuation.section.parens.begin.eraconfig"),
                        ("3", "entity.name.section.eraconfig"),
                        ("4", "punctuation.section.parens.end.eraconfig")),
                    CaptureRule($"^\\s*({configKindsAlt})\\s+(\"[^\"]*\")",
                        ("1", "storage.type.block.eraconfig"),
                        ("2", "entity.name.section.eraconfig")),
                    MatchRule("keyword.control.import.eraconfig", "\\b(?:includes|include|defaults)\\b"),
                    MatchRule("storage.type.block.end.eraconfig", $"\\b(?:{configKindsAlt})_end\\b(?=\\s*\\()")),

                ["dsl-verbs"] = Patterns(
                    MatchRule("support.function.dsl.eraconfig", "\\b(?:set|add|remove)_[a-zA-Z0-9_]+\\b(?=\\s*\\()")),

                ["strings"] = Patterns(
                    MatchRule("constant.other.color.hex.eraconfig", "\"#[0-9a-fA-F]{3,8}\""),
                    new Dictionary<string, object>
                    {
                        ["name"] = "string.quoted.double.eraconfig",
                        ["begin"] = "\"",
                        ["end"] = "\"",
                        ["patterns"] = new object[]
                        {
                            MatchRule("constant.character.escape.eraconfig", "\\\\."),
                        },
                    },
                    new Dictionary<string, object>
                    {
                        ["name"] = "string.quoted.single.eraconfig",
                        ["begin"] = "'",
                        ["end"] = "'",
                        ["patterns"] = new object[]
                        {
                            MatchRule("constant.character.escape.eraconfig", "\\\\."),
                        },
                    }),

                ["object-keys"] = Patterns(
                    CaptureRule("([A-Za-z_][A-Za-z0-9_]*)\\s*(:)",
                        ("1", "variable.other.property.eraconfig"),
                        ("2", "punctuation.separator.key-value.eraconfig"))),

                ["constants"] = Patterns(
                    MatchRule("constant.language.boolean.eraconfig", $"\\b(?:{Alt(boolKeywords)})\\b"),
                    MatchRule("constant.language.null.eraconfig", $"\\b(?:{Alt(nullKeywords)})\\b"),
                    MatchRule("constant.other.caps.eraconfig", "\\b[A-Z][A-Z0-9_]{2,}\\b")),

                ["numbers"] = Patterns(
                    MatchRule("constant.numeric.hex.eraconfig", "\\b0[xX][0-9a-fA-F_]+\\b"),
                    MatchRule("constant.numeric.float.eraconfig", "-?\\b[0-9][0-9_]*\\.[0-9][0-9_]*\\b"),
                    MatchRule("constant.numeric.integer.eraconfig", "-?\\b[0-9][0-9_]*\\b")),
            },
        };
    }

    private static object BuildEraKojoGrammar()
    {
        string choiceMetaAlt = Alt(ErkKojoParser.ChoiceMetadataKeys);

        return new Dictionary<string, object>
        {
            ["$schema"] = "https://raw.githubusercontent.com/martinring/tmlanguage/master/tmlanguage.json",
            ["$comment"] = "AUTO-GENERATED by EraScript.Lsp --generate-grammars from ErkKojoParser. Do not edit manually.",
            ["name"] = "EraKojo",
            ["scopeName"] = "source.erakojo",
            ["patterns"] = new object[]
            {
                Include("#comments"),
                Include("#kojo-header"),
                Include("#import-directive"),
                Include("#do-multiline"),
                Include("#do-singleline"),
                Include("#control-directives"),
                Include("#choice-directive"),
                Include("#return-directive"),
                Include("#hook-attributes"),
                Include("#dialogue-line"),
                Include("#narration-inline"),
            },
            ["repository"] = new Dictionary<string, object>
            {
                ["comments"] = Patterns(
                    MatchRule("comment.line.double-slash.erakojo", "^\\s*//.*$"),
                    MatchRule("comment.line.double-dash.erakojo", "^\\s*--.*$")),

                ["kojo-header"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["match"] = "^\\s*(@KOJO)\\s+([A-Za-z_][A-Za-z0-9_]*)(.*)$",
                        ["captures"] = new Dictionary<string, object>
                        {
                            ["1"] = new Dictionary<string, object> { ["name"] = "keyword.control.section.erakojo" },
                            ["2"] = new Dictionary<string, object> { ["name"] = "entity.name.function.section.erakojo" },
                            ["3"] = new Dictionary<string, object>
                            {
                                ["patterns"] = new object[] { Include("source.erascript") },
                            },
                        },
                    }),

                ["import-directive"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["match"] = "^\\s*(@IMPORT)\\b(.*?)\\b(FROM)\\s+(\"[^\"]*\")",
                        ["captures"] = new Dictionary<string, object>
                        {
                            ["1"] = new Dictionary<string, object> { ["name"] = "keyword.control.import.erakojo" },
                            ["2"] = new Dictionary<string, object>
                            {
                                ["patterns"] = new object[] { Include("source.erascript") },
                            },
                            ["3"] = new Dictionary<string, object> { ["name"] = "keyword.control.from.erakojo" },
                            ["4"] = new Dictionary<string, object> { ["name"] = "string.quoted.double.erakojo" },
                        },
                    }),

                ["do-multiline"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["name"] = "meta.embedded.block.erascript",
                        ["begin"] = "^\\s*(@DO)\\s*(\\{)",
                        ["end"] = "^\\s*(\\})",
                        ["beginCaptures"] = Captures(
                            ("1", "keyword.control.do.erakojo"),
                            ("2", "punctuation.section.block.begin.erakojo")),
                        ["endCaptures"] = Captures(("1", "punctuation.section.block.end.erakojo")),
                        ["patterns"] = new object[] { Include("source.erascript") },
                    }),

                ["do-singleline"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["match"] = "^\\s*(@DO)\\s+(.+)$",
                        ["captures"] = new Dictionary<string, object>
                        {
                            ["1"] = new Dictionary<string, object> { ["name"] = "keyword.control.do.erakojo" },
                            ["2"] = new Dictionary<string, object>
                            {
                                ["patterns"] = new object[] { Include("source.erascript") },
                            },
                        },
                    }),

                ["control-directives"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["match"] = "^\\s*(@(?:ELSEIF|ELSE\\s+IF|IF))\\s+(.+)$",
                        ["captures"] = new Dictionary<string, object>
                        {
                            ["1"] = new Dictionary<string, object> { ["name"] = "keyword.control.conditional.erakojo" },
                            ["2"] = new Dictionary<string, object>
                            {
                                ["patterns"] = new object[] { Include("source.erascript") },
                            },
                        },
                    },
                    CaptureRule("^\\s*(@ELSE)\\b", ("1", "keyword.control.conditional.erakojo"))),

                ["choice-directive"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["begin"] = "^\\s*(@CHOICE)\\b",
                        ["end"] = "$",
                        ["beginCaptures"] = Captures(("1", "keyword.control.choice.erakojo")),
                        ["patterns"] = new object[]
                        {
                            new Dictionary<string, object>
                            {
                                ["name"] = "meta.choice.metadata.erakojo",
                                ["begin"] = $"\\[(?=\\s*(?:{choiceMetaAlt})\\s*:)",
                                ["end"] = "\\]",
                                ["beginCaptures"] = Captures(("0", "punctuation.definition.bracket.begin.erakojo")),
                                ["endCaptures"] = Captures(("0", "punctuation.definition.bracket.end.erakojo")),
                                ["patterns"] = new object[]
                                {
                                    CaptureRule($"\\b({choiceMetaAlt})\\s*(:)",
                                        ("1", "variable.parameter.meta.erakojo"),
                                        ("2", "punctuation.separator.erakojo")),
                                    Include("source.erascript"),
                                },
                            },
                            MatchRule("constant.other.choice-id.erakojo", "\"[^\"]*\""),
                            Include("#narration-inline"),
                        },
                    }),

                ["return-directive"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["match"] = "^\\s*(@RETURN)(?:\\s+(.*))?$",
                        ["captures"] = new Dictionary<string, object>
                        {
                            ["1"] = new Dictionary<string, object> { ["name"] = "keyword.control.return.erakojo" },
                            ["2"] = new Dictionary<string, object>
                            {
                                ["patterns"] = new object[] { Include("source.erascript") },
                            },
                        },
                    }),

                ["hook-attributes"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["begin"] = "^\\s*(@)([A-Z_][A-Z0-9_]*)\\s*(\\()",
                        ["end"] = "\\)",
                        ["beginCaptures"] = Captures(
                            ("1", "punctuation.decorator.erakojo"),
                            ("2", "entity.name.tag.decorator.erakojo"),
                            ("3", "punctuation.section.parens.begin.erakojo")),
                        ["endCaptures"] = Captures(("0", "punctuation.section.parens.end.erakojo")),
                        ["patterns"] = new object[]
                        {
                            CaptureRule("\\b([A-Z_][A-Z0-9_]*)\\s*(:)",
                                ("1", "variable.parameter.erakojo"),
                                ("2", "punctuation.separator.erakojo")),
                            Include("source.erascript"),
                        },
                    },
                    CaptureRule("^\\s*(@)([A-Z_][A-Z0-9_]*)\\b",
                        ("1", "punctuation.decorator.erakojo"),
                        ("2", "entity.name.tag.decorator.erakojo"))),

                ["dialogue-line"] = Patterns(
                    new Dictionary<string, object>
                    {
                        ["begin"] = "^\\s*([A-Za-z_][A-Za-z0-9_]*)(\\()([A-Za-z_][A-Za-z0-9_]*)(\\))\\s*([:：])",
                        ["end"] = "$",
                        ["beginCaptures"] = Captures(
                            ("1", "entity.name.type.class.speaker.erakojo"),
                            ("2", "punctuation.section.parens.begin.erakojo"),
                            ("3", "support.constant.expression.erakojo"),
                            ("4", "punctuation.section.parens.end.erakojo"),
                            ("5", "punctuation.separator.dialogue.erakojo")),
                        ["contentName"] = "string.unquoted.dialogue.erakojo",
                        ["patterns"] = new object[] { Include("#narration-inline") },
                    },
                    new Dictionary<string, object>
                    {
                        ["begin"] = "^\\s*(\\()([A-Za-z_][A-Za-z0-9_]*)(\\))\\s*([:：])",
                        ["end"] = "$",
                        ["beginCaptures"] = Captures(
                            ("1", "punctuation.section.parens.begin.erakojo"),
                            ("2", "support.constant.expression.erakojo"),
                            ("3", "punctuation.section.parens.end.erakojo"),
                            ("4", "punctuation.separator.dialogue.erakojo")),
                        ["contentName"] = "string.unquoted.dialogue.erakojo",
                        ["patterns"] = new object[] { Include("#narration-inline") },
                    },
                    new Dictionary<string, object>
                    {
                        ["begin"] = "^\\s*([A-Za-z_][A-Za-z0-9_]*)\\s*([:：])(?!//)",
                        ["end"] = "$",
                        ["beginCaptures"] = Captures(
                            ("1", "entity.name.type.class.speaker.erakojo"),
                            ("2", "punctuation.separator.dialogue.erakojo")),
                        ["contentName"] = "string.unquoted.dialogue.erakojo",
                        ["patterns"] = new object[] { Include("#narration-inline") },
                    }),

                ["narration-inline"] = Patterns(
                    MatchRule("variable.other.placeholder.erakojo", "\\{[A-Za-z_][A-Za-z0-9_.]*\\}"),
                    MatchRule("keyword.operator.pacing.erakojo", "\\[(?:-|>|wait|clear|br|shake|flash|color=[^\\]]+)\\]")),
            },
        };
    }

    private static Dictionary<string, object> Include(string target) => new() { ["include"] = target };

    private static Dictionary<string, object> Patterns(params object[] rules) => new() { ["patterns"] = rules };

    private static Dictionary<string, object> MatchRule(string name, string match) => new()
    {
        ["name"] = name,
        ["match"] = match,
    };

    private static Dictionary<string, object> CaptureRule(string match, params (string Group, string Scope)[] captures) => new()
    {
        ["match"] = match,
        ["captures"] = Captures(captures),
    };

    private static Dictionary<string, object> Captures(params (string Group, string Scope)[] captures)
    {
        var dict = new Dictionary<string, object>();
        foreach (var (group, scope) in captures)
        {
            dict[group] = new Dictionary<string, object> { ["name"] = scope };
        }

        return dict;
    }
}
