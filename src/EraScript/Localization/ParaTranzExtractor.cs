using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EraScript.Ast;
using EraScript.Diagnostics;

namespace EraScript.Localization;

/// <summary>
/// 标准 ParaTranz JSON 词条模型（与 paratranz.cn 导出/导入格式 100% 兼容）。
/// </summary>
public sealed record ParaTranzEntry(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("original")] string Original,
    [property: JsonPropertyName("translation")] string Translation,
    [property: JsonPropertyName("context")] string Context,
    [property: JsonPropertyName("stage")] int Stage = 0);

/// <summary>
/// 直接遍历 EraScript AST，100% 精准提取配置文本与台词为 ParaTranz JSON，
/// 并自动校验命名占位符 <c>{name}</c> 与句内节奏标签 <c>[-]/[&gt;]/[shake]</c> 的完整性。
/// </summary>
public static class ParaTranzExtractor
{
    private static readonly HashSet<string> LocalizableConfigFields = new(StringComparer.Ordinal)
    {
        "name", "call_name", "nickname", "title", "bio", "desc", "label",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static (IReadOnlyList<ParaTranzEntry> Entries, IReadOnlyList<EraDiagnostic> Diagnostics) Extract(EraScriptFile file)
    {
        var entries = new List<ParaTranzEntry>();
        var diagnostics = new List<EraDiagnostic>();
        string fileStem = Path.GetFileNameWithoutExtension(file.FilePath);

        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case ConfigDecl cfg:
                {
                    string keyBase = cfg.Key ?? fileStem;
                    foreach (var entry in cfg.Entries)
                    {
                        if (LocalizableConfigFields.Contains(entry.Key) && entry.Value is StringLiteralExpr str)
                        {
                            string ptKey = $"{cfg.Kind}.{keyBase}.{entry.Key}";
                            entries.Add(new ParaTranzEntry(
                                ptKey,
                                str.Value,
                                "",
                                $"{cfg.Kind}: {keyBase} | field: {entry.Key} | file: {str.Span.FilePath}:{str.Span.Line}"));
                            ValidateTagsAndPlaceholders(str.Value, str.Span, diagnostics);
                        }
                    }

                    foreach (var m in cfg.Methods)
                    {
                        WalkBlock(m.Body, fileStem, $"{keyBase}.{m.Name}", null, entries, diagnostics);
                    }

                    break;
                }

                case FunctionDecl fn:
                    WalkBlock(fn.Body, fileStem, fn.Name, null, entries, diagnostics);
                    break;

                case TopLevelStmtDecl top:
                    WalkStmt(top.Statement, fileStem, "top", null, entries, diagnostics);
                    break;
            }
        }

