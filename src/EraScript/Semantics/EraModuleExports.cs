using EraScript.Ast;

namespace EraScript.Semantics;

/// <summary>
/// 单个 EraScript 模块经静态检查后向外暴露的导出符号表（供跨文件 <c>import { ... } from "..."</c> 精确链接类型与泛型）。
/// </summary>
public sealed class EraModuleExports
{
    public string VirtualPath { get; }
    public IReadOnlyDictionary<string, EraType> Values { get; }
    public IReadOnlyDictionary<string, EraType> NamedTypes { get; }
    public IReadOnlyDictionary<string, ClassDecl> ClassDecls { get; }
    public IReadOnlyDictionary<string, FunctionDecl> FunctionDecls { get; }

    public EraModuleExports(
        string virtualPath,
        IReadOnlyDictionary<string, EraType> values,
        IReadOnlyDictionary<string, EraType> namedTypes,
        IReadOnlyDictionary<string, ClassDecl>? classDecls = null,
        IReadOnlyDictionary<string, FunctionDecl>? functionDecls = null)
    {
        VirtualPath = virtualPath;
        Values = values;
        NamedTypes = namedTypes;
        ClassDecls = classDecls ?? new Dictionary<string, ClassDecl>(StringComparer.Ordinal);
        FunctionDecls = functionDecls ?? new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);
    }

    public static EraModuleExports Empty(string virtualPath) => new(
        virtualPath,
        new Dictionary<string, EraType>(StringComparer.Ordinal),
        new Dictionary<string, EraType>(StringComparer.Ordinal));
}
