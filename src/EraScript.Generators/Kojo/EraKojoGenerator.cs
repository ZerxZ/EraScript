using static EraScript.Generators.MethodAnalyzer;
using static EraScript.Generators.BindingEmitter;
using static EraScript.Generators.GeneratorSymbols;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// <c>.erk</c> 现代文本优先口上增量源生成器（单点真源）：
/// 扫描 <c>[EraKojoHook]</c> 与 <c>[EraKojoLibrary]</c>（含 <c>[EraKojoCommand]</c>、<c>[EraKojoControlDirective]</c>、
/// <c>[EraKojoMetaKey]</c>、<c>[EraKojoPacingTag]</c>），零反射生成：
/// <list type="bullet">
///   <item><description><c>HookDescriptor</c> / <c>KojoDescriptor</c>（驱动 <c>ErkKojoParser</c>、<c>ErkVisualCodec</c>、<c>EraFormatter</c>、<c>EraGrammarSpec</c> 与 <c>EraLspFeatures</c>）；</description></item>
///   <item><description><c>RegisterToCatalog(HostTypeCatalog)</c>（一键注册全局函数、本地化提取函数、钩子特性与口上指令去糖规则）；</description></item>
///   <item><description><c>FromAttribute(EraAttribute)</c>（零反射口上钩子特性 AST 反序列化）；</description></item>
///   <item><description><c>InstallToBackend(IEraLuaBackend)</c> 与 <c>InstallToLua(LuaState)</c>（当 <c>SchemaOnly == false</c> 时自动生成跨后端运行时绑定）。</description></item>
/// </list>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class EraKojoGenerator : IIncrementalGenerator
{
    private const string EraKojoHookAttr = "EraScript.Attributes.EraKojoHookAttribute";
    private const string EraKojoHookParamAttr = "EraScript.Attributes.EraKojoHookParamAttribute";
    private const string EraKojoLibraryAttr = "EraScript.Attributes.EraKojoLibraryAttribute";
    private const string EraKojoCommandAttr = "EraScript.Attributes.EraKojoCommandAttribute";
    private const string EraKojoControlAttr = "EraScript.Attributes.EraKojoControlDirectiveAttribute";
    private const string EraKojoMetaKeyAttr = "EraScript.Attributes.EraKojoMetaKeyAttribute";
    private const string EraKojoPacingTagAttr = "EraScript.Attributes.EraKojoPacingTagAttribute";
    private const string EraModuleAttr = "EraScript.Attributes.EraModuleAttribute";
    private const string EraGlobalAttr = "EraScript.Attributes.EraGlobalAttribute";
    private const string EraNameAttr = "EraScript.Attributes.EraNameAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var hookTargets = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraKojoHookAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractHookTarget(ctx))
            .Where(static m => m is not null);

        var libTargets = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraKojoLibraryAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractLibraryTarget(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(hookTargets, static (spc, model) => EmitHookTarget(spc, model!));
        context.RegisterSourceOutput(libTargets, static (spc, model) => EmitLibraryTarget(spc, model!));
    }

    private enum HookPropKind
    {
        None,
        String,
        StringArray,
        Int,
        NullableInt,
        Long,
        NullableLong,
        Double,
        NullableDouble,
        Bool,
        NullableBool,
        Enum,
        ScalarObject,
    }

    private sealed class HookParamModel : IEquatable<HookParamModel>
    {
        public string CsName = "";
        public string CsType = "";
        public string DirectiveKey = "";
        public string CanonicalKey = "";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public HookPropKind PropKind = HookPropKind.None;
        public int PositionalIndex = -1;
        public bool Optional = true;
        public bool HasSetter;
        public string Detail = "";
        public string Documentation = "";
        public string Snippet = "";

        public bool Equals(HookParamModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   CsType == other.CsType &&
                   DirectiveKey == other.DirectiveKey &&
                   CanonicalKey == other.CanonicalKey &&
                   EraTypeExpr == other.EraTypeExpr &&
                   PropKind == other.PropKind &&
                   PositionalIndex == other.PositionalIndex &&
                   Optional == other.Optional &&
                   HasSetter == other.HasSetter &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as HookParamModel);
        public override int GetHashCode() => (CsName.GetHashCode() * 397) ^ DirectiveKey.GetHashCode();
    }

    private sealed class HookTargetModel : IEquatable<HookTargetModel>
    {
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public string TypeKeyword = "class";
        public bool IsStaticClass;
        public bool HasParameterlessCtor;
        public string DirectiveName = "";
        public string CanonicalName = "";
        public string[] Aliases = Array.Empty<string>();
        public bool IsBuiltIn;
        public string? DefaultContextTypeName;
        public bool IncludeInKojoCompletions = true;
        public bool IncludeInScriptDecorators = true;
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";
        public string ScriptDecoratorSnippet = "";
        public HookParamModel[] Parameters = Array.Empty<HookParamModel>();

        public bool Equals(HookTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   ClassName == other.ClassName &&
                   Modifiers == other.Modifiers &&
                   TypeKeyword == other.TypeKeyword &&
                   IsStaticClass == other.IsStaticClass &&
                   HasParameterlessCtor == other.HasParameterlessCtor &&
                   DirectiveName == other.DirectiveName &&
                   CanonicalName == other.CanonicalName &&
                   IsBuiltIn == other.IsBuiltIn &&
                   DefaultContextTypeName == other.DefaultContextTypeName &&
                   IncludeInKojoCompletions == other.IncludeInKojoCompletions &&
                   IncludeInScriptDecorators == other.IncludeInScriptDecorators &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   ScriptDecoratorSnippet == other.ScriptDecoratorSnippet &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   Parameters.SequenceEqual(other.Parameters);
        }

        public override bool Equals(object? obj) => Equals(obj as HookTargetModel);
        public override int GetHashCode() => (Namespace.GetHashCode() * 397) ^ ClassName.GetHashCode();
    }

    private sealed class CommandModel : IEquatable<CommandModel>
    {
        public string CsName = "";
        public string FunctionName = "";
        public string? DirectiveName;
        public string[] Aliases = Array.Empty<string>();
        public bool ExposeDirective = true;
        public bool RegisterGlobal = true;
        public bool IsLocalized;
        public int StageEffectInt;
        public int ArgumentStyle;
        public bool AllowInline;
        public MethodModel Binding = new();
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";

        public bool Equals(CommandModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   FunctionName == other.FunctionName &&
                   DirectiveName == other.DirectiveName &&
                   ExposeDirective == other.ExposeDirective &&
                   RegisterGlobal == other.RegisterGlobal &&
                   IsLocalized == other.IsLocalized &&
                   StageEffectInt == other.StageEffectInt &&
                   ArgumentStyle == other.ArgumentStyle &&
                   AllowInline == other.AllowInline &&
                   Binding == other.Binding &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   Aliases.SequenceEqual(other.Aliases);
        }

        public override bool Equals(object? obj) => Equals(obj as CommandModel);
        public override int GetHashCode() => FunctionName.GetHashCode();
    }

    private sealed class ControlDirectiveModel : IEquatable<ControlDirectiveModel>
    {
        public string Name = "";
        public int KindInt;
        public string[] Aliases = Array.Empty<string>();
        public bool IsTopLevel;
        public bool HasScriptTail;
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";

        public bool Equals(ControlDirectiveModel? other)
        {
            if (other is null) return false;
            return Name == other.Name &&
                   KindInt == other.KindInt &&
                   IsTopLevel == other.IsTopLevel &&
                   HasScriptTail == other.HasScriptTail &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   Aliases.SequenceEqual(other.Aliases);
        }

        public override bool Equals(object? obj) => Equals(obj as ControlDirectiveModel);
        public override int GetHashCode() => Name.GetHashCode();
    }

    private sealed class MetaKeyModel : IEquatable<MetaKeyModel>
    {
        public string Name = "";
        public string CanonicalKey = "";
        public int TargetsInt = 1;
        public int DialogueValue;
        public bool ValueIsExpression = true;
        public bool InterpolateStringValue;
        public bool IncludeInChoiceCompletions = true;
        public string Detail = "";
        public string Documentation = "";
        public string Snippet = "";

        public bool Equals(MetaKeyModel? other)
        {
            if (other is null) return false;
            return Name == other.Name &&
                   CanonicalKey == other.CanonicalKey &&
                   TargetsInt == other.TargetsInt &&
                   DialogueValue == other.DialogueValue &&
                   ValueIsExpression == other.ValueIsExpression &&
                   InterpolateStringValue == other.InterpolateStringValue &&
                   IncludeInChoiceCompletions == other.IncludeInChoiceCompletions &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as MetaKeyModel);
        public override int GetHashCode() => Name.GetHashCode();
    }

    private sealed class PacingTagModel : IEquatable<PacingTagModel>
    {
        public string Label = "";
        public string RegexPattern = "";
        public int Effect;
        public string InsertText = "";
        public bool IsSnippet;
        public bool IncludeInCompletions = true;
        public string Detail = "";
        public string Documentation = "";

        public bool Equals(PacingTagModel? other)
        {
            if (other is null) return false;
            return Label == other.Label &&
                   RegexPattern == other.RegexPattern &&
                   Effect == other.Effect &&
                   InsertText == other.InsertText &&
                   IsSnippet == other.IsSnippet &&
                   IncludeInCompletions == other.IncludeInCompletions &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation;
        }

        public override bool Equals(object? obj) => Equals(obj as PacingTagModel);
        public override int GetHashCode() => Label.GetHashCode();
    }

    private sealed class LibraryTargetModel : IEquatable<LibraryTargetModel>
    {
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public string TypeKeyword = "class";
        public bool IsStaticClass;
        public bool IsBuiltIn;
        public bool SchemaOnly;
        public bool HasOtherBindingAttribute;
        public bool HasLuaCSharp;
        public bool HasBackendAbstractions;
        public ControlDirectiveModel[] ControlDirectives = Array.Empty<ControlDirectiveModel>();
        public CommandModel[] Commands = Array.Empty<CommandModel>();
        public MetaKeyModel[] MetaKeys = Array.Empty<MetaKeyModel>();
        public PacingTagModel[] PacingTags = Array.Empty<PacingTagModel>();

        public bool Equals(LibraryTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   ClassName == other.ClassName &&
                   Modifiers == other.Modifiers &&
                   TypeKeyword == other.TypeKeyword &&
                   IsStaticClass == other.IsStaticClass &&
                   IsBuiltIn == other.IsBuiltIn &&
                   SchemaOnly == other.SchemaOnly &&
                   HasOtherBindingAttribute == other.HasOtherBindingAttribute &&
                   HasLuaCSharp == other.HasLuaCSharp &&
                   HasBackendAbstractions == other.HasBackendAbstractions &&
                   ControlDirectives.SequenceEqual(other.ControlDirectives) &&
                   Commands.SequenceEqual(other.Commands) &&
                   MetaKeys.SequenceEqual(other.MetaKeys) &&
                   PacingTags.SequenceEqual(other.PacingTags);
        }

        public override bool Equals(object? obj) => Equals(obj as LibraryTargetModel);
        public override int GetHashCode() => (Namespace.GetHashCode() * 397) ^ ClassName.GetHashCode();
    }

    // =========================================================================
    // 1. Extract [EraKojoHook]
    // =========================================================================

    private static HookTargetModel? ExtractHookTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not TypeDeclarationSyntax typeDecl) return null;
        if (typeSym.IsValueType || typeSym.IsGenericType || typeSym.ContainingType is not null) return null;
        if (!typeDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))) return null;

        var attr = ctx.Attributes.FirstOrDefault();
        if (attr is null) return null;

        string? explicitDirective = null;
        if (attr.ConstructorArguments.Length > 0 &&
            attr.ConstructorArguments[0].Value is string ds &&
            !string.IsNullOrWhiteSpace(ds))
        {
            explicitDirective = ds!.Trim();
        }

        string? explicitCanonical = null;
        bool isBuiltIn = false;
        string? defaultContextType = null;
        bool includeInKojoCompletions = true;
        bool includeInScriptDecorators = true;
        string? detail = null;
        string? docText = null;
        string? snippetWithoutAt = null;
        string? scriptSnippet = null;
        var aliases = new List<string>();

        foreach (var na in attr.NamedArguments)
        {
            switch (na.Key)
            {
                case "CanonicalName" when na.Value.Value is string cn && !string.IsNullOrWhiteSpace(cn):
                    explicitCanonical = cn;
                    break;
                case "BuiltIn" when na.Value.Value is bool bi:
                    isBuiltIn = bi;
                    break;
                case "DefaultContextTypeName" when na.Value.Value is string ctxName && !string.IsNullOrWhiteSpace(ctxName):
                    defaultContextType = ctxName;
                    break;
                case "IncludeInKojoCompletions" when na.Value.Value is bool kc:
                    includeInKojoCompletions = kc;
                    break;
                case "IncludeInScriptDecorators" when na.Value.Value is bool sd:
                    includeInScriptDecorators = sd;
                    break;
                case "Detail" when na.Value.Value is string dt:
                    detail = dt;
                    break;
                case "Documentation" when na.Value.Value is string dc:
                    docText = dc;
                    break;
                case "SnippetWithoutAt" when na.Value.Value is string sw:
                    snippetWithoutAt = sw;
                    break;
                case "ScriptDecoratorSnippet" when na.Value.Value is string ss:
                    scriptSnippet = ss;
                    break;
                case "Aliases" when !na.Value.IsNull && na.Value.Kind == TypedConstantKind.Array:
                    foreach (var item in na.Value.Values)
                    {
                        if (item.Value is string a && !string.IsNullOrWhiteSpace(a)) aliases.Add(a);
                    }
                    break;
            }
        }

        string canonicalName = explicitCanonical ?? DeriveHookCanonicalName(typeSym.Name);
        string directiveName = explicitDirective ?? ToUpperSnakeCase(canonicalName);
        string xmlSummary = ExtractXmlSummary(typeSym) ?? "";

        var parameters = new List<HookParamModel>();
        foreach (var prop in HookProperties(typeSym))
        {
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public) continue;
            if (HasAttribute(prop, EraIgnoreAttr)) continue;
            if (prop.Name == "EqualityContract") continue;

            var paramAttr = GetAttribute(prop, EraKojoHookParamAttr);
            var nameAttr = GetAttribute(prop, EraNameAttr);

            string? pDirective = null;
            string? pCanonical = null;
            int posIndex = -1;
            string? pDetail = null;
            string? pDoc = null;
            string? pSnippet = null;

            if (paramAttr is not null)
            {
                if (paramAttr.ConstructorArguments.Length > 0 &&
                    paramAttr.ConstructorArguments[0].Value is string dk &&
                    !string.IsNullOrWhiteSpace(dk))
                {
                    pDirective = dk;
                }

                foreach (var na in paramAttr.NamedArguments)
                {
                    switch (na.Key)
                    {
                        case "CanonicalKey" when na.Value.Value is string ck && !string.IsNullOrWhiteSpace(ck):
                            pCanonical = ck;
                            break;
                        case "PositionalIndex" when na.Value.Value is int pi:
                            posIndex = pi;
                            break;
                        case "Detail" when na.Value.Value is string pd:
                            pDetail = pd;
                            break;
                        case "Documentation" when na.Value.Value is string pdc:
                            pDoc = pdc;
                            break;
                        case "Snippet" when na.Value.Value is string ps:
                            pSnippet = ps;
                            break;
                    }
                }
            }

            if (pCanonical is null &&
                nameAttr is not null &&
                nameAttr.ConstructorArguments.Length > 0 &&
                nameAttr.ConstructorArguments[0].Value is string en &&
                !string.IsNullOrWhiteSpace(en))
            {
                pCanonical = en;
            }

            string canonicalKey = pCanonical ?? ToSnakeCase(prop.Name);
            string directiveKey = pDirective ?? canonicalKey.ToUpperInvariant();
            string propSummary = ExtractXmlSummary(prop) ?? "";
            ClassifyHookPropertyType(prop.Type, out var propKind, out string eraTypeExpr);

            string finalDetail = !string.IsNullOrWhiteSpace(pDetail)
                ? pDetail!
                : (!string.IsNullOrWhiteSpace(propSummary) ? propSummary : $"口上特性参数 {directiveKey}");
            string finalDoc = !string.IsNullOrWhiteSpace(pDoc)
                ? pDoc!
                : $"【.erk 特性参数】{finalDetail}";
            string finalSnippet = !string.IsNullOrWhiteSpace(pSnippet)
                ? pSnippet!
                : BuildDefaultHookParamSnippet(directiveKey, propKind);

            parameters.Add(new HookParamModel
            {
                CsName = prop.Name,
                CsType = prop.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                DirectiveKey = directiveKey,
                CanonicalKey = canonicalKey,
                EraTypeExpr = eraTypeExpr,
                PropKind = propKind,
                PositionalIndex = posIndex,
                Optional = posIndex < 0 || prop.Type.NullableAnnotation == NullableAnnotation.Annotated,
                HasSetter = prop.SetMethod is not null && !prop.SetMethod.IsInitOnly && prop.SetMethod.DeclaredAccessibility == Accessibility.Public,
                Detail = finalDetail,
                Documentation = finalDoc,
                Snippet = finalSnippet,
            });
        }

        string resolvedDetail = !string.IsNullOrWhiteSpace(detail)
            ? detail!
            : (!string.IsNullOrWhiteSpace(xmlSummary) ? xmlSummary : $"口上钩子特性 @{directiveName}");
        string resolvedSnippet = !string.IsNullOrWhiteSpace(snippetWithoutAt)
            ? snippetWithoutAt!
            : BuildDefaultHookKojoSnippet(directiveName, parameters);
        string resolvedScriptSnippet = !string.IsNullOrWhiteSpace(scriptSnippet)
            ? scriptSnippet!
            : BuildDefaultHookScriptSnippet(canonicalName, parameters);
        string resolvedDoc = !string.IsNullOrWhiteSpace(docText)
            ? docText!
            : $"【.erk】{resolvedDetail}（规范钩子名 `{canonicalName}`）。";

        bool hasParameterlessCtor = !typeSym.IsStatic &&
                                    !typeSym.IsAbstract &&
                                    (typeSym.InstanceConstructors.Length == 0 ||
                                     typeSym.InstanceConstructors.Any(c =>
                                         c.Parameters.Length == 0 &&
                                         c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal));

        return new HookTargetModel
        {
            Namespace = typeSym.ContainingNamespace.IsGlobalNamespace ? "" : typeSym.ContainingNamespace.ToDisplayString(),
            ClassName = typeSym.Name,
            Modifiers = ExtractTypeModifiers(typeSym, typeDecl),
            TypeKeyword = typeSym.IsRecord ? "record" : "class",
            IsStaticClass = typeSym.IsStatic,
            HasParameterlessCtor = hasParameterlessCtor,
            DirectiveName = directiveName,
            CanonicalName = canonicalName,
            Aliases = aliases.ToArray(),
            IsBuiltIn = isBuiltIn,
            DefaultContextTypeName = defaultContextType,
            IncludeInKojoCompletions = includeInKojoCompletions,
            IncludeInScriptDecorators = includeInScriptDecorators,
            Detail = resolvedDetail,
            Documentation = resolvedDoc,
            SnippetWithoutAt = resolvedSnippet,
            ScriptDecoratorSnippet = resolvedScriptSnippet,
            Parameters = parameters.ToArray(),
        };
    }

    // =========================================================================
    // 2. Extract [EraKojoLibrary]
    // =========================================================================

    private static LibraryTargetModel? ExtractLibraryTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSym) return null;
        if (ctx.TargetNode is not TypeDeclarationSyntax typeDecl) return null;
        if (typeSym.IsValueType || typeSym.IsGenericType || typeSym.ContainingType is not null) return null;
        if (!typeDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))) return null;

        var libAttr = ctx.Attributes.FirstOrDefault();
        if (libAttr is null) return null;

        bool isBuiltIn = false;
        bool schemaOnly = false;
        foreach (var na in libAttr.NamedArguments)
        {
            if (na.Key == "BuiltIn" && na.Value.Value is bool bi) isBuiltIn = bi;
            else if (na.Key == "SchemaOnly" && na.Value.Value is bool so) schemaOnly = so;
        }

        bool hasOtherBinding = HasAttribute(typeSym, EraModuleAttr) || HasAttribute(typeSym, EraGlobalAttr);
        bool hasLuaCSharp = ctx.SemanticModel.Compilation.GetTypeByMetadataName("Lua.LuaState") is not null;
        bool hasBackend = ctx.SemanticModel.Compilation.GetTypeByMetadataName("EraScript.Runtime.Abstractions.IEraLuaBackend") is not null;

        var controls = new List<ControlDirectiveModel>();
        var metaKeys = new List<MetaKeyModel>();
        var pacingTags = new List<PacingTagModel>();

        foreach (var a in typeSym.GetAttributes())
        {
            string? attrFullName = a.AttributeClass?.ToDisplayString();
            if (attrFullName == EraKojoControlAttr &&
                a.ConstructorArguments.Length >= 2 &&
                a.ConstructorArguments[0].Value is string ctrlName &&
                !string.IsNullOrWhiteSpace(ctrlName) &&
                a.ConstructorArguments[1].Value is int kindInt)
            {
                var ctrl = new ControlDirectiveModel
                {
                    Name = ctrlName,
                    KindInt = kindInt,
                    SnippetWithoutAt = ctrlName,
                };
                var aliasList = new List<string>();
                foreach (var na in a.NamedArguments)
                {
                    switch (na.Key)
                    {
                        case "IsTopLevel" when na.Value.Value is bool tl: ctrl.IsTopLevel = tl; break;
                        case "HasScriptTail" when na.Value.Value is bool st: ctrl.HasScriptTail = st; break;
                        case "Detail" when na.Value.Value is string dt: ctrl.Detail = dt; break;
                        case "Documentation" when na.Value.Value is string dc: ctrl.Documentation = dc; break;
                        case "SnippetWithoutAt" when na.Value.Value is string sw: ctrl.SnippetWithoutAt = sw; break;
                        case "Aliases" when !na.Value.IsNull && na.Value.Kind == TypedConstantKind.Array:
                            foreach (var v in na.Value.Values)
                            {
                                if (v.Value is string s && !string.IsNullOrWhiteSpace(s)) aliasList.Add(s);
                            }
                            break;
                    }
                }

                ctrl.Aliases = aliasList.ToArray();
                if (string.IsNullOrWhiteSpace(ctrl.Documentation) && !string.IsNullOrWhiteSpace(ctrl.Detail))
                {
                    ctrl.Documentation = $"【.erk】{ctrl.Detail}。";
                }

                controls.Add(ctrl);
            }
            else if (attrFullName == EraKojoMetaKeyAttr &&
                     a.ConstructorArguments.Length >= 2 &&
                     a.ConstructorArguments[0].Value is string metaName &&
                     a.ConstructorArguments[1].Value is string canonKey)
            {
                var mk = new MetaKeyModel
                {
                    Name = metaName,
                    CanonicalKey = canonKey,
                    Snippet = $"{metaName}: ${{1:value}}",
                };
                foreach (var na in a.NamedArguments)
                {
                    switch (na.Key)
                    {
                        case "Targets" when na.Value.Value is int ti: mk.TargetsInt = ti; break;
                        case "DialogueValue" when na.Value.Value is int kind: mk.DialogueValue = kind; break;
                        case "ValueIsExpression" when na.Value.Value is bool ve: mk.ValueIsExpression = ve; break;
                        case "InterpolateStringValue" when na.Value.Value is bool iv: mk.InterpolateStringValue = iv; break;
                        case "IncludeInChoiceCompletions" when na.Value.Value is bool ic: mk.IncludeInChoiceCompletions = ic; break;
                        case "Detail" when na.Value.Value is string dt: mk.Detail = dt; break;
                        case "Documentation" when na.Value.Value is string dc: mk.Documentation = dc; break;
                        case "Snippet" when na.Value.Value is string sn: mk.Snippet = sn; break;
                    }
                }

                if (string.IsNullOrWhiteSpace(mk.Documentation) && !string.IsNullOrWhiteSpace(mk.Detail))
                {
                    mk.Documentation = $"【.erk 元数据键】{mk.Detail}。";
                }

                metaKeys.Add(mk);
            }
            else if (attrFullName == EraKojoPacingTagAttr &&
                     a.ConstructorArguments.Length >= 2 &&
                     a.ConstructorArguments[0].Value is string tagLabel &&
                     a.ConstructorArguments[1].Value is string tagRegex)
            {
                string defaultInsert = tagLabel.StartsWith("[", StringComparison.Ordinal) ? tagLabel.Substring(1) : tagLabel;
                var pt = new PacingTagModel
                {
                    Label = tagLabel,
                    RegexPattern = tagRegex,
                    InsertText = defaultInsert,
                };
                foreach (var na in a.NamedArguments)
                {
                    switch (na.Key)
                    {
                        case "InsertText" when na.Value.Value is string it: pt.InsertText = it; break;
                        case "Effect" when na.Value.Value is int effect: pt.Effect = effect; break;
                        case "IsSnippet" when na.Value.Value is bool isp: pt.IsSnippet = isp; break;
                        case "IncludeInCompletions" when na.Value.Value is bool ic: pt.IncludeInCompletions = ic; break;
                        case "Detail" when na.Value.Value is string dt: pt.Detail = dt; break;
                        case "Documentation" when na.Value.Value is string dc: pt.Documentation = dc; break;
                    }
                }

                pacingTags.Add(pt);
            }
        }

        var commands = new List<CommandModel>();
        foreach (var member in typeSym.GetMembers())
        {
            if (member is not IMethodSymbol method || !IsExportCandidate(method) ||
                method.Parameters.Any(p => p.RefKind != RefKind.None)) continue;

            var cmdAttr = GetAttribute(method, EraKojoCommandAttr);
            var nameAttr = GetAttribute(method, EraNameAttr);

            string? explicitDirective = null;
            string? explicitFunc = null;
            bool exposeDirective = true;
            bool registerGlobal = true;
            bool isLocalized = false;
            int stageEffect = 0;
            int argumentStyle = 0;
            bool allowInline = false;
            string? detail = null;
            string? docText = null;
            string? snippetWithoutAt = null;
            var aliases = new List<string>();

            if (cmdAttr is not null)
            {
                if (cmdAttr.ConstructorArguments.Length > 0 &&
                    cmdAttr.ConstructorArguments[0].Value is string dn &&
                    !string.IsNullOrWhiteSpace(dn))
                {
                    explicitDirective = dn;
                }

                foreach (var na in cmdAttr.NamedArguments)
                {
                    switch (na.Key)
                    {
                        case "FunctionName" when na.Value.Value is string fn && !string.IsNullOrWhiteSpace(fn):
                            explicitFunc = fn;
                            break;
                        case "ExposeDirective" when na.Value.Value is bool ed:
                            exposeDirective = ed;
                            break;
                        case "RegisterGlobal" when na.Value.Value is bool rg:
                            registerGlobal = rg;
                            break;
                        case "Localized" when na.Value.Value is bool loc:
                            isLocalized = loc;
                            break;
                        case "AllowInline" when na.Value.Value is bool inline:
                            allowInline = inline;
                            break;
                        case "ArgumentStyle" when na.Value.Value is int style:
                            argumentStyle = style;
                            break;
                        case "StageEffect" when na.Value.Value is int se:
                            stageEffect = se;
                            break;
                        case "Detail" when na.Value.Value is string dt:
                            detail = dt;
                            break;
                        case "Documentation" when na.Value.Value is string dc:
                            docText = dc;
                            break;
                        case "SnippetWithoutAt" when na.Value.Value is string sw:
                            snippetWithoutAt = sw;
                            break;
                        case "Aliases" when !na.Value.IsNull && na.Value.Kind == TypedConstantKind.Array:
                            foreach (var v in na.Value.Values)
                            {
                                if (v.Value is string s && !string.IsNullOrWhiteSpace(s)) aliases.Add(s);
                            }
                            break;
                    }
                }
            }

            if (explicitFunc is null &&
                nameAttr is not null &&
                nameAttr.ConstructorArguments.Length > 0 &&
                nameAttr.ConstructorArguments[0].Value is string en &&
                !string.IsNullOrWhiteSpace(en))
            {
                explicitFunc = en;
            }

            string funcName = explicitFunc ?? ToEraMethodName(method.Name);
            string? directiveName = exposeDirective
                ? (explicitDirective ?? funcName.ToUpperInvariant())
                : null;

            var binding = AnalyzeMethod(method, funcName);
            string xmlSummary = ExtractXmlSummary(method) ?? "";
            string resolvedDetail = !string.IsNullOrWhiteSpace(detail)
                ? detail!
                : (!string.IsNullOrWhiteSpace(xmlSummary) ? xmlSummary : $"演出命令 {funcName}");
            string resolvedDoc = !string.IsNullOrWhiteSpace(docText)
                ? docText!
                : resolvedDetail;
            string resolvedSnippet = !string.IsNullOrWhiteSpace(snippetWithoutAt)
                ? snippetWithoutAt!
                : (directiveName is not null ? BuildDefaultCommandSnippet(directiveName, binding.Parameters, literal: argumentStyle != 0) : "");

            commands.Add(new CommandModel
            {
                CsName = method.Name,
                FunctionName = funcName,
                DirectiveName = directiveName,
                Aliases = aliases.ToArray(),
                ExposeDirective = exposeDirective,
                RegisterGlobal = registerGlobal,
                IsLocalized = isLocalized,
                StageEffectInt = stageEffect,
                ArgumentStyle = argumentStyle,
                AllowInline = allowInline,
                Binding = binding,
                Detail = resolvedDetail,
                Documentation = resolvedDoc,
                SnippetWithoutAt = resolvedSnippet,
            });
        }

        return new LibraryTargetModel
        {
            Namespace = typeSym.ContainingNamespace.IsGlobalNamespace ? "" : typeSym.ContainingNamespace.ToDisplayString(),
            ClassName = typeSym.Name,
            Modifiers = ExtractTypeModifiers(typeSym, typeDecl),
            TypeKeyword = typeSym.IsRecord ? "record" : "class",
            IsStaticClass = typeSym.IsStatic,
            IsBuiltIn = isBuiltIn,
            SchemaOnly = schemaOnly,
            HasOtherBindingAttribute = hasOtherBinding,
            HasLuaCSharp = hasLuaCSharp,
            HasBackendAbstractions = hasBackend,
            ControlDirectives = controls.ToArray(),
            Commands = commands.ToArray(),
            MetaKeys = metaKeys.ToArray(),
            PacingTags = pacingTags.ToArray(),
        };
    }

    // =========================================================================
    // 3. Emit [EraKojoHook]
    // =========================================================================

    private static void EmitHookTarget(SourceProductionContext spc, HookTargetModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.AppendLine($"namespace {model.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"{model.Modifiers} {model.TypeKeyword} {model.ClassName}");
        sb.AppendLine("{");
        sb.AppendLine("    private static global::EraScript.Kojo.EraKojoHookDescriptor? __hookDescriptor;");
        sb.AppendLine();
        sb.AppendLine("    public static global::EraScript.Kojo.EraKojoHookDescriptor HookDescriptor => __hookDescriptor ??= CreateHookDescriptor();");
        sb.AppendLine();
        sb.AppendLine("    private static global::EraScript.Kojo.EraKojoHookDescriptor CreateHookDescriptor()");
        sb.AppendLine("    {");
        sb.AppendLine("        var parameters = new global::EraScript.Kojo.EraKojoHookParamDescriptor[]");
        sb.AppendLine("        {");
        foreach (var p in model.Parameters)
        {
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoHookParamDescriptor({Lit(p.DirectiveKey)}, {Lit(p.CanonicalKey)}, {p.EraTypeExpr}, {p.PositionalIndex}, {BoolLit(p.Optional)}, {Lit(p.Detail)}, {Lit(p.Documentation)}, {Lit(p.Snippet)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine("        var sigParams = new (string Name, global::EraScript.Semantics.EraType Type, bool Optional)[]");
        sb.AppendLine("        {");
        foreach (var p in model.Parameters)
        {
            sb.AppendLine($"            ({Lit(p.DirectiveKey)}, {p.EraTypeExpr}, {BoolLit(p.Optional)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine("        var signature = new global::EraScript.Semantics.FunctionType(sigParams, global::EraScript.Semantics.EraType.Void);");
        string aliasesExpr = model.Aliases.Length == 0
            ? "global::System.Array.Empty<string>()"
            : $"new string[] {{ {string.Join(", ", model.Aliases.Select(Lit))} }}";
        string ctxExpr = model.DefaultContextTypeName is null ? "null" : Lit(model.DefaultContextTypeName);
        sb.AppendLine($"        return new global::EraScript.Kojo.EraKojoHookDescriptor({Lit(model.DirectiveName)}, {Lit(model.CanonicalName)}, {aliasesExpr}, {BoolLit(model.IsBuiltIn)}, {ctxExpr}, {BoolLit(model.IncludeInKojoCompletions)}, {BoolLit(model.IncludeInScriptDecorators)}, signature, {Lit(model.Detail)}, {Lit(model.Documentation)}, {Lit(model.SnippetWithoutAt)}, {Lit(model.ScriptDecoratorSnippet)}, parameters);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");
        sb.AppendLine("        catalog.RegisterKojoHook(HookDescriptor);");
        sb.AppendLine("    }");

        if (!model.IsStaticClass && model.HasParameterlessCtor)
        {
            sb.AppendLine();
            sb.AppendLine($"    public static {model.ClassName} FromAttribute(global::EraScript.Ast.EraAttribute attr)");
            sb.AppendLine("    {");
            sb.AppendLine($"        var target = new {model.ClassName}();");
            sb.AppendLine("        target.ApplyAttribute(attr);");
            sb.AppendLine("        return target;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    public void ApplyAttribute(global::EraScript.Ast.EraAttribute attr)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (attr is null) return;");
            sb.AppendLine("        int _posIdx = 0;");
            sb.AppendLine("        for (int _i = 0; _i < attr.Arguments.Count; _i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            var _arg = attr.Arguments[_i];");
            sb.AppendLine("            if (_arg.Name is null)");
            sb.AppendLine("            {");
            var posProps = model.Parameters.Where(p => p.PositionalIndex >= 0 && p.HasSetter).ToList();
            if (posProps.Count > 0)
            {
                sb.AppendLine("                switch (_posIdx)");
                sb.AppendLine("                {");
                foreach (var p in posProps)
                {
                    sb.AppendLine($"                    case {p.PositionalIndex}:");
                    EmitHookPropAssign(sb, p, "_arg.Value", "                        ");
                    sb.AppendLine("                        break;");
                }
                sb.AppendLine("                }");
            }
            sb.AppendLine("                _posIdx++;");
            sb.AppendLine("                continue;");
            sb.AppendLine("            }");
            sb.AppendLine();
            var namedProps = model.Parameters.Where(p => p.HasSetter).ToList();
            if (namedProps.Count > 0)
            {
                sb.AppendLine("            switch (_arg.Name)");
                sb.AppendLine("            {");
                foreach (var p in namedProps)
                {
                    if (p.DirectiveKey == p.CanonicalKey)
                    {
                        sb.AppendLine($"                case {Lit(p.CanonicalKey)}:");
                    }
                    else
                    {
                        sb.AppendLine($"                case {Lit(p.CanonicalKey)}:");
                        sb.AppendLine($"                case {Lit(p.DirectiveKey)}:");
                    }
                    EmitHookPropAssign(sb, p, "_arg.Value", "                    ");
                    sb.AppendLine("                    break;");
                }
                sb.AppendLine("            }");
            }
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");

        string hint = string.IsNullOrEmpty(model.Namespace)
            ? $"{model.ClassName}.EraKojoHook.g.cs"
            : $"{model.Namespace}.{model.ClassName}.EraKojoHook.g.cs";
        spc.AddSource(hint, sb.ToString());
    }

    private static void EmitHookPropAssign(StringBuilder sb, HookParamModel p, string valExpr, string indent)
    {
        switch (p.PropKind)
        {
            case HookPropKind.StringArray:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadList<string>({valExpr}, global::EraScript.Config.EraConfigAstReader.TryReadString, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName}.ToArray();");
                break;
            case HookPropKind.String:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadString({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.Int:
            case HookPropKind.NullableInt:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadInt({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.Long:
            case HookPropKind.NullableLong:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadLong({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.Double:
            case HookPropKind.NullableDouble:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadDouble({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.Bool:
            case HookPropKind.NullableBool:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadBool({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.Enum:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadEnum<{p.CsType}>({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
            case HookPropKind.ScalarObject:
                sb.AppendLine($"{indent}if (global::EraScript.Config.EraConfigAstReader.TryReadScalarObject({valExpr}, out var _v_{p.CsName})) this.{p.CsName} = _v_{p.CsName};");
                break;
        }
    }

    // =========================================================================
    // 4. Emit [EraKojoLibrary]
    // =========================================================================

    private static void EmitLibraryTarget(SourceProductionContext spc, LibraryTargetModel model)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.AppendLine($"namespace {model.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"{model.Modifiers} {model.TypeKeyword} {model.ClassName}");
        sb.AppendLine("{");
        sb.AppendLine("    private static global::EraScript.Kojo.EraKojoLibraryDescriptor? __kojoDescriptor;");
        sb.AppendLine();
        sb.AppendLine("    public static global::EraScript.Kojo.EraKojoLibraryDescriptor KojoDescriptor => __kojoDescriptor ??= CreateKojoDescriptor();");
        sb.AppendLine();
        sb.AppendLine("    private static global::EraScript.Kojo.EraKojoLibraryDescriptor CreateKojoDescriptor()");
        sb.AppendLine("    {");

        sb.AppendLine("        var controls = new global::EraScript.Kojo.EraKojoControlDirectiveDescriptor[]");
        sb.AppendLine("        {");
        foreach (var c in model.ControlDirectives)
        {
            string aliases = c.Aliases.Length == 0
                ? "global::System.Array.Empty<string>()"
                : $"new string[] {{ {string.Join(", ", c.Aliases.Select(Lit))} }}";
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoControlDirectiveDescriptor({Lit(c.Name)}, (global::EraScript.Attributes.EraKojoDirectiveKind){c.KindInt}, {aliases}, {BoolLit(c.IsTopLevel)}, {BoolLit(c.HasScriptTail)}, {Lit(c.Detail)}, {Lit(c.Documentation)}, {Lit(c.SnippetWithoutAt)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine("        var commands = new global::EraScript.Kojo.EraKojoActionCommandDescriptor[]");
        sb.AppendLine("        {");
        foreach (var cmd in model.Commands)
        {
            string sigExpr = BuildFunctionTypeExpr(cmd.Binding);
            string dirExpr = cmd.DirectiveName is null ? "null" : Lit(cmd.DirectiveName);
            string aliases = cmd.Aliases.Length == 0
                ? "global::System.Array.Empty<string>()"
                : $"new string[] {{ {string.Join(", ", cmd.Aliases.Select(Lit))} }}";
            string syntax = cmd.ArgumentStyle == 0 && !cmd.AllowInline ? "" :
                $" {{ ArgumentStyle = (global::EraScript.Attributes.EraKojoArgumentStyle){cmd.ArgumentStyle}, AllowInline = {BoolLit(cmd.AllowInline)} }}";
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoActionCommandDescriptor({Lit(cmd.FunctionName)}, {dirExpr}, {aliases}, {BoolLit(cmd.ExposeDirective)}, {BoolLit(cmd.RegisterGlobal)}, {BoolLit(cmd.IsLocalized)}, (global::EraScript.Attributes.EraKojoStageEffect){cmd.StageEffectInt}, {sigExpr}, {Lit(cmd.Detail)}, {Lit(cmd.Documentation)}, {Lit(cmd.SnippetWithoutAt)}){syntax},");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine("        var metaKeys = new global::EraScript.Kojo.EraKojoMetaKeyDescriptor[]");
        sb.AppendLine("        {");
        foreach (var mk in model.MetaKeys)
        {
            string initializer = mk.DialogueValue == 0 ? "" :
                $" {{ DialogueValue = (global::EraScript.Attributes.EraKojoLiteralKind){mk.DialogueValue} }}";
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoMetaKeyDescriptor({Lit(mk.Name)}, {Lit(mk.CanonicalKey)}, (global::EraScript.Attributes.EraKojoMetaTarget){mk.TargetsInt}, {BoolLit(mk.ValueIsExpression)}, {BoolLit(mk.InterpolateStringValue)}, {BoolLit(mk.IncludeInChoiceCompletions)}, {Lit(mk.Detail)}, {Lit(mk.Documentation)}, {Lit(mk.Snippet)}){initializer},");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine("        var pacingTags = new global::EraScript.Kojo.EraKojoPacingTagDescriptor[]");
        sb.AppendLine("        {");
        foreach (var pt in model.PacingTags)
        {
            string initializer = pt.Effect == 0 ? "" :
                $" {{ Effect = (global::EraScript.Attributes.EraKojoPacingEffect){pt.Effect} }}";
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoPacingTagDescriptor({Lit(pt.Label)}, {Lit(pt.RegexPattern)}, {Lit(pt.InsertText)}, {BoolLit(pt.IsSnippet)}, {BoolLit(pt.IncludeInCompletions)}, {Lit(pt.Detail)}, {Lit(pt.Documentation)}){initializer},");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine($"        return new global::EraScript.Kojo.EraKojoLibraryDescriptor({BoolLit(model.IsBuiltIn)}, controls, commands, metaKeys, pacingTags);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static void RegisterToCatalog(global::EraScript.Semantics.HostTypeCatalog catalog)");
        sb.AppendLine("    {");
        sb.AppendLine("        catalog.RegisterKojoLibrary(KojoDescriptor);");
        sb.AppendLine("    }");

        if (!model.SchemaOnly && !model.HasOtherBindingAttribute && model.Commands.Length > 0)
        {
            if (model.HasLuaCSharp)
            {
                sb.AppendLine();
                EmitInstallToLua(sb, model);
            }

            if (model.HasBackendAbstractions)
            {
                sb.AppendLine();
                EmitInstallToBackend(sb, model);
            }
        }

        sb.AppendLine("}");

        string hint = string.IsNullOrEmpty(model.Namespace)
            ? $"{model.ClassName}.EraKojoLibrary.g.cs"
            : $"{model.Namespace}.{model.ClassName}.EraKojoLibrary.g.cs";
        spc.AddSource(hint, sb.ToString());
    }

    private static void EmitInstallToLua(StringBuilder sb, LibraryTargetModel model)
    {
        var methods = model.Commands.Select(c => c.Binding).ToArray();
        string staticKw = methods.All(m => m.IsStatic) ? "static " : "";
        sb.AppendLine($"    public {staticKw}void InstallToLua(global::Lua.LuaState state)");
        sb.AppendLine("    {");
        foreach (var m in methods) EmitLuaFunctionAssignment(sb, "state.Environment", m, !m.IsStatic);
        sb.AppendLine("    }");
    }

    private static void EmitInstallToBackend(StringBuilder sb, LibraryTargetModel model)
    {
        var methods = model.Commands.Select(c => c.Binding).Where(m => m.IsBackendAgnostic).ToArray();
        string staticKw = methods.All(m => m.IsStatic) ? "static " : "";
        sb.AppendLine($"    public {staticKw}void InstallToBackend(global::EraScript.Runtime.Abstractions.IEraLuaBackend backend)");
        sb.AppendLine("    {");
        foreach (var m in methods) EmitBackendCallbackRegistration(sb, "", m, true, !m.IsStatic);
        sb.AppendLine("    }");
    }

    private static string Lit(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string BoolLit(bool value) => value ? "true" : "false";

    // 普通基类的其他属性不属于钩子参数，只继承显式标注的字段。派生类同名声明优先。
    private static IEnumerable<IPropertySymbol> HookProperties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? owner = type; owner != null; owner = owner.BaseType)
            foreach (var property in owner.GetMembers().OfType<IPropertySymbol>())
                if (seen.Add(property.Name) && (SymbolEqualityComparer.Default.Equals(type, owner) ||
                    HasAttribute(property, EraKojoHookParamAttr)))
                    yield return property;
    }

    private static void ClassifyHookPropertyType(ITypeSymbol type, out HookPropKind kind, out string eraTypeExpr)
    {
        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_String })
        {
            kind = HookPropKind.StringArray;
            eraTypeExpr = "new global::EraScript.Semantics.ArrayType(global::EraScript.Semantics.EraType.String)";
            return;
        }
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nt)
        {
            var inner = nt.TypeArguments[0];
            switch (inner.SpecialType)
            {
                case SpecialType.System_Int32:
                    kind = HookPropKind.NullableInt;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                    return;
                case SpecialType.System_Int64:
                    kind = HookPropKind.NullableLong;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                    return;
                case SpecialType.System_Double:
                case SpecialType.System_Single:
                    kind = HookPropKind.NullableDouble;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Float";
                    return;
                case SpecialType.System_Boolean:
                    kind = HookPropKind.NullableBool;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Bool";
                    return;
            }
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            kind = HookPropKind.Enum;
            eraTypeExpr = "global::EraScript.Semantics.EraType.String";
            return;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                kind = HookPropKind.String;
                eraTypeExpr = "global::EraScript.Semantics.EraType.String";
                return;
            case SpecialType.System_Int32:
                kind = HookPropKind.Int;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                return;
            case SpecialType.System_Int64:
                kind = HookPropKind.Long;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Int";
                return;
            case SpecialType.System_Double:
            case SpecialType.System_Single:
                kind = HookPropKind.Double;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Float";
                return;
            case SpecialType.System_Boolean:
                kind = HookPropKind.Bool;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Bool";
                return;
            case SpecialType.System_Object:
                kind = HookPropKind.ScalarObject;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Any";
                return;
            default:
                kind = HookPropKind.None;
                eraTypeExpr = "global::EraScript.Semantics.EraType.Any";
                return;
        }
    }

    private static string BuildDefaultHookParamSnippet(string directiveKey, HookPropKind kind) =>
        kind switch
        {
            HookPropKind.Bool or HookPropKind.NullableBool => $"{directiveKey}: ${{1|true,false|}}",
            HookPropKind.Int or HookPropKind.NullableInt or HookPropKind.Long or HookPropKind.NullableLong =>
                directiveKey == "PRIORITY" ? "PRIORITY: ${1:200}" : $"{directiveKey}: ${{1:0}}",
            HookPropKind.Double or HookPropKind.NullableDouble => $"{directiveKey}: ${{1:1.0}}",
            HookPropKind.String => $"{directiveKey}: \"${{1:value}}\"",
            HookPropKind.StringArray => $"{directiveKey}: [\"${{1:value}}\"]",
            _ => $"{directiveKey}: ${{1:value}}",
        };

    private static string BuildDefaultHookKojoSnippet(string directiveName, List<HookParamModel> parameters)
    {
        var pos = parameters.Where(p => p.PositionalIndex >= 0).OrderBy(p => p.PositionalIndex).ToList();
        if (pos.Count > 0)
        {
            var posParts = pos.Select((p, idx) =>
                p.PropKind == HookPropKind.String ? $"\"${{{idx + 1}:{p.CanonicalKey}}}\"" : $"${{{idx + 1}:{p.CanonicalKey}}}");
            return $"{directiveName}({string.Join(", ", posParts)})";
        }

        var named = parameters.Take(2).ToList();
        if (named.Count > 0)
        {
            var namedParts = named.Select((p, idx) =>
                p.PropKind is HookPropKind.Bool or HookPropKind.NullableBool
                    ? $"{p.DirectiveKey}: ${{{idx + 1}:false}}"
                    : p.DirectiveKey == "PRIORITY"
                        ? $"{p.DirectiveKey}: ${{{idx + 1}:200}}"
                        : p.PropKind == HookPropKind.String
                            ? $"{p.DirectiveKey}: \"${{{idx + 1}:value}}\""
                            : $"{p.DirectiveKey}: ${{{idx + 1}:0}}");
            return $"{directiveName}({string.Join(", ", namedParts)})";
        }

        return directiveName;
    }

    private static string BuildDefaultHookScriptSnippet(string canonicalName, List<HookParamModel> parameters)
    {
        var pos = parameters.Where(p => p.PositionalIndex >= 0).OrderBy(p => p.PositionalIndex).ToList();
        if (pos.Count > 0)
        {
            var posParts = pos.Select((p, idx) =>
                p.PropKind == HookPropKind.String ? $"\"${{{idx + 1}:{p.CanonicalKey}}}\"" : $"${{{idx + 1}:{p.CanonicalKey}}}");
            return $"@{canonicalName}({string.Join(", ", posParts)})";
        }

        var named = parameters.Take(2).ToList();
        if (named.Count > 0)
        {
            var namedParts = named.Select((p, idx) =>
                p.PropKind is HookPropKind.Bool or HookPropKind.NullableBool
                    ? $"{p.CanonicalKey}: ${{{idx + 1}:false}}"
                    : p.CanonicalKey == "priority"
                        ? $"{p.CanonicalKey}: ${{{idx + 1}:100}}"
                        : p.PropKind == HookPropKind.String
                            ? $"{p.CanonicalKey}: \"${{{idx + 1}:value}}\""
                            : $"{p.CanonicalKey}: ${{{idx + 1}:0}}");
            return $"@{canonicalName}({string.Join(", ", namedParts)})";
        }

        return $"@{canonicalName}";
    }

    private static string BuildDefaultCommandSnippet(string directiveName, List<ParamModel> parameters, bool literal)
    {
        var visible = parameters.Where(p => !p.IsCancellationToken).ToList();
        if (visible.Count == 0) return directiveName;
        var required = visible.Where(p => !p.HasDefault && !p.IsParams).ToList();
        if (required.Count == 0) required.Add(visible[0]);

        // 正文和名称按原样传入。额外的引号、逗号会成为台词或资源 ID 的一部分。
        var parts = required.Select((p, index) =>
        {
            string placeholder = $"${{{index + 1}:{p.Name}}}";
            return !literal && p.UnderlyingType == "string" ? $"\"{placeholder}\"" : placeholder;
        });
        return directiveName + " " + string.Join(literal ? " " : ", ", parts);
    }

    private static string ToUpperSnakeCase(string name) => ToSnakeCase(name).ToUpperInvariant();

    private static string ExtractTypeModifiers(INamedTypeSymbol sym, TypeDeclarationSyntax decl)
    {
        string access = sym.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            Accessibility.Protected => "protected",
            _ => "internal",
        };

        var parts = new List<string> { access };
        if (sym.IsStatic) parts.Add("static");
        else if (sym.IsSealed && !sym.IsRecord) parts.Add("sealed");
        else if (sym.IsAbstract && !sym.IsStatic) parts.Add("abstract");
        if (decl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword))) parts.Add("partial");
        return string.Join(" ", parts);
    }
}
