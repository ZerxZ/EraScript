using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Kojo;

/// <summary>合说保留首位角色的普通发言调用。附加信息只保存按原文排序的标识符，不持有 VM 对象。</summary>
internal static class KojoSpeakerGroup
{
    internal const string Field = "__erk_speakers";

    internal static ObjectLiteralExpr Attach(ObjectLiteralExpr? options, string speakers, SourceSpan span)
    {
        var entry = new ObjectEntry(false, Field, new StringLiteralExpr(speakers, span), span);
        return new ObjectLiteralExpr([.. options?.Entries ?? [], entry], span);
    }

    internal static string? Read(ObjectLiteralExpr options) =>
        (options.Entries.FirstOrDefault(e => e.Key == Field)?.Value as StringLiteralExpr)?.Value;
}
