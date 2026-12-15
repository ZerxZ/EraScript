using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Diagnostics;

namespace EraScript.Localization;

/// <summary>
/// EraScript 支持的多格式本地化导入/导出格式。
/// </summary>
public enum LocalizationFormat
{
    ParaTranzJson,
    GettextPo,
    Csv,
    Tsv,
    GodotCsv,
}

/// <summary>
/// 统一本地化多格式编解码器：除 ParaTranz JSON 外，原生支持 GNU Gettext <c>.po</c>、
/// RFC 4180 <c>.csv</c>、<c>.tsv</c> 及 Godot 4 原生多语言表 <c>GodotCsv</c>，并提供译文占位符/标签一致性校验。
/// </summary>
public static partial class LocalizationCodec
{
    public static string Serialize(
        IReadOnlyList<ParaTranzEntry> entries,
        LocalizationFormat format,
        string sourceLocale = "zh_CN",
        string targetLocale = "en") => format switch
    {
        LocalizationFormat.ParaTranzJson => ParaTranzExtractor.ToJson(entries),
        LocalizationFormat.GettextPo => ToPo(entries, targetLocale),
        LocalizationFormat.Csv => ToCsv(entries),
        LocalizationFormat.Tsv => ToTsv(entries),
        LocalizationFormat.GodotCsv => ToGodotCsv(entries, sourceLocale, targetLocale),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static IReadOnlyList<ParaTranzEntry> Deserialize(string content, LocalizationFormat format) =>
        Deserialize(content, format, strict: false);

    /// <summary>增量比较时启用 strict，避免把损坏的文件解释成空表或缺失的译文。</summary>
    public static IReadOnlyList<ParaTranzEntry> Deserialize(string content, LocalizationFormat format, bool strict) => format switch
    {
        LocalizationFormat.ParaTranzJson when strict && !content.AsSpan().TrimStart().StartsWith("[", StringComparison.Ordinal)
            => throw new InvalidDataException("ParaTranz JSON 需要词条数组。"),
        LocalizationFormat.ParaTranzJson => ParaTranzExtractor.FromJson(content),
        LocalizationFormat.GettextPo => ReadPo(content, strict),
        LocalizationFormat.Csv => FromDelimited(content, ',', strict),
        LocalizationFormat.Tsv => FromDelimited(content, '\t', strict),
        LocalizationFormat.GodotCsv => ReadGodotCsv(content, strict),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static string GetFileExtension(LocalizationFormat format) => format switch
    {
        LocalizationFormat.ParaTranzJson => ".paratranz.json",
        LocalizationFormat.GettextPo => ".po",
        LocalizationFormat.Csv => ".csv",
        LocalizationFormat.Tsv => ".tsv",
        LocalizationFormat.GodotCsv => ".godot.csv",
        _ => ".txt",
    };

    public static bool TryParseFormat(string name, out LocalizationFormat format)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "json" or "paratranz" or "paratranz_json":
                format = LocalizationFormat.ParaTranzJson;
                return true;
            case "po" or "gettext" or "gettext_po":
                format = LocalizationFormat.GettextPo;
                return true;
            case "csv":
                format = LocalizationFormat.Csv;
                return true;
            case "tsv":
                format = LocalizationFormat.Tsv;
                return true;
            case "godot" or "godot_csv":
                format = LocalizationFormat.GodotCsv;
                return true;
            default:
                format = default;
                return false;
        }
    }

    // ==================== GNU Gettext (.po) ====================

