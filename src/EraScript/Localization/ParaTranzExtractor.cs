using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using EraScript.Kojo;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Semantics;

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
/// 直接遍历 EraScript AST（结合可选语义类型信息），100% 精准提取配置文本与角色台词为 ParaTranz JSON，
/// 避免把普通宿主模块调用（如 <c>Str.upper("...")</c>）误提为台词，
/// 并自动去重冲突 Key、校验命名占位符 <c>{name}</c> 与句内节奏标签 <c>[-]/[&gt;]/[shake]</c> 的完整性。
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

    private sealed class ExtractContext(
        EraFileKind fileKind,
        string? kojoChara,
        TypeCheckResult? typeInfo,
        HostTypeCatalog? catalog)
    {
        public EraFileKind FileKind { get; } = fileKind;
        public string? KojoChara { get; } = kojoChara;
        public TypeCheckResult? TypeInfo { get; } = typeInfo;
        public HostTypeCatalog? Catalog { get; } = catalog;
        public List<ParaTranzEntry> Entries { get; } = [];
        public List<EraDiagnostic> Diagnostics { get; } = [];
        public Dictionary<string, int> KeyCounts { get; } = new(StringComparer.Ordinal);

        public bool IsLocalizableGlobalFunction(string name) =>
            Catalog is not null
                ? Catalog.LocalizationFunctions.Contains(name)
                : name is "nar" or "toast";

        public string MakeUniqueKey(string baseKey)
        {
            if (!KeyCounts.TryGetValue(baseKey, out int count))
            {
                KeyCounts[baseKey] = 1;
                return baseKey;
            }

            count++;
            KeyCounts[baseKey] = count;
            return $"{baseKey}_{count}";
        }
    }

    public static (IReadOnlyList<ParaTranzEntry> Entries, IReadOnlyList<EraDiagnostic> Diagnostics) Extract(
        EraScriptFile file,
        TypeCheckResult? typeInfo = null,
        HostTypeCatalog? catalog = null)
    {
        string fileStem = Path.GetFileNameWithoutExtension(file.FilePath);
        string? kojoChara = EraFileKindExtensions.InferKojoCharacterKey(file.FilePath);
        string dialoguePrefix = kojoChara is not null ? $"kojo.{kojoChara}.{fileStem}" : fileStem;
        var ctx = new ExtractContext(file.FileKind, kojoChara, typeInfo, catalog);

        foreach (var decl in file.Declarations)
        {
            switch (decl)
            {
                case KojoTextDecl text:
                {
                    string key = ctx.MakeUniqueKey($"{dialoguePrefix}.text.{text.Key}");
                    ctx.Entries.Add(new ParaTranzEntry(key, text.Text, "",
                        $"@TEXT {text.Key} | file: {text.Span.FilePath}:{text.Span.Line}"));
                    ValidateTagsAndPlaceholders(text.Text, text.Span, ctx.Diagnostics);
                    break;
                }
                case ConfigDecl cfg:
                {
                    string keyBase = cfg.Key ?? fileStem;
                    foreach (var entry in cfg.Entries)
                    {
                        if (LocalizableConfigFields.Contains(entry.Key) && entry.Value is StringLiteralExpr str)
                        {
                            string ptKey = ctx.MakeUniqueKey($"{cfg.Kind}.{keyBase}.{entry.Key}");
                            ctx.Entries.Add(new ParaTranzEntry(
                                ptKey,
                                str.Value,
                                "",
                                $"{cfg.Kind}: {keyBase} | field: {entry.Key} | file: {str.Span.FilePath}:{str.Span.Line}"));
                            ValidateTagsAndPlaceholders(str.Value, str.Span, ctx.Diagnostics);
                        }
                        else if (entry.Key == "labels" && entry.Value is ObjectLiteralExpr labelsObj)
                        {
                            foreach (var le in labelsObj.Entries)
                            {
                                if (!le.IsSpread && le.Key is not null && le.Value is StringLiteralExpr lstr)
                                {
                                    string ptKey = ctx.MakeUniqueKey($"{cfg.Kind}.{keyBase}.labels.{le.Key}");
                                    ctx.Entries.Add(new ParaTranzEntry(
                                        ptKey,
                                        lstr.Value,
                                        "",
                                        $"{cfg.Kind}: {keyBase} | field: labels.{le.Key} | file: {lstr.Span.FilePath}:{lstr.Span.Line}"));
                                    ValidateTagsAndPlaceholders(lstr.Value, lstr.Span, ctx.Diagnostics);
                                }
                            }
                        }
                    }

                    foreach (var m in cfg.Methods)
                    {
                        WalkBlock(m.Body, dialoguePrefix, $"{keyBase}.{m.Name}", null, ctx);
                    }

                    break;
                }

                case FunctionDecl fn:
                    WalkBlock(fn.Body, dialoguePrefix, fn.Name, null, ctx);
                    break;

                case TopLevelStmtDecl top:
                    WalkStmt(top.Statement, dialoguePrefix, "top", null, ctx);
                    break;
            }
        }

        return (ctx.Entries, ctx.Diagnostics);
    }

    public static string ToJson(IReadOnlyList<ParaTranzEntry> entries) =>
        JsonSerializer.Serialize(entries, JsonOptions);

    public static IReadOnlyList<ParaTranzEntry> FromJson(string json) =>
        JsonSerializer.Deserialize<List<ParaTranzEntry>>(json, JsonOptions) ?? [];

    private static void WalkBlock(
        BlockStmt block,
        string keyPrefix,
        string funcName,
        string? usingSpeaker,
        ExtractContext ctx)
    {
        string? activeSpeaker = usingSpeaker;
        foreach (var stmt in block.Statements)
        {
            if (stmt is UsingStmt { Target: IdentExpr id })
            {
                activeSpeaker = id.Name;
                continue;
            }

            WalkStmt(stmt, keyPrefix, funcName, activeSpeaker, ctx);
        }
    }

    private static void WalkStmt(
        EraStmt stmt,
        string keyPrefix,
        string funcName,
        string? usingSpeaker,
        ExtractContext ctx)
    {
        switch (stmt)
        {
            case BlockStmt blk:
                WalkBlock(blk, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case IfStmt i:
                WalkStmt(i.ThenBranch, keyPrefix, funcName, usingSpeaker, ctx);
                if (i.ElseBranch is not null) WalkStmt(i.ElseBranch, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case WhileStmt w:
                WalkBlock(w.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case ForOfStmt f:
                WalkBlock(f.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case ForRangeStmt fr:
                WalkBlock(fr.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case LuaForNumericStmt lfn:
                WalkBlock(lfn.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case LuaForInStmt lfi:
                WalkBlock(lfi.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case RepeatUntilStmt rep:
                WalkBlock(rep.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case DeferStmt d:
                WalkStmt(d.Body, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case SwitchStmt sw:
                foreach (var c in sw.Cases)
                {
                    foreach (var cs in c.Statements) WalkStmt(cs, keyPrefix, funcName, usingSpeaker, ctx);
                }

                break;
            case VarDeclStmt v:
                WalkExpr(v.Initializer, keyPrefix, funcName, usingSpeaker, ctx);
                break;
            case ExprStmt e:
                WalkExpr(e.Expression, keyPrefix, funcName, usingSpeaker, ctx);
                break;
        }
    }

    private static void WalkExpr(
        EraExpr expr,
        string keyPrefix,
        string funcName,
        string? usingSpeaker,
        ExtractContext ctx)
    {
        if (expr is CallExpr call)
        {
            // 1. 角色表情直呼：dmg.smile("...") 或模板字符串
            if (call.Callee is MemberExpr { Target: IdentExpr speaker } mem &&
                call.Arguments.Count > 0 &&
                TryExtractTextExpr(call.Arguments[0].Value, out string lineText, out SourceSpan lineSpan) &&
                IsCharacterSpeakerTarget(mem.Target, ctx))
            {
                string resolvedSpeaker = speaker.Name == "self" && ctx.KojoChara is not null ? ctx.KojoChara : speaker.Name;
                string? id = null;
                if (ctx.FileKind == EraFileKind.Kojo && call.Arguments.Count == 2 &&
                    call.Arguments[1].Value is ObjectLiteralExpr opts)
                {
                    resolvedSpeaker = KojoSpeakerGroup.Read(opts) ?? resolvedSpeaker;
                    if (opts.Entries.FirstOrDefault(e => e.Key == "id")?.Value is StringLiteralExpr key)
                        id = key.Value;
                }
                AddDialogueEntry(keyPrefix, funcName, resolvedSpeaker, mem.MemberName, lineText, lineSpan, ctx, id);
                return;
            }

            // 2. 全局演出调用（默认 nar / toast，以及宿主外部注册的本地化文本函数）
            if (call.Callee is IdentExpr fnId && ctx.IsLocalizableGlobalFunction(fnId.Name))
            {
                foreach (var a in call.Arguments)
                {
                    if (TryExtractTextExpr(a.Value, out string narText, out SourceSpan narSpan))
                    {
                        AddDialogueEntry(keyPrefix, funcName, fnId.Name, "default", narText, narSpan, ctx);
                        break;
                    }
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
                            if (kv.Key is "label" or "reason" &&
                                TryExtractTextExpr(kv.Value, out string choiceText, out SourceSpan choiceSpan))
                            {
                                AddDialogueEntry(keyPrefix, funcName, "choice", kv.Key, choiceText, choiceSpan, ctx);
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
                TryExtractTextExpr(call.Arguments[0].Value, out string usingText, out SourceSpan usingSpan) &&
                IsUsingCharacterExpression(exprIdent, ctx))
            {
                string resolvedSpeaker = usingSpeaker == "self" && ctx.KojoChara is not null ? ctx.KojoChara : usingSpeaker;
                AddDialogueEntry(keyPrefix, funcName, resolvedSpeaker, exprIdent.Name, usingText, usingSpan, ctx);
            }
        }
    }

    private static bool TryExtractTextExpr(EraExpr expr, out string text, out SourceSpan span)
    {
        if (expr is StringLiteralExpr s)
        {
            text = s.Value;
            span = s.Span;
            return true;
        }

        if (expr is TemplateStringExpr tpl)
        {
            var sb = new StringBuilder();
            foreach (var part in tpl.Parts)
            {
                if (part.IsExpression)
                {
                    sb.Append('{').Append(part.RawText.Trim()).Append('}');
                }
                else
                {
                    sb.Append(part.RawText);
                }
            }

            text = sb.ToString();
            span = tpl.Span;
            return true;
        }

        text = "";
        span = expr.Span;
        return false;
    }

    private static bool IsCharacterSpeakerTarget(EraExpr target, ExtractContext ctx)
    {
        if (ctx.TypeInfo is null) return true;
        if (!ctx.TypeInfo.ExprTypes.TryGetValue(target, out var rawType)) return ctx.FileKind == EraFileKind.Kojo;

        var unwrapped = rawType.UnwrapNullable();
        if (unwrapped is HostObjectType hostObj) return hostObj.IsCharacter;
        if (unwrapped == EraType.Any) return ctx.FileKind == EraFileKind.Kojo;
        return false;
    }

    private static bool IsUsingCharacterExpression(IdentExpr exprIdent, ExtractContext ctx)
    {
        if (ctx.TypeInfo is null) return true;
        return ctx.TypeInfo.UsingBindings.TryGetValue(exprIdent, out var binding) && binding.IsCharacterExpression;
    }

    private static void AddDialogueEntry(
        string keyPrefix,
        string funcName,
        string speaker,
        string exprName,
        string text,
        SourceSpan span,
        ExtractContext ctx,
        string? dialogueId = null)
    {
        // 显式 ID 跨段落和改稿保持不变。未标记的台词沿用历史哈希键。
        string key = dialogueId is null
            ? ctx.MakeUniqueKey($"{keyPrefix}.{funcName}.{ShortHash($"{speaker}:{exprName}:{text}")}")
            : $"{keyPrefix}.line.{dialogueId}";
        string kojoTag = ctx.KojoChara is not null ? $"kojo: {ctx.KojoChara} | " : "";
        string context = $"{kojoTag}speaker: {speaker} | expr: {exprName} | func: {funcName} | file: {span.FilePath}:{span.Line}";
        ctx.Entries.Add(new ParaTranzEntry(key, text, "", context));
        ValidateTagsAndPlaceholders(text, span, ctx.Diagnostics);
    }

    private static void ValidateTagsAndPlaceholders(string text, SourceSpan span, List<EraDiagnostic> diagnostics)
    {
        int braceDepth = 0;
        int bracketDepth = 0;
        bool braceUnderflow = false;
        bool bracketUnderflow = false;

        foreach (char c in text)
        {
            if (c == '{') braceDepth++;
            else if (c == '}')
            {
                braceDepth--;
                if (braceDepth < 0) braceUnderflow = true;
            }
            else if (c == '[') bracketDepth++;
            else if (c == ']')
            {
                bracketDepth--;
                if (bracketDepth < 0) bracketUnderflow = true;
            }
        }

        if (braceUnderflow || braceDepth != 0)
        {
            diagnostics.Add(new EraDiagnostic("ERA302", DiagnosticSeverity.Warning, "文本中的命名占位符 '{...}' 括号不匹配。", span));
        }

        if (bracketUnderflow || bracketDepth != 0)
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
