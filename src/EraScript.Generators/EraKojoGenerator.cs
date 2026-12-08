using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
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

    private static readonly HashSet<string> SkippedMethodNames = new(StringComparer.Ordinal)
    {
        "ToString", "Equals", "GetHashCode", "GetType", "Dispose", "DisposeAsync",
        "Deconstruct", "PrintMembers", "<Clone>$",
        "InstallToLua", "InstallToBackend", "RegisterToCatalog",
    };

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

    private sealed class CmdParamModel : IEquatable<CmdParamModel>
    {
        public string Name = "";
        public string ScriptName = "";
        public string CsType = "";
        public string UnderlyingType = "";
        public bool IsNullable;
        public bool IsCancellationToken;
        public bool IsParams;
        public string ParamsElementType = "";
        public bool HasDefault;
        public string DefaultLiteral = "default!";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public bool IsBackendAgnostic = true;

        public bool Equals(CmdParamModel? other)
        {
            if (other is null) return false;
            return Name == other.Name &&
                   ScriptName == other.ScriptName &&
                   CsType == other.CsType &&
                   UnderlyingType == other.UnderlyingType &&
                   IsNullable == other.IsNullable &&
                   IsCancellationToken == other.IsCancellationToken &&
                   IsParams == other.IsParams &&
                   ParamsElementType == other.ParamsElementType &&
                   HasDefault == other.HasDefault &&
                   DefaultLiteral == other.DefaultLiteral &&
                   EraTypeExpr == other.EraTypeExpr &&
                   IsBackendAgnostic == other.IsBackendAgnostic;
        }

        public override bool Equals(object? obj) => Equals(obj as CmdParamModel);
        public override int GetHashCode() => Name.GetHashCode();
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
        public bool IsStatic;
        public bool IsAsync;
        public bool ReturnsVoid;
        public string EraReturnTypeExpr = "global::EraScript.Semantics.EraType.Void";
        public bool IsBackendAgnostic = true;
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";
        public CmdParamModel[] Parameters = Array.Empty<CmdParamModel>();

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
                   IsStatic == other.IsStatic &&
                   IsAsync == other.IsAsync &&
                   ReturnsVoid == other.ReturnsVoid &&
                   EraReturnTypeExpr == other.EraReturnTypeExpr &&
                   IsBackendAgnostic == other.IsBackendAgnostic &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   Parameters.SequenceEqual(other.Parameters);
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
        if (typeSym.IsValueType) return null;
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
        string xmlSummary = ExtractXmlSummary(typeSym);

        var parameters = new List<HookParamModel>();
        foreach (var member in typeSym.GetMembers())
        {
            if (member is not IPropertySymbol prop) continue;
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
            string propSummary = ExtractXmlSummary(prop);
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
        if (typeSym.IsValueType) return null;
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
            if (member is not IMethodSymbol method) continue;
            if (method.MethodKind != MethodKind.Ordinary) continue;
            if (method.DeclaredAccessibility != Accessibility.Public) continue;
            if (method.IsGenericMethod || SkippedMethodNames.Contains(method.Name)) continue;
            if (HasAttribute(method, EraIgnoreAttr)) continue;

            var cmdAttr = GetAttribute(method, EraKojoCommandAttr);
            var nameAttr = GetAttribute(method, EraNameAttr);

            string? explicitDirective = null;
            string? explicitFunc = null;
            bool exposeDirective = true;
            bool registerGlobal = true;
            bool isLocalized = false;
            int stageEffect = 0;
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

            string rawMethodName = method.Name;
            if (rawMethodName.EndsWith("Async", StringComparison.Ordinal) && rawMethodName.Length > 5)
            {
                rawMethodName = rawMethodName.Substring(0, rawMethodName.Length - 5);
            }

            string funcName = explicitFunc ?? ToSnakeCase(rawMethodName);
            string? directiveName = exposeDirective
                ? (explicitDirective ?? funcName.ToUpperInvariant())
                : null;

            UnwrapReturnType(method.ReturnType, out bool isAsync, out bool returnsVoid, out string eraRetExpr, out bool retAgnostic);

            var paramModels = new List<CmdParamModel>();
            bool allParamsAgnostic = retAgnostic;
            foreach (var p in method.Parameters)
            {
                var pm = BuildCmdParamModel(p);
                if (!pm.IsBackendAgnostic) allParamsAgnostic = false;
                paramModels.Add(pm);
            }

            string xmlSummary = ExtractXmlSummary(method);
            string resolvedDetail = !string.IsNullOrWhiteSpace(detail)
                ? detail!
                : (!string.IsNullOrWhiteSpace(xmlSummary) ? xmlSummary : $"演出命令 {funcName}");
            string resolvedDoc = !string.IsNullOrWhiteSpace(docText)
                ? docText!
                : resolvedDetail;
            string resolvedSnippet = !string.IsNullOrWhiteSpace(snippetWithoutAt)
                ? snippetWithoutAt!
                : (directiveName is not null ? BuildDefaultCommandSnippet(directiveName, paramModels) : "");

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
                IsStatic = method.IsStatic,
                IsAsync = isAsync,
                ReturnsVoid = returnsVoid,
                EraReturnTypeExpr = eraRetExpr,
                IsBackendAgnostic = allParamsAgnostic,
                Detail = resolvedDetail,
                Documentation = resolvedDoc,
                SnippetWithoutAt = resolvedSnippet,
                Parameters = paramModels.ToArray(),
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
            var scriptParams = cmd.Parameters.Where(p => !p.IsCancellationToken).ToArray();
            string sigParams = scriptParams.Length == 0
                ? "global::System.Array.Empty<(string, global::EraScript.Semantics.EraType, bool)>()"
                : $"new (string, global::EraScript.Semantics.EraType, bool)[] {{ {string.Join(", ", scriptParams.Select(p => $"({Lit(p.ScriptName)}, {p.EraTypeExpr}, {BoolLit(p.HasDefault || p.IsParams)})"))} }}";
            string sigExpr = $"new global::EraScript.Semantics.FunctionType({sigParams}, {cmd.EraReturnTypeExpr})";
            string dirExpr = cmd.DirectiveName is null ? "null" : Lit(cmd.DirectiveName);
            string aliases = cmd.Aliases.Length == 0
                ? "global::System.Array.Empty<string>()"
                : $"new string[] {{ {string.Join(", ", cmd.Aliases.Select(Lit))} }}";
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoActionCommandDescriptor({Lit(cmd.FunctionName)}, {dirExpr}, {aliases}, {BoolLit(cmd.ExposeDirective)}, {BoolLit(cmd.RegisterGlobal)}, {BoolLit(cmd.IsLocalized)}, (global::EraScript.Attributes.EraKojoStageEffect){cmd.StageEffectInt}, {sigExpr}, {Lit(cmd.Detail)}, {Lit(cmd.Documentation)}, {Lit(cmd.SnippetWithoutAt)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine("        var metaKeys = new global::EraScript.Kojo.EraKojoMetaKeyDescriptor[]");
        sb.AppendLine("        {");
        foreach (var mk in model.MetaKeys)
        {
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoMetaKeyDescriptor({Lit(mk.Name)}, {Lit(mk.CanonicalKey)}, (global::EraScript.Attributes.EraKojoMetaTarget){mk.TargetsInt}, {BoolLit(mk.ValueIsExpression)}, {BoolLit(mk.InterpolateStringValue)}, {BoolLit(mk.IncludeInChoiceCompletions)}, {Lit(mk.Detail)}, {Lit(mk.Documentation)}, {Lit(mk.Snippet)}),");
        }
        sb.AppendLine("        };");
        sb.AppendLine();

        sb.AppendLine("        var pacingTags = new global::EraScript.Kojo.EraKojoPacingTagDescriptor[]");
        sb.AppendLine("        {");
        foreach (var pt in model.PacingTags)
        {
            sb.AppendLine($"            new global::EraScript.Kojo.EraKojoPacingTagDescriptor({Lit(pt.Label)}, {Lit(pt.RegexPattern)}, {Lit(pt.InsertText)}, {BoolLit(pt.IsSnippet)}, {BoolLit(pt.IncludeInCompletions)}, {Lit(pt.Detail)}, {Lit(pt.Documentation)}),");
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
        bool allStatic = model.IsStaticClass || model.Commands.All(m => m.IsStatic);
        string staticKw = allStatic ? "static " : "";

        sb.AppendLine($"    public {staticKw}void InstallToLua(global::Lua.LuaState state)");
        sb.AppendLine("    {");
        foreach (var m in model.Commands)
        {
            string asyncKw = m.IsAsync ? "async " : "";
            string ctParam = m.IsAsync || m.Parameters.Any(p => p.IsCancellationToken) ? "ct" : "_";
            sb.AppendLine($"        state.Environment[{Lit(m.FunctionName)}] = new global::Lua.LuaFunction({asyncKw}(ctx, {ctParam}) =>");
            sb.AppendLine("        {");

            var callArgs = new List<string>();
            int luaArgIdx = 0;
            foreach (var p in m.Parameters)
            {
                if (p.IsCancellationToken)
                {
                    callArgs.Add("ct");
                    continue;
                }

                string argVar = $"_a{luaArgIdx}";
                if (p.IsParams)
                {
                    sb.AppendLine($"            int _varCount{luaArgIdx} = ctx.ArgumentCount > {luaArgIdx} ? ctx.ArgumentCount - {luaArgIdx} : 0;");
                    sb.AppendLine($"            var {argVar} = new {p.ParamsElementType}[_varCount{luaArgIdx}];");
                    sb.AppendLine($"            for (int _vi = 0; _vi < _varCount{luaArgIdx}; _vi++)");
                    sb.AppendLine("            {");
                    sb.AppendLine($"                {argVar}[_vi] = {BuildLuaArgReadExpr(p.ParamsElementType, $"{luaArgIdx} + _vi")};");
                    sb.AppendLine("            }");
                    callArgs.Add(argVar);
                    luaArgIdx++;
                    continue;
                }

                string readExpr = BuildLuaArgReadExpr(p.UnderlyingType, luaArgIdx.ToString(CultureInfo.InvariantCulture));
                if (p.HasDefault)
                {
                    sb.AppendLine($"            {p.CsType} {argVar} = ctx.HasArgument({luaArgIdx}) && ctx.GetArgument({luaArgIdx}).Type != global::Lua.LuaValueType.Nil ? {readExpr} : {p.DefaultLiteral};");
                }
                else
                {
                    sb.AppendLine($"            {p.CsType} {argVar} = {readExpr};");
                }

                callArgs.Add(argVar);
                luaArgIdx++;
            }

            string receiver = m.IsStatic ? "" : "this.";
            string invoke = $"{receiver}{m.CsName}({string.Join(", ", callArgs)})";
            if (m.IsAsync)
            {
                if (m.ReturnsVoid)
                {
                    sb.AppendLine($"            await {invoke};");
                    sb.AppendLine("            return ctx.Return();");
                }
                else
                {
                    sb.AppendLine($"            var _res = await {invoke};");
                    sb.AppendLine("            return ctx.Return(_res);");
                }
            }
            else
            {
                if (m.ReturnsVoid)
                {
                    sb.AppendLine($"            {invoke};");
                    sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return());");
                }
                else
                {
                    sb.AppendLine($"            var _res = {invoke};");
                    sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<int>(ctx.Return(_res));");
                }
            }

            sb.AppendLine("        });");
        }
        sb.AppendLine("    }");
    }

    private static void EmitInstallToBackend(StringBuilder sb, LibraryTargetModel model)
    {
        var agnostic = model.Commands.Where(m => m.IsBackendAgnostic).ToList();
        bool allStatic = model.IsStaticClass || agnostic.All(m => m.IsStatic);
        string staticKw = allStatic ? "static " : "";

        sb.AppendLine($"    public {staticKw}void InstallToBackend(global::EraScript.Runtime.Abstractions.IEraLuaBackend backend)");
        sb.AppendLine("    {");
        foreach (var m in agnostic)
        {
            string asyncKw = m.IsAsync ? "async " : "";
            string ctParam = m.IsAsync || m.Parameters.Any(p => p.IsCancellationToken) ? "ct" : "_";
            sb.AppendLine($"        backend.RegisterFunction({Lit(m.FunctionName)}, {asyncKw}(global::System.Object?[] args, global::System.Threading.CancellationToken {ctParam}) =>");
            sb.AppendLine("        {");

            var callArgs = new List<string>();
            int argIdx = 0;
            foreach (var p in m.Parameters)
            {
                if (p.IsCancellationToken)
                {
                    callArgs.Add("ct");
                    continue;
                }

                string argVar = $"_a{argIdx}";
                if (p.IsParams)
                {
                    sb.AppendLine($"            int _varCount{argIdx} = args.Length > {argIdx} ? args.Length - {argIdx} : 0;");
                    sb.AppendLine($"            var {argVar} = new {p.ParamsElementType}[_varCount{argIdx}];");
                    sb.AppendLine($"            for (int _vi = 0; _vi < _varCount{argIdx}; _vi++)");
                    sb.AppendLine("            {");
                    sb.AppendLine($"                {argVar}[_vi] = {BuildBackendValueReadExpr(p.ParamsElementType, $"args[{argIdx} + _vi]")};");
                    sb.AppendLine("            }");
                    callArgs.Add(argVar);
                    argIdx++;
                    continue;
                }

                string readExpr = BuildBackendValueReadExpr(p.UnderlyingType, $"args[{argIdx}]");
                if (p.HasDefault)
                {
                    sb.AppendLine($"            {p.CsType} {argVar} = args.Length > {argIdx} && args[{argIdx}] is not null ? {readExpr} : {p.DefaultLiteral};");
                }
                else
                {
                    sb.AppendLine($"            {p.CsType} {argVar} = {readExpr};");
                }

                callArgs.Add(argVar);
                argIdx++;
            }

            string receiver = m.IsStatic ? "" : "this.";
            string invoke = $"{receiver}{m.CsName}({string.Join(", ", callArgs)})";
            if (m.IsAsync)
            {
                if (m.ReturnsVoid)
                {
                    sb.AppendLine($"            await {invoke};");
                    sb.AppendLine("            return null;");
                }
                else
                {
                    sb.AppendLine($"            return await {invoke};");
                }
            }
            else
            {
                if (m.ReturnsVoid)
                {
                    sb.AppendLine($"            {invoke};");
                    sb.AppendLine("            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>((global::System.Object?)null);");
                }
                else
                {
                    sb.AppendLine($"            return new global::System.Threading.Tasks.ValueTask<global::System.Object?>({invoke});");
                }
            }

            sb.AppendLine("        });");
        }
        sb.AppendLine("    }");
    }

    // =========================================================================
    // 5. Helpers
    // =========================================================================

    private static string Lit(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string BoolLit(bool value) => value ? "true" : "false";

    private static string BuildLuaArgReadExpr(string underlyingType, string indexExpr) =>
        underlyingType switch
        {
            "global::Lua.LuaValue" => $"ctx.GetArgument({indexExpr})",
            "global::Lua.LuaTable" => $"ctx.GetArgument<global::Lua.LuaTable>({indexExpr})",
            "global::Lua.LuaFunction" => $"ctx.GetArgument<global::Lua.LuaFunction>({indexExpr})",
            "int" => $"(int)ctx.GetArgument<double>({indexExpr})",
            "long" => $"(long)ctx.GetArgument<double>({indexExpr})",
            "float" => $"(float)ctx.GetArgument<double>({indexExpr})",
            "double" => $"ctx.GetArgument<double>({indexExpr})",
            "bool" => $"ctx.GetArgument<bool>({indexExpr})",
            "string" => $"ctx.GetArgument<string>({indexExpr})",
            _ => $"ctx.GetArgument<{underlyingType}>({indexExpr})",
        };

    private static string BuildBackendValueReadExpr(string underlyingType, string rawExpr) =>
        underlyingType switch
        {
            "int" => $"global::System.Convert.ToInt32({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "long" => $"global::System.Convert.ToInt64({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "float" => $"global::System.Convert.ToSingle({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "double" => $"global::System.Convert.ToDouble({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "bool" => $"global::System.Convert.ToBoolean({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture)",
            "string" => $"global::System.Convert.ToString({rawExpr}, global::System.Globalization.CultureInfo.InvariantCulture) ?? \"\"",
            _ => $"({underlyingType}){rawExpr}!",
        };

    private static CmdParamModel BuildCmdParamModel(IParameterSymbol p)
    {
        bool isCt = p.Type.ToDisplayString() == "System.Threading.CancellationToken";
        bool isParams = p.IsParams && p.Type is IArrayTypeSymbol;
        string paramsElem = isParams && p.Type is IArrayTypeSymbol arr
            ? arr.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : "";

        ITypeSymbol unwrapped = p.Type;
        bool isNullable = p.Type.NullableAnnotation == NullableAnnotation.Annotated;
        if (p.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nt)
        {
            unwrapped = nt.TypeArguments[0];
            isNullable = true;
        }

        string rawDisplay = unwrapped.ToDisplayString();
        bool agnostic = !rawDisplay.StartsWith("Lua.", StringComparison.Ordinal);

        return new CmdParamModel
        {
            Name = p.Name,
            ScriptName = ToSnakeCase(p.Name),
            CsType = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            UnderlyingType = MapUnderlyingPrimitiveOrFull(unwrapped),
            IsNullable = isNullable,
            IsCancellationToken = isCt,
            IsParams = isParams,
            ParamsElementType = paramsElem,
            HasDefault = p.HasExplicitDefaultValue,
            DefaultLiteral = FormatDefaultValue(p),
            EraTypeExpr = MapToEraTypeExpr(p.Type),
            IsBackendAgnostic = agnostic,
        };
    }

    private static string MapUnderlyingPrimitiveOrFull(ITypeSymbol t) =>
        t.SpecialType switch
        {
            SpecialType.System_Int32 => "int",
            SpecialType.System_Int64 => "long",
            SpecialType.System_Single => "float",
            SpecialType.System_Double => "double",
            SpecialType.System_Boolean => "bool",
            SpecialType.System_String => "string",
            _ => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
        };

    private static void UnwrapReturnType(
        ITypeSymbol ret,
        out bool isAsync,
        out bool returnsVoid,
        out string eraTypeExpr,
        out bool isBackendAgnostic)
    {
        isAsync = false;
        isBackendAgnostic = true;
        ITypeSymbol inner = ret;

        if (ret is INamedTypeSymbol named)
        {
            string metaName = $"{named.ContainingNamespace.ToDisplayString()}.{named.Name}";
            if (metaName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask")
            {
                isAsync = true;
                if (named.TypeArguments.Length == 1)
                {
                    inner = named.TypeArguments[0];
                }
                else
                {
                    returnsVoid = true;
                    eraTypeExpr = "global::EraScript.Semantics.EraType.Void";
                    return;
                }
            }
        }

        returnsVoid = inner.SpecialType == SpecialType.System_Void;
        eraTypeExpr = returnsVoid ? "global::EraScript.Semantics.EraType.Void" : MapToEraTypeExpr(inner);
        if (inner.ToDisplayString().StartsWith("Lua.", StringComparison.Ordinal))
        {
            isBackendAgnostic = false;
        }
    }

    private static string MapToEraTypeExpr(ITypeSymbol type)
    {
        ITypeSymbol unwrapped = type;
        bool nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nt)
        {
            unwrapped = nt.TypeArguments[0];
            nullable = true;
        }

        string baseExpr = unwrapped.SpecialType switch
        {
            SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_Byte => "global::EraScript.Semantics.EraType.Int",
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => "global::EraScript.Semantics.EraType.Float",
            SpecialType.System_Boolean => "global::EraScript.Semantics.EraType.Bool",
            SpecialType.System_String => "global::EraScript.Semantics.EraType.String",
            SpecialType.System_Void => "global::EraScript.Semantics.EraType.Void",
            _ => "global::EraScript.Semantics.EraType.Any",
        };

        if (nullable && baseExpr != "global::EraScript.Semantics.EraType.Any")
        {
            return $"{baseExpr}.MakeNullable()";
        }

        return baseExpr;
    }

    private static void ClassifyHookPropertyType(ITypeSymbol type, out HookPropKind kind, out string eraTypeExpr)
    {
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

    private static string FormatDefaultValue(IParameterSymbol p)
    {
        if (!p.HasExplicitDefaultValue || p.ExplicitDefaultValue is null) return "default!";
        return p.ExplicitDefaultValue switch
        {
            bool b => b ? "true" : "false",
            string s => SymbolDisplay.FormatLiteral(s, true),
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            float f => f.ToString("R", CultureInfo.InvariantCulture) + "f",
            _ => "default!",
        };
    }

    private static string BuildDefaultHookParamSnippet(string directiveKey, HookPropKind kind) =>
        kind switch
        {
            HookPropKind.Bool or HookPropKind.NullableBool => $"{directiveKey}: ${{1|true,false|}}",
            HookPropKind.Int or HookPropKind.NullableInt or HookPropKind.Long or HookPropKind.NullableLong =>
                directiveKey == "PRIORITY" ? "PRIORITY: ${1:200}" : $"{directiveKey}: ${{1:0}}",
            HookPropKind.Double or HookPropKind.NullableDouble => $"{directiveKey}: ${{1:1.0}}",
            HookPropKind.String => $"{directiveKey}: \"${{1:value}}\"",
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

    private static string BuildDefaultCommandSnippet(string directiveName, List<CmdParamModel> parameters)
    {
        var req = parameters.Where(p => !p.IsCancellationToken && !p.HasDefault && !p.IsParams).ToList();
        if (req.Count == 0)
        {
            var firstOpt = parameters.FirstOrDefault(p => !p.IsCancellationToken);
            if (firstOpt is null) return directiveName;
            string ph = firstOpt.UnderlyingType == "string" ? $"\"${{1:{firstOpt.ScriptName}}}\"" : $"${{1:{firstOpt.ScriptName}}}";
            return $"{directiveName} {ph}";
        }

        var parts = req.Select((p, idx) =>
            p.UnderlyingType == "string" ? $"\"${{{idx + 1}:{p.ScriptName}}}\"" : $"${{{idx + 1}:{p.ScriptName}}}");
        return $"{directiveName} {string.Join(", ", parts)}";
    }

    private static string DeriveHookCanonicalName(string className)
    {
        string name = className;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
        {
            name = name.Substring(3);
        }

        if (name.EndsWith("Hook", StringComparison.Ordinal) && name.Length > 4)
        {
            name = name.Substring(0, name.Length - 4);
        }

        return name;
    }

    private static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' &&
                    (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string ToUpperSnakeCase(string name) => ToSnakeCase(name).ToUpperInvariant();

    private static bool HasAttribute(ISymbol symbol, string fullName) =>
        GetAttribute(symbol, fullName) is not null;

    private static AttributeData? GetAttribute(ISymbol symbol, string fullName)
    {
        foreach (var a in symbol.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == fullName) return a;
        }

        return null;
    }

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

    private static string ExtractXmlSummary(ISymbol symbol)
    {
        string? xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return "";
        try
        {
            var doc = XDocument.Parse(xml!);
            var summary = doc.Descendants("summary").FirstOrDefault();
            if (summary is null) return "";
            string text = string.Join(" ", summary.Value
                .Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()));
            return text.Trim();
        }
        catch
        {
            return "";
        }
    }
}