    /// <summary>
    /// 导出标准 GNU Gettext <c>.po</c>（兼容 Poedit / Weblate / Crowdin / Godot 4 原生 PO 导入器）。
    /// 使用 <c>msgctxt</c> 精确承载唯一 key，确保不同角色/语境下的相同原文互不冲突。
    /// </summary>
    public static string ToPo(IReadOnlyList<ParaTranzEntry> entries, string language = "zh_CN")
    {
        var sb = new StringBuilder();
        sb.AppendLine("msgid \"\"");
        sb.AppendLine("msgstr \"\"");
        sb.AppendLine("\"Project-Id-Version: EraScript\\n\"");
        sb.AppendLine("\"MIME-Version: 1.0\\n\"");
        sb.AppendLine("\"Content-Type: text/plain; charset=UTF-8\\n\"");
        sb.AppendLine("\"Content-Transfer-Encoding: 8bit\\n\"");
        sb.AppendLine($"\"Language: {EscapePo(language)}\\n\"");
        sb.AppendLine();

        foreach (var e in entries)
        {
            if (!string.IsNullOrWhiteSpace(e.Context))
            {
                foreach (string line in e.Context.Replace("\r\n", "\n").Split('\n'))
                {
                    sb.Append("#. ").AppendLine(line);
                }
            }

            if (e.Stage != 0)
            {
                sb.Append("#, stage-").Append(e.Stage.ToString(CultureInfo.InvariantCulture)).AppendLine();
            }

            sb.Append("msgctxt \"").Append(EscapePo(e.Key)).AppendLine("\"");
            sb.Append("msgid \"").Append(EscapePo(e.Original)).AppendLine("\"");
            sb.Append("msgstr \"").Append(EscapePo(e.Translation)).AppendLine("\"");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static IReadOnlyList<ParaTranzEntry> FromPo(string poContent) => ReadPo(poContent, strict: false);

    private static IReadOnlyList<ParaTranzEntry> ReadPo(string poContent, bool strict)
    {
        var entries = new List<ParaTranzEntry>();
        var contextLines = new List<string>();
        string? msgctxt = null;
        StringBuilder? msgid = null;
        StringBuilder? msgstr = null;
        int stage = 0;
        string? activeField = null;
        bool hasRecord = false;
        int lineNumber = 0;

        string ReadValue(string text)
        {
            if (strict && (text.Length < 2 || text[0] != '"' || text[^1] != '"'))
                throw new InvalidDataException($"PO 第 {lineNumber} 行缺少成对引号。");
            return UnquotePo(text);
        }

        void Flush()
        {
            if (strict && activeField != null && (msgid == null || msgstr == null))
                throw new InvalidDataException($"PO 第 {lineNumber} 行附近缺少 msgid 或 msgstr。");
            if (msgid is not null && msgstr is not null)
            {
                hasRecord = true;
                string id = msgid.ToString();
                string str = msgstr.ToString();
                // 跳过文件头元信息块（msgctxt 为空且 msgid 为空）
                if (!(msgctxt is null && id.Length == 0))
                {
                    entries.Add(new ParaTranzEntry(
                        msgctxt ?? id,
                        id,
                        str,
                        string.Join("\n", contextLines),
                        stage));
                }
            }

            contextLines.Clear();
            msgctxt = null;
            msgid = null;
            msgstr = null;
            stage = 0;
            activeField = null;
        }

        using var reader = new StringReader(poContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.StartsWith("#. ", StringComparison.Ordinal))
            {
                contextLines.Add(line[3..]);
                continue;
            }

            if (line.StartsWith("#, ", StringComparison.Ordinal))
            {
                string flags = line[3..];
                int idx = flags.IndexOf("stage-", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string numPart = flags[(idx + 6)..].Split(',')[0].Trim();
                    if (int.TryParse(numPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int st))
                    {
                        stage = st;
                    }
                }

                continue;
            }

            if (line.StartsWith('#')) continue;

            if (line.StartsWith("msgctxt ", StringComparison.Ordinal))
            {
                if (strict && activeField != null) Flush();
                msgctxt = ReadValue(line[8..].Trim());
                activeField = "msgctxt";
            }
            else if (line.StartsWith("msgid ", StringComparison.Ordinal))
            {
                if (strict && msgid != null) Flush();
                msgid = new StringBuilder(ReadValue(line[6..].Trim()));
                activeField = "msgid";
            }
            else if (line.StartsWith("msgstr ", StringComparison.Ordinal))
            {
                if (strict && (msgid == null || msgstr != null))
                    throw new InvalidDataException($"PO 第 {lineNumber} 行的 msgstr 缺少对应的 msgid。");
                msgstr = new StringBuilder(ReadValue(line[7..].Trim()));
                activeField = "msgstr";
            }
            else if (line.StartsWith('"') && activeField != null)
            {
                string cont = ReadValue(line);
                if (activeField == "msgctxt") msgctxt = (msgctxt ?? "") + cont;
                else if (activeField == "msgid" && msgid is not null) msgid.Append(cont);
                else if (activeField == "msgstr" && msgstr is not null) msgstr.Append(cont);
            }
            else if (strict) throw new InvalidDataException($"PO 第 {lineNumber} 行不是支持的单数词条。");
        }

        Flush();
        if (strict && !hasRecord) throw new InvalidDataException("PO 缺少文件头或有效词条。");
        return entries;
    }

    // ==================== RFC 4180 CSV & TSV ====================

    public static string ToCsv(IReadOnlyList<ParaTranzEntry> entries) =>
        ToDelimited(entries, ',');

    public static IReadOnlyList<ParaTranzEntry> FromCsv(string csvContent) =>
        FromDelimited(csvContent, ',');

    public static string ToTsv(IReadOnlyList<ParaTranzEntry> entries) =>
        ToDelimited(entries, '\t');

    public static IReadOnlyList<ParaTranzEntry> FromTsv(string tsvContent) =>
        FromDelimited(tsvContent, '\t');

    /// <summary>
    /// 导出 Godot 4 原生本地化 CSV（列格式：<c>keys,&lt;sourceLocale&gt;,&lt;targetLocale&gt;</c>），
    /// 可直接拖入 Godot 4.7 工程自动生成 <c>.translation</c> 资源。
    /// </summary>
    public static string ToGodotCsv(
        IReadOnlyList<ParaTranzEntry> entries,
        string sourceLocale = "zh_CN",
        string targetLocale = "en")
    {
        var sb = new StringBuilder();
        sb.Append(EscapeDelimited("keys", ',')).Append(',')
          .Append(EscapeDelimited(sourceLocale, ',')).Append(',')
          .Append(EscapeDelimited(targetLocale, ',')).AppendLine();

        foreach (var e in entries)
        {
            sb.Append(EscapeDelimited(e.Key, ',')).Append(',')
              .Append(EscapeDelimited(e.Original, ',')).Append(',')
              .Append(EscapeDelimited(e.Translation, ',')).AppendLine();
        }

        return sb.ToString();
    }

    public static IReadOnlyList<ParaTranzEntry> FromGodotCsv(string csvContent) => ReadGodotCsv(csvContent, strict: false);

    private static IReadOnlyList<ParaTranzEntry> ReadGodotCsv(string csvContent, bool strict)
    {
        var rows = ParseDelimitedRows(csvContent, ',', strict);
        if (strict) CheckTable(rows, godot: true);
        var entries = new List<ParaTranzEntry>();
        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count == 0 || (r.Count == 1 && r[0].Length == 0)) continue;
            string key = r.Count > 0 ? r[0] : "";
            string orig = r.Count > 1 ? r[1] : "";
            string trans = r.Count > 2 ? r[2] : "";
            entries.Add(new ParaTranzEntry(key, orig, trans, ""));
        }