        return (entries, diagnostics);
    }

    public static string ToJson(IReadOnlyList<ParaTranzEntry> entries) =>
        JsonSerializer.Serialize(entries, JsonOptions);

    public static IReadOnlyList<ParaTranzEntry> FromJson(string json) =>
        JsonSerializer.Deserialize<List<ParaTranzEntry>>(json, JsonOptions) ?? [];

    private static void WalkBlock(
        BlockStmt block,
        string fileStem,
        string funcName,
        string? usingSpeaker,
        List<ParaTranzEntry> entries,
        List<EraDiagnostic> diagnostics)
    {
        string? activeSpeaker = usingSpeaker;
        foreach (var stmt in block.Statements)
        {
            if (stmt is UsingStmt { Target: IdentExpr id })
            {
                activeSpeaker = id.Name;
                continue;
            }

            WalkStmt(stmt, fileStem, funcName, activeSpeaker, entries, diagnostics);
        }
    }

    private static void WalkStmt(
        EraStmt stmt,
        string fileStem,
        string funcName,
        string? usingSpeaker,
        List<ParaTranzEntry> entries,
        List<EraDiagnostic> diagnostics)
    {
        switch (stmt)
        {
            case BlockStmt blk:
                WalkBlock(blk, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case IfStmt i:
                WalkStmt(i.ThenBranch, fileStem, funcName, usingSpeaker, entries, diagnostics);
                if (i.ElseBranch is not null) WalkStmt(i.ElseBranch, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case WhileStmt w:
                WalkBlock(w.Body, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case ForOfStmt f:
                WalkBlock(f.Body, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case ForRangeStmt fr:
                WalkBlock(fr.Body, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case DeferStmt d:
                WalkStmt(d.Body, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case SwitchStmt sw:
                foreach (var c in sw.Cases)
                {
                    foreach (var cs in c.Statements) WalkStmt(cs, fileStem, funcName, usingSpeaker, entries, diagnostics);
                }

                break;
            case VarDeclStmt v:
                WalkExpr(v.Initializer, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
            case ExprStmt e:
                WalkExpr(e.Expression, fileStem, funcName, usingSpeaker, entries, diagnostics);
                break;
        }
    }

    private static void WalkExpr(
        EraExpr expr,
        string fileStem,
        string funcName,
        string? usingSpeaker,
        List<ParaTranzEntry> entries,
        List<EraDiagnostic> diagnostics)
    {
        if (expr is CallExpr call)
        {
            // 1. 角色表情直呼：dmg.smile("...") 或 using dmg; smile("...")
            if (call.Callee is MemberExpr { Target: IdentExpr speaker } mem &&
                call.Arguments.Count > 0 &&
                call.Arguments[0].Value is StringLiteralExpr line)
            {
                AddDialogueEntry(fileStem, funcName, speaker.Name, mem.MemberName, line, entries, diagnostics);
                return;
            }

            // 2. 全局演出调用：nar / duel_cutin / toast
            if (call.Callee is IdentExpr { Name: "nar" or "duel_cutin" or "toast" } fnId)
            {
                var strArg = call.Arguments.Select(a => a.Value).OfType<StringLiteralExpr>().FirstOrDefault();
                if (strArg is not null)
                {
                    AddDialogueEntry(fileStem, funcName, fnId.Name, "default", strArg, entries, diagnostics);
                }

                return;
            }

            // 3. 选项弹窗 ask([{ id, label, reason }])
            if (call.Callee is IdentExpr { Name: "ask" } &&
                call.Arguments.Count > 0 &&
                call.Arguments[0].Value is ArrayLiteralExpr arr)
            {
                foreach (var elem in arr.Elements)
                {
                    if (elem.Expression is ObjectLiteralExpr obj)
                    {
                        foreach (var kv in obj.Entries)
                        {
                            if (kv.Key is "label" or "reason" && kv.Value is StringLiteralExpr choiceText)
                            {
                                AddDialogueEntry(fileStem, funcName, "choice", kv.Key, choiceText, entries, diagnostics);
                            }
                        }
                    }
                }

                return;
            }

            // 4. using dmg; smile("...") 作用域内直呼表情
            if (call.Callee is IdentExpr exprIdent &&
                usingSpeaker is not null &&
                call.Arguments.Count > 0 &&
                call.Arguments[0].Value is StringLiteralExpr usingLine)
            {
                AddDialogueEntry(fileStem, funcName, usingSpeaker, exprIdent.Name, usingLine, entries, diagnostics);
            }
        }
    }

    private static void AddDialogueEntry(
        string fileStem,
        string funcName,
        string speaker,
        string exprName,
        StringLiteralExpr literal,
        List<ParaTranzEntry> entries,
        List<EraDiagnostic> diagnostics)
    {
        string hash = ShortHash($"{speaker}:{exprName}:{literal.Value}");
        string key = $"{fileStem}.{funcName}.{hash}";
        string context = $"speaker: {speaker} | expr: {exprName} | func: {funcName} | file: {literal.Span.FilePath}:{literal.Span.Line}";
        entries.Add(new ParaTranzEntry(key, literal.Value, "", context));
        ValidateTagsAndPlaceholders(literal.Value, literal.Span, diagnostics);
    }

    private static void ValidateTagsAndPlaceholders(string text, SourceSpan span, List<EraDiagnostic> diagnostics)
    {
        int braceDepth = 0;
        int bracketDepth = 0;

        foreach (char c in text)
        {
            if (c == '{') braceDepth++;
            else if (c == '}') braceDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth--;

            if (braceDepth < 0 || bracketDepth < 0) break;
        }

        if (braceDepth != 0)
        {
            diagnostics.Add(new EraDiagnostic("ERA302", DiagnosticSeverity.Warning, "文本中的命名占位符 '{...}' 括号不匹配。", span));
        }

        if (bracketDepth != 0)
        {
            diagnostics.Add(new EraDiagnostic("ERA303", DiagnosticSeverity.Warning, "文本中的句内演出标签 '[...]' 方括号不匹配。", span));
        }
    }

    private static string ShortHash(string input)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes.AsSpan(0, 3)).ToLowerInvariant();
    }
}
