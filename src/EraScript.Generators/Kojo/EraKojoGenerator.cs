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
public sealed partial class EraKojoGenerator : IIncrementalGenerator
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

    private static bool IsSupportedTarget(INamedTypeSymbol type, TypeDeclarationSyntax declaration) =>
        !type.IsValueType && !type.IsGenericType && type.ContainingType is null &&
        declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));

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