        return entries;
    }

    // ==================== 译文占位符与演出标签一致性校验 ====================

    /// <summary>
    /// 校验已翻译条目是否遗漏或拼错了原文中的 <c>{placeholder}</c> 命名占位符或 <c>[tag]</c> 演出标签。
    /// </summary>
    public static IReadOnlyList<EraDiagnostic> ValidateTranslations(IReadOnlyList<ParaTranzEntry> entries)
    {
        var diagnostics = new List<EraDiagnostic>();

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Translation)) continue;
            var span = new SourceSpan(entry.Key, 1, 1, 1);

            var origPlaceholders = ExtractMatches(PlaceholderRegex(), entry.Original);
            var transPlaceholders = ExtractMatches(PlaceholderRegex(), entry.Translation);
            if (!origPlaceholders.SetEquals(transPlaceholders))
            {
                var missing = origPlaceholders.Except(transPlaceholders);
                var extra = transPlaceholders.Except(origPlaceholders);
                diagnostics.Add(new EraDiagnostic(
                    "ERA302",
                    DiagnosticSeverity.Warning,
                    $"词条 '{entry.Key}' 译文占位符不一致（缺失: [{string.Join(", ", missing)}], 多余: [{string.Join(", ", extra)}]）。",
                    span));
            }

            var origTags = ExtractMatches(TagRegex(), entry.Original);
            var transTags = ExtractMatches(TagRegex(), entry.Translation);
            if (!origTags.SetEquals(transTags))
            {
                var missing = origTags.Except(transTags);
                var extra = transTags.Except(origTags);
                diagnostics.Add(new EraDiagnostic(
                    "ERA303",
                    DiagnosticSeverity.Warning,
                    $"词条 '{entry.Key}' 译文演出标签不一致（缺失: [{string.Join(", ", missing)}], 多余: [{string.Join(", ", extra)}]）。",
                    span));
            }
        }

        return diagnostics;
    }

    private static string ToDelimited(IReadOnlyList<ParaTranzEntry> entries, char delimiter)
    {
        var sb = new StringBuilder();
        sb.Append("key").Append(delimiter)
          .Append("original").Append(delimiter)
          .Append("translation").Append(delimiter)
          .Append("context").Append(delimiter)
          .AppendLine("stage");

        foreach (var e in entries)
        {
            sb.Append(EscapeDelimited(e.Key, delimiter)).Append(delimiter)
              .Append(EscapeDelimited(e.Original, delimiter)).Append(delimiter)
              .Append(EscapeDelimited(e.Translation, delimiter)).Append(delimiter)
              .Append(EscapeDelimited(e.Context, delimiter)).Append(delimiter)
              .AppendLine(e.Stage.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static void CheckTable(List<List<string>> rows, bool godot)
    {
        if (rows.Count == 0) throw new InvalidDataException("缺少本地化表头。");
        var header = rows[0];
        if (godot)
        {
            if (header.Count != 3 || !header[0].Equals("keys", StringComparison.OrdinalIgnoreCase)
                || header.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Godot CSV 需要 keys、原文语言和单个目标语言三列。");
        }
        else
        {
            var names = header.Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count != header.Count || !names.IsSupersetOf(["key", "original", "translation"]))
                throw new InvalidDataException("CSV/TSV 表头需要 key、original、translation 且列名不能重复。");
        }
        for (int i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Count != header.Count && row is not [""])
                throw new InvalidDataException($"第 {i + 1} 行列数与表头不一致。");
        }
    }

    private static IReadOnlyList<ParaTranzEntry> FromDelimited(string content, char delimiter, bool strict = false)
    {
        var rows = ParseDelimitedRows(content, delimiter, strict);
        if (strict) CheckTable(rows, godot: false);
        var entries = new List<ParaTranzEntry>();
        if (rows.Count <= 1) return entries;

        // 按表头列名映射（兼容自定义列顺序）
        var header = rows[0];
        int keyCol = FindCol(header, "key", 0);
        int origCol = FindCol(header, "original", 1);
        int transCol = FindCol(header, "translation", 2);
        int ctxCol = FindCol(header, "context", strict ? -1 : 3);
        int stageCol = FindCol(header, "stage", strict ? -1 : 4);

        for (int i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Count == 0 || (r.Count == 1 && r[0].Length == 0)) continue;
            string key = GetCell(r, keyCol);
            string orig = GetCell(r, origCol);
            string trans = GetCell(r, transCol);
            string ctx = GetCell(r, ctxCol);
            string stageText = GetCell(r, stageCol);
            if (!int.TryParse(stageText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int stage)
                && strict && !string.IsNullOrWhiteSpace(stageText))
                throw new InvalidDataException($"第 {i + 1} 行 stage 需要整数。");
            entries.Add(new ParaTranzEntry(key, orig, trans, ctx, stage));
        }

        return entries;
    }

    private static int FindCol(List<string> header, string name, int fallback)
    {
        for (int i = 0; i < header.Count; i++)
        {
            if (string.Equals(header[i].Trim(), name, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return fallback;
    }

    private static string GetCell(List<string> row, int index) =>
        index >= 0 && index < row.Count ? row[index] : "";

    private static string EscapeDelimited(string value, char delimiter)
    {
        if (delimiter == '\t')
        {
            // TSV 使用经典转义（\t / \n / \r / \\），兼顾脚本工具 awk/cut 与 Excel 读取
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                sb.Append(c switch
                {
                    '\\' => "\\\\",
                    '\t' => "\\t",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    _ => c.ToString(),
                });
            }

            return sb.ToString();
        }

        bool needsQuote = value.Contains(delimiter) || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!needsQuote) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static List<List<string>> ParseDelimitedRows(string content, char delimiter, bool strict)
    {
        if (delimiter == '\t')
        {
            return ParseTsvRows(content);
        }

        // 标准 RFC 4180 CSV 解析器（完整支持引号内逗号、双引号转义与跨行文本）
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else
            {
                if (c == '"' && cell.Length == 0)
                {
                    inQuotes = true;
                }
                else if (c == delimiter)
                {
                    row.Add(cell.ToString());
                    cell.Clear();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < content.Length && content[i + 1] == '\n') i++;
                    row.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(row);
                    row = [];
                }
                else
                {
                    cell.Append(c);
                }
            }
        }

        if (strict && inQuotes) throw new InvalidDataException("CSV 存在未闭合的引号。");
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }

        return rows;
    }

    private static List<List<string>> ParseTsvRows(string content)
    {
        var rows = new List<List<string>>();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            string[] parts = line.Split('\t');
            var row = new List<string>(parts.Length);
            foreach (string part in parts)
            {
                row.Add(UnescapeTsv(part));
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string UnescapeTsv(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char next = s[++i];
                sb.Append(next switch
                {
                    't' => '\t',
                    'n' => '\n',
                    'r' => '\r',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(s[i]);
            }
        }

        return sb.ToString();
    }

    private static string EscapePo(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }

    private static string UnquotePo(string quoted)
    {
        if (quoted.Length >= 2 && quoted[0] == '"' && quoted[^1] == '"')
        {
            quoted = quoted[1..^1];
        }

        if (!quoted.Contains('\\')) return quoted;
        var sb = new StringBuilder(quoted.Length);
        for (int i = 0; i < quoted.Length; i++)
        {
            if (quoted[i] == '\\' && i + 1 < quoted.Length)
            {
                char next = quoted[++i];
                sb.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '"' => '"',
                    '\\' => '\\',
                    _ => next,
                });
            }
            else
            {
                sb.Append(quoted[i]);
            }
        }

        return sb.ToString();
    }

    private static HashSet<string> ExtractMatches(Regex regex, string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in regex.Matches(text))
        {
            set.Add(m.Value);
        }

        return set;
    }

    [GeneratedRegex(@"\{[^{}\s]+\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"\[[^\[\]]+\]", RegexOptions.Compiled)]
    private static partial Regex TagRegex();
}
