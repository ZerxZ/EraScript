using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Semantics;

namespace EraScript.Compilation;

/// <summary>校验与发射必须使用同一份文件默认值及实体继承链。</summary>
internal sealed record ResolvedConfig(
    IReadOnlyList<ConfigEntry> Defaults,
    IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<ConfigEntry>>? Bases,
    IReadOnlyDictionary<(string Kind, string Key), IReadOnlyList<string>>? BaseTags = null);

/// <summary>已完成语义检查的单元。工作台可在发射前发布诊断和导出符号。</summary>
internal sealed record FileAnalysis(
    EraScriptFile File,
    TypeCheckResult Types,
    IReadOnlyList<EraDiagnostic> Diagnostics,
    IReadOnlyList<ParaTranzEntry> Entries,
    ResolvedConfig Config)
{
    internal static bool BlocksEmission(IEnumerable<EraDiagnostic> diagnostics, bool warningsAsErrors) =>
        diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error ||
            (warningsAsErrors && d.Severity == DiagnosticSeverity.Warning));

    public EraCompileResult Emit(EraEmitOptions options, bool warningsAsErrors = false)
    {
        if (BlocksEmission(Diagnostics, warningsAsErrors))
            return new(false, File, "", new EraSourceMap(File.FilePath), Diagnostics, Entries, Types);

        var (lua, map) = LuaEmitter.Emit(File, Types, options, Config.Defaults, Config.Bases);
        return WithOutput(lua, map);
    }

    public EraCompileResult WithOutput(string lua, EraSourceMap map) =>
        new(true, File, lua, map, Diagnostics, Entries, Types);
}
