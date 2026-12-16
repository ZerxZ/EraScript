using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static EraScript.Generators.GeneratorSymbols;
using static EraScript.Generators.MethodAnalyzer;

namespace EraScript.Generators;

public sealed partial class EraKojoGenerator
{
    private static LibraryTargetModel? ExtractLibraryTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not TypeDeclarationSyntax typeDecl) return null;
        if (!IsSupportedTarget(typeSym, typeDecl)) return null;

        var libAttr = ctx.Attributes.FirstOrDefault();
        if (libAttr is null) return null;

        bool hasOtherBinding = HasAttribute(typeSym, EraModuleAttr) || HasAttribute(typeSym, EraGlobalAttr);
        bool hasLuaCSharp = ctx.SemanticModel.Compilation.GetTypeByMetadataName("Lua.LuaState") is not null;
        bool hasBackend = ctx.SemanticModel.Compilation.GetTypeByMetadataName("EraScript.Runtime.Abstractions.IEraLuaBackend") is not null;

        var controls = new List<ControlDirectiveModel>();
        var metaKeys = new List<MetaKeyModel>();
        var pacingTags = new List<PacingTagModel>();

        foreach (var attribute in typeSym.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case EraKojoControlAttr when ReadControl(attribute) is { } control:
                    controls.Add(control);
                    break;
                case EraKojoMetaKeyAttr when ReadMetaKey(attribute) is { } key:
                    metaKeys.Add(key);
                    break;
                case EraKojoPacingTagAttr when ReadPacingTag(attribute) is { } pacing:
                    pacingTags.Add(pacing);
                    break;
            }
        }

        var commands = new List<CommandModel>();
        foreach (var member in typeSym.GetMembers())
        {
            if (member is not IMethodSymbol method || !IsExportCandidate(method) ||
                method.Parameters.Any(p => p.RefKind != RefKind.None)) continue;
            commands.Add(ReadCommand(method));
        }

        return new LibraryTargetModel
        {
            Namespace = typeSym.ContainingNamespace.IsGlobalNamespace ? "" : typeSym.ContainingNamespace.ToDisplayString(),
            ClassName = typeSym.Name,
            Modifiers = ExtractTypeModifiers(typeSym, typeDecl),
            TypeKeyword = typeSym.IsRecord ? "record" : "class",
            IsStaticClass = typeSym.IsStatic,
            IsBuiltIn = NamedBool(libAttr, "BuiltIn", false),
            SchemaOnly = NamedBool(libAttr, "SchemaOnly", false),
            HasOtherBindingAttribute = hasOtherBinding,
            HasLuaCSharp = hasLuaCSharp,
            HasBackendAbstractions = hasBackend,
            ControlDirectives = controls.ToArray(),
            Commands = commands.ToArray(),
            MetaKeys = metaKeys.ToArray(),
            PacingTags = pacingTags.ToArray(),
        };
    }

    private static CommandModel ReadCommand(IMethodSymbol method)
    {
        var attr = GetAttribute(method, EraKojoCommandAttr);
        var (funcName, directiveName, registerGlobal) = CommandExport(method, attr);
        var binding = AnalyzeMethod(method, funcName);
        int argumentStyle = NamedInt(attr, "ArgumentStyle");
        string detail = NamedText(attr, "Detail") ?? ExtractXmlSummary(method) ?? $"演出命令 {funcName}";
        string snippet = NamedText(attr, "SnippetWithoutAt") ?? (directiveName is null ? "" :
            BuildDefaultCommandSnippet(directiveName, binding.Parameters, literal: argumentStyle != 0));

        return new CommandModel
        {
            CsName = method.Name,
            FunctionName = funcName,
            DirectiveName = directiveName,
            Aliases = Aliases(attr).ToArray(),
            ExposeDirective = directiveName is not null,
            RegisterGlobal = registerGlobal,
            IsLocalized = NamedBool(attr, "Localized", false),
            StageEffectInt = NamedInt(attr, "StageEffect"),
            ArgumentStyle = argumentStyle,
            AllowInline = NamedBool(attr, "AllowInline", false),
            Binding = binding,
            Detail = detail,
            Documentation = NamedText(attr, "Documentation") ?? detail,
            SnippetWithoutAt = snippet,
        };
    }

    private static ControlDirectiveModel? ReadControl(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length < 2 || FirstString(attr) is not { } name ||
            attr.ConstructorArguments[1].Value is not int kind) return null;
        var detail = NamedString(attr, "Detail") ?? "";
        var documentation = NamedString(attr, "Documentation") ?? "";
        if (string.IsNullOrWhiteSpace(documentation) && !string.IsNullOrWhiteSpace(detail))
            documentation = $"【.erk】{detail}。";

        return new ControlDirectiveModel
        {
            Name = name,
            KindInt = kind,
            IsTopLevel = NamedBool(attr, "IsTopLevel", false),
            HasScriptTail = NamedBool(attr, "HasScriptTail", false),
            Aliases = Aliases(attr).ToArray(),
            Detail = detail,
            Documentation = documentation,
            SnippetWithoutAt = NamedString(attr, "SnippetWithoutAt") ?? name,
        };
    }

    private static MetaKeyModel? ReadMetaKey(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length < 2 || attr.ConstructorArguments[0].Value is not string name ||
            attr.ConstructorArguments[1].Value is not string key) return null;
        var detail = NamedString(attr, "Detail") ?? "";
        var documentation = NamedString(attr, "Documentation") ?? "";
        if (string.IsNullOrWhiteSpace(documentation) && !string.IsNullOrWhiteSpace(detail))
            documentation = $"【.erk 元数据键】{detail}。";

        return new MetaKeyModel
        {
            Name = name,
            CanonicalKey = key,
            TargetsInt = NamedInt(attr, "Targets", 1),
            DialogueValue = NamedInt(attr, "DialogueValue"),
            ValueIsExpression = NamedBool(attr, "ValueIsExpression", true),
            InterpolateStringValue = NamedBool(attr, "InterpolateStringValue", false),
            IncludeInChoiceCompletions = NamedBool(attr, "IncludeInChoiceCompletions", true),
            Detail = detail,
            Documentation = documentation,
            Snippet = NamedString(attr, "Snippet") ?? $"{name}: ${{1:value}}",
        };
    }

    private static PacingTagModel? ReadPacingTag(AttributeData attr)
    {
        if (attr.ConstructorArguments.Length < 2 || attr.ConstructorArguments[0].Value is not string label ||
            attr.ConstructorArguments[1].Value is not string regex) return null;
        string defaultInsert = label.StartsWith("[", StringComparison.Ordinal) ? label.Substring(1) : label;
        return new PacingTagModel
        {
            Label = label,
            RegexPattern = regex,
            InsertText = NamedString(attr, "InsertText") ?? defaultInsert,
            Effect = NamedInt(attr, "Effect"),
            IsSnippet = NamedBool(attr, "IsSnippet", false),
            IncludeInCompletions = NamedBool(attr, "IncludeInCompletions", true),
            Detail = NamedString(attr, "Detail") ?? "",
            Documentation = NamedString(attr, "Documentation") ?? "",
        };
    }
}
