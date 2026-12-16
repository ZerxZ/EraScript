using System.Globalization;
using System.Text;
using EraScript.Ast;
using EraScript.Config;
using EraScript.Parsing;
using EraScript.Semantics;

namespace EraScript.Visual;

/// <summary>
/// <c>.erc</c> 角色与静态数据文件的双向可视化表单编解码器（支持 AST ↔ 表单卡片模型无损互转）。
/// </summary>
public static class ErcVisualCodec
{
    public static ErcVisualDocument FromSource(string source, string filePath, HostTypeCatalog? catalog = null)
    {
        var doc = new ErcVisualDocument
        {
            FilePath = filePath.Replace('\\', '/'),
        };

        // 收集顶部注释
        foreach (string raw in source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string t = raw.Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (t.StartsWith("//", StringComparison.Ordinal)) doc.HeaderComments.Add(t[2..].TrimStart());
            else break;
        }

        var compiler = new EraCompiler(catalog ?? HostTypeCatalog.CreateDefault());
        var compiled = compiler.Compile(source, filePath, useCache: false);

        foreach (var d in compiled.Diagnostics)
        {
            doc.Diagnostics.Add(new VisualDiagnosticDto
            {
                Code = d.Code,
                Severity = d.Severity.ToString(),
                Message = d.Message,
                Line = d.Span.Line,
                Column = d.Span.Column,
            });
        }

        EraScriptFile? ast = compiled.Ast;
        if (ast is null)
        {
            (ast, _) = EraParser.Parse(source, filePath, catalog);
        }

        if (ast is null) return doc;
        doc.FileTags = ast.FileTags;

        int blockSeq = 0;
        foreach (var decl in ast.Declarations)
        {
            switch (decl)
            {
                case IncludeDecl inc:
                    doc.Includes.Add(inc.Path);
                    break;

                case TopLevelStmtDecl { Statement: VarDeclStmt { IsConst: true } v }:
                    doc.Constants.Add(new ErcConstantItem
                    {
                        Name = v.Name,
                        ValueExpr = FormatExpr(v.Initializer),
                        Line = v.Span.Line,
                    });
                    break;

                case TopLevelStmtDecl { Statement: ComptimeAssertStmt a }:
                    doc.Asserts.Add(new ErcAssertItem
                    {
                        ConditionExpr = FormatExpr(a.Condition),
                        Message = a.Message,
                        Line = a.Span.Line,
                    });
                    break;

                case DefaultsDecl def:
                    if (def.ResetInherited)
                    {
                        doc.NoAutoDefaults = true;
                    }

                    if (!string.IsNullOrWhiteSpace(def.TargetKind))
                    {
                        doc.DefaultsTargetKind = def.TargetKind;
                    }

                    foreach (var entry in def.Entries)
                    {
                        doc.Defaults.Add(ConvertEntry(entry));
                    }

                    break;

                case ConfigDecl cfg:
                {
                    var blk = new ErcDataBlock
                    {
                        Id = $"erc_{++blockSeq}",
                        Kind = cfg.Kind,
                        EventTags = cfg.DeclaredEventTags,
                        Key = cfg.Key ?? "",
                        Line = cfg.Span.Line,
                    };
                    foreach (var entry in cfg.Entries)
                    {
                        blk.Fields.Add(ConvertEntry(entry));
                    }

                    doc.Blocks.Add(blk);
                    break;
                }
            }
        }

        return doc;
    }

