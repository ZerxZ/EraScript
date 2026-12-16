using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace EraScript.Generators;

/// <summary>
/// <c>.erc</c> Xmake 风格声明式配置块增量源生成器（单点真源）：
/// 扫描 <c>[EraConfig]</c> 标注的 <c>partial class</c> / <c>partial record</c>，零反射生成：
/// <list type="bullet">
///   <item><description><c>ConfigDescriptor</c>（去糖规则表：字段、符号化归一化、数组/字典集合动词、复合动词、单项映射动词与 LSP 元数据）；</description></item>
///   <item><description><c>RegisterToCatalog(HostTypeCatalog)</c>；</description></item>
///   <item><description><c>FromConfigDecl(ConfigDecl, IEnumerable&lt;ConfigEntry&gt;?)</c> 与 <c>ApplyConfigEntries(...)</c>。</description></item>
/// </list>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed partial class EraConfigGenerator : IIncrementalGenerator
{
    private const string EraConfigAttr = "EraScript.Attributes.EraConfigAttribute";
    private const string EraConfigKeyAttr = "EraScript.Attributes.EraConfigKeyAttribute";
    private const string EraConfigFieldAttr = "EraScript.Attributes.EraConfigFieldAttribute";
    private const string EraConfigMapVerbAttr = "EraScript.Attributes.EraConfigMapVerbAttribute";
    private const string EraConfigCompositeVerbAttr = "EraScript.Attributes.EraConfigCompositeVerbAttribute";
    private const string EraIgnoreAttr = "EraScript.Attributes.EraIgnoreAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var targets = context.SyntaxProvider.ForAttributeWithMetadataName(
            EraConfigAttr,
            predicate: static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(targets, static (spc, model) => EmitConfigTarget(spc, model!));
    }
}