    public static string ToSource(ErcVisualDocument doc, HostTypeCatalog? catalog = null)
    {
        var desugarRules = catalog?.ConfigDesugarCatalog ?? EraBuiltInConfigs.DefaultDesugarCatalog;
        var sb = new StringBuilder();

        foreach (string c in doc.HeaderComments)
        {
            sb.Append("// ").AppendLine(c);
        }

        if (doc.HeaderComments.Count > 0) sb.AppendLine();
        if (doc.FileTags.Count > 0)
            sb.Append(ConfigTagVerbs.File.Name).Append('(').AppendJoin(", ", doc.FileTags.Select(Quote)).AppendLine(")");

        foreach (string inc in doc.Includes)
        {
            sb.Append("includes(").Append(Quote(inc)).AppendLine(")");
        }

        if (doc.NoAutoDefaults)
        {
            sb.AppendLine("no_auto_defaults()");
        }

        if (doc.Includes.Count > 0 || doc.NoAutoDefaults) sb.AppendLine();

        foreach (var cst in doc.Constants)
        {
            sb.Append("const ").Append(cst.Name).Append(" = ").AppendLine(cst.ValueExpr);
        }

        foreach (var a in doc.Asserts)
        {
            sb.Append("#assert(").Append(a.ConditionExpr);
            if (!string.IsNullOrWhiteSpace(a.Message))
            {
                sb.Append(", ").Append(Quote(a.Message!));
            }

            sb.AppendLine(")");
        }

        if (doc.Constants.Count > 0 || doc.Asserts.Count > 0) sb.AppendLine();

        if (doc.Defaults.Count > 0)
        {
            sb.Append("defaults(");
            if (!string.IsNullOrWhiteSpace(doc.DefaultsTargetKind))
            {
                sb.Append(Quote(doc.DefaultsTargetKind!));
            }

            sb.AppendLine(")");
            foreach (var f in doc.Defaults)
            {
                sb.Append("    ").AppendLine(FormatXmakeVerbLine(f, doc.DefaultsTargetKind, desugarRules));
            }

            sb.AppendLine();
        }

        for (int i = 0; i < doc.Blocks.Count; i++)
        {
            var blk = doc.Blocks[i];
            if (i > 0) sb.AppendLine();

            sb.Append(blk.Kind).Append('(');
            if (!string.IsNullOrWhiteSpace(blk.Key))
            {
                sb.Append(Quote(blk.Key));
            }

            sb.AppendLine(")");
            if (blk.EventTags.Count > 0)
                sb.Append("    ").Append(ConfigTagVerbs.Entity.Name).Append('(')
                    .AppendJoin(", ", blk.EventTags.Select(Quote)).AppendLine(")");
            foreach (var f in blk.Fields)
            {
                sb.Append("    ").AppendLine(FormatXmakeVerbLine(f, blk.Kind, desugarRules));
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private static string FormatXmakeVerbLine(ErcFieldItem f, string? activeKind, EraConfigDesugarCatalog desugarRules)
    {
        if (f.Key == "extends")
        {
            return $"extends({FormatFieldValue(f)})";
        }

        if (f.Key.StartsWith("add_", StringComparison.Ordinal) ||
            f.Key.StartsWith("remove_", StringComparison.Ordinal))
        {
            if (f.ValueType == "string_array")
            {
                return f.ArrayValues is { Count: > 0 }
                    ? $"{f.Key}({string.Join(", ", f.ArrayValues.Select(Quote))})"
                    : $"{f.Key}([])";
            }

            return $"{f.Key}({FormatFieldValue(f)})";
        }

        if (f.ValueType == "string_array" &&
            f.ArrayValues is { Count: > 0 } &&
            (f.ArrayValues.Count > 1 || desugarRules.IsArrayField(activeKind, f.Key)))
        {
            return $"set_{f.Key}({string.Join(", ", f.ArrayValues.Select(Quote))})";
        }

        return $"set_{f.Key}({FormatFieldValue(f)})";
    }

    private static ErcFieldItem ConvertEntry(ConfigEntry entry)
    {
        return entry.Value switch
        {
            StringLiteralExpr s => new ErcFieldItem { Key = entry.Key, ValueType = "string", StringValue = s.Value },
            IntLiteralExpr i => new ErcFieldItem { Key = entry.Key, ValueType = "number", NumberValue = i.Value },
            FloatLiteralExpr f => new ErcFieldItem { Key = entry.Key, ValueType = "number", NumberValue = f.Value },
            BoolLiteralExpr b => new ErcFieldItem { Key = entry.Key, ValueType = "bool", BoolValue = b.Value },
            ArrayLiteralExpr arr when arr.Elements.All(e => !e.IsSpread && e.Expression is StringLiteralExpr) =>
                new ErcFieldItem
                {
                    Key = entry.Key,
                    ValueType = "string_array",
                    ArrayValues = arr.Elements.Select(e => ((StringLiteralExpr)e.Expression).Value).ToList(),
                },
            _ => new ErcFieldItem { Key = entry.Key, ValueType = "expr", RawExpr = FormatExpr(entry.Value) },
        };
    }

    private static string FormatFieldValue(ErcFieldItem f) => f.ValueType switch
    {
        "string" => Quote(f.StringValue ?? ""),
        "number" => FormatNumber(f.NumberValue ?? 0),
        "bool" => (f.BoolValue ?? false) ? "true" : "false",
        "string_array" => $"[{string.Join(", ", (f.ArrayValues ?? []).Select(Quote))}]",
        _ => string.IsNullOrWhiteSpace(f.RawExpr) ? "null" : f.RawExpr!,
    };

    private static string FormatExpr(EraExpr expr) => expr switch
    {
        StringLiteralExpr s => Quote(s.Value),
        IntLiteralExpr i => i.Value.ToString(CultureInfo.InvariantCulture),
        FloatLiteralExpr f => FormatNumber(f.Value),
        BoolLiteralExpr b => b.Value ? "true" : "false",
        NullLiteralExpr => "null",
        IdentExpr id => id.Name,
        UnaryExpr u => $"{u.Operator}{FormatExpr(u.Operand)}",
        BinaryExpr b => $"{FormatExpr(b.Left)} {b.Operator} {FormatExpr(b.Right)}",
        ArrayLiteralExpr arr => $"[{string.Join(", ", arr.Elements.Select(e => e.IsSpread ? $"...{FormatExpr(e.Expression)}" : FormatExpr(e.Expression)))}]",
        ObjectLiteralExpr obj => $"{{ {string.Join(", ", obj.Entries.Select(e => e.IsSpread ? $"...{FormatExpr(e.Value)}" : $"{e.Key}: {FormatExpr(e.Value)}"))} }}",
        _ => "null",
    };

    private static string FormatNumber(double d)
    {
        if (!double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d && Math.Abs(d) < 1e15)
        {
            return ((long)d).ToString(CultureInfo.InvariantCulture);
        }

        return d.ToString("G", CultureInfo.InvariantCulture);
    }

    private static string Quote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "").Replace("\t", "\\t") + "\"";
}
