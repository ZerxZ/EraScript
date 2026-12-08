using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Lexing;
using EraScript.LuaInterop;
using EraScript.Parsing;
using EraScript.Runtime.CoreStd;
using EraScript.Runtime.Workspace;
using EraScript.Semantics;
using EraScript.Workspace;

namespace EraScript.Lsp.Services;

public sealed partial class EraLspWorkspace
{
    private void IndexErcFile(string ercPath)
    {
        string? src = GetDocumentText(ercPath);
        if (string.IsNullOrWhiteSpace(src)) return;

        HostTypeCatalog? indexCatalog = null;
        if (ConfigureCatalog is not null)
        {
            indexCatalog = HostTypeCatalog.CreateDefault();
            ConfigureCatalog(indexCatalog);
        }

        var (ast, _) = EraParser.Parse(src, ercPath, indexCatalog);
        if (ast is null) return;

        _astCache[ercPath] = ast;

        foreach (var decl in ast.Declarations)
        {
            if (decl is not ConfigDecl cfg || string.IsNullOrWhiteSpace(cfg.Key)) continue;

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            string? displayName = null;
            string? desc = null;

            foreach (var entry in cfg.Entries)
            {
                string valStr = FormatExprSummary(entry.Value);
                meta[entry.Key] = valStr;
                if (entry.Key == "name" && entry.Value is StringLiteralExpr ns) displayName = ns.Value;
                if (entry.Key is "desc" or "bio" && entry.Value is StringLiteralExpr ds) desc = ds.Value;
            }

            switch (cfg.Kind.ToLowerInvariant())
            {
                case "chara":
                    _charas[cfg.Key] = new ErcEntityInfo("chara", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "talent":
                    var talentDef = HostTypeCatalog.ParseTalentDefinitionFromConfig(cfg);
                    _talents[cfg.Key] = new ErcEntityInfo("talent", cfg.Key, ercPath, cfg.Span, displayName, desc, meta, talentDef);
                    break;
                case "flag":
                    _flags[cfg.Key] = new ErcEntityInfo("flag", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "item":
                    _items[cfg.Key] = new ErcEntityInfo("item", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "location":
                    _locations[cfg.Key] = new ErcEntityInfo("location", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
                case "game":
                    _games[cfg.Key] = new ErcEntityInfo("game", cfg.Key, ercPath, cfg.Span, displayName, desc, meta);
                    break;
            }
        }
    }

    /// <summary>
    /// 第一遍扫描工作区 C# 中的 <c>[EraModule]</c> / <c>[EraGlobal]</c> / <c>[EraHostType]</c> 类型声明。
    /// </summary>
    private void IndexCSharpHostDeclarations(string csPath)
    {
        string? src = GetDocumentText(csPath);
        if (string.IsNullOrEmpty(src)) return;

        bool hasAttr = src.Contains("[EraModule", StringComparison.Ordinal) ||
                       src.Contains("[EraGlobal", StringComparison.Ordinal) ||
                       src.Contains("[EraHostType", StringComparison.Ordinal);
        if (!hasAttr) return;

        foreach (Match m in CSharpEraClassRegex().Matches(src))
        {
            string attrKind = m.Groups[1].Value;
            string? explicitName = m.Groups[2].Success ? m.Groups[2].Value : null;
            string className = m.Groups[3].Value;
            int bodyStart = m.Index + m.Length;
            int lineNum = CountLinesUpTo(src, m.Index);
            string? body = ExtractBraceBody(src, bodyStart - 1);
            if (body is null) continue;

            var members = ParseCSharpMembers(body);
            if (attrKind == "EraModule")
            {
                string modName = explicitName ?? DeriveModuleName(className);
                if (modName is "Math" or "Str" or "Rng" or "Workspace") continue;
                _csharpHostGlobals[modName] = new HostObjectType(modName, members);
                _csharpHostLocations[modName] = (csPath, lineNum);
            }
            else if (attrKind == "EraGlobal")
            {
                if (className == "EraBuildDslGlobals") continue;
                foreach (var (k, v) in members)
                {
                    if (v is FunctionType)
                    {
                        _csharpHostGlobals[k] = v;
                        _csharpHostLocations[k] = (csPath, lineNum);
                    }
                }
            }
            else if (attrKind == "EraHostType")
            {
                string typeName = explicitName ?? className;
                _csharpHostTypes[typeName] = new HostObjectType(typeName, members);
                _csharpHostLocations[typeName] = (csPath, lineNum);
            }
        }
    }

    /// <summary>
    /// 第二遍扫描工作区 C# 中类似 <c>SetHostObject("guest", guest)</c> 或 <c>RegisterGlobal("guest", GuestProfile.HostType)</c> 的全局实例绑定。
    /// </summary>
    private void IndexCSharpHostGlobalBindings(string csPath)
    {
        string? src = GetDocumentText(csPath);
        if (string.IsNullOrEmpty(src)) return;

        if (!src.Contains("RegisterGlobal", StringComparison.Ordinal) &&
            !src.Contains("SetHostObject", StringComparison.Ordinal) &&
            !src.Contains("ToLuaTable", StringComparison.Ordinal))
        {
            return;
        }

        foreach (Match gm in CSharpHostGlobalBindRegex().Matches(src))
        {
            string globalName = gm.Groups[1].Value;
            string typeName = gm.Groups[2].Value;
            if (_csharpHostTypes.TryGetValue(typeName, out var hostType))
            {
                _csharpHostGlobals[globalName] = hostType;
                if (_csharpHostLocations.TryGetValue(typeName, out var loc))
                {
                    _csharpHostLocations[globalName] = loc;
                }
            }
        }

        // 匹配 `var guest = new GuestProfile ...` + `SetGlobal("guest", guest.ToLuaTable(...))` 或 `RegisterGlobal("guest", ...)`
        foreach (Match lm in CSharpLocalNewHostRegex().Matches(src))
        {
            string varName = lm.Groups[1].Value;
            string typeName = lm.Groups[2].Value;
            if (_csharpHostTypes.TryGetValue(typeName, out var hostType) &&
                (src.Contains($"\"{varName}\"", StringComparison.Ordinal)))
            {
                _csharpHostGlobals.TryAdd(varName, hostType);
                if (_csharpHostLocations.TryGetValue(typeName, out var loc))
                {
                    _csharpHostLocations.TryAdd(varName, loc);
                }
            }
        }
    }

    private static Dictionary<string, EraType> ParseCSharpMembers(string body)
    {
        var members = new Dictionary<string, EraType>(StringComparer.Ordinal);
        string[] lines = SplitLines(body);
        bool ignoreNext = false;
        string? customNameNext = null;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Contains("[EraIgnore", StringComparison.Ordinal))
            {
                ignoreNext = true;
                continue;
            }

            var nameAttr = CSharpEraNameAttrRegex().Match(trimmed);
            if (nameAttr.Success)
            {
                customNameNext = nameAttr.Groups[1].Value;
                continue;
            }

            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('['))
            {
                continue;
            }

            // 属性：public string Name { get; set; }
            var propMatch = CSharpPublicPropRegex().Match(trimmed);
            if (propMatch.Success)
            {
                if (!ignoreNext)
                {
                    string csharpType = propMatch.Groups[1].Value.Trim();
                    string propName = propMatch.Groups[2].Value;
                    string eraName = customNameNext ?? ToSnakeCase(propName);
                    members[eraName] = MapCSharpType(csharpType);
                }

                ignoreNext = false;
                customNameNext = null;
                continue;
            }

            // 方法：public async ValueTask<string> BrewDrinkAsync(string drinkName, int aromaLevel, CancellationToken ct)
            var methodMatch = CSharpPublicMethodRegex().Match(trimmed);
            if (methodMatch.Success)
            {
                if (!ignoreNext)
                {
                    string retTypeStr = methodMatch.Groups[1].Value.Trim();
                    string methodName = methodMatch.Groups[2].Value;
                    string rawParams = methodMatch.Groups[3].Value;
                    string stripped = methodName.EndsWith("Async", StringComparison.Ordinal) && methodName.Length > 5
                        ? methodName[..^5]
                        : methodName;
                    string eraName = customNameNext ?? ToSnakeCase(stripped);

                    var parameters = new List<(string Name, EraType Type, bool Optional)>();
                    if (!string.IsNullOrWhiteSpace(rawParams))
                    {
                        foreach (string seg in rawParams.Split(','))
                        {
                            string p = seg.Trim();
                            if (string.IsNullOrEmpty(p) || p.Contains("CancellationToken", StringComparison.Ordinal)) continue;
                            bool optional = p.Contains('=');
                            string beforeEq = optional ? p[..p.IndexOf('=')].Trim() : p;
                            int lastSpace = beforeEq.LastIndexOf(' ');
                            if (lastSpace <= 0) continue;
                            string pType = beforeEq[..lastSpace].Replace("params ", "").Trim();
                            string pName = beforeEq[(lastSpace + 1)..].Trim();
                            parameters.Add((ToSnakeCase(pName), MapCSharpType(pType), optional));
                        }
                    }

                    members[eraName] = new FunctionType(parameters, MapCSharpType(retTypeStr));
                }

                ignoreNext = false;
                customNameNext = null;
            }
        }

        return members;
    }

    private static EraType MapCSharpType(string raw)
    {
        string t = raw.Trim();
        if (t.StartsWith("ValueTask<", StringComparison.Ordinal) && t.EndsWith('>')) t = t[10..^1].Trim();
        else if (t.StartsWith("Task<", StringComparison.Ordinal) && t.EndsWith('>')) t = t[5..^1].Trim();
        else if (t is "Task" or "ValueTask" or "void") return EraType.Void;

        bool nullable = t.EndsWith('?');
        if (nullable) t = t[..^1].Trim();

        EraType mapped = t switch
        {
            "int" or "long" or "short" or "byte" => EraType.Int,
            "double" or "float" or "decimal" => EraType.Float,
            "bool" => EraType.Bool,
            "string" => EraType.String,
            _ when t.EndsWith("[]", StringComparison.Ordinal) => new ArrayType(MapCSharpType(t[..^2])),
            _ when t.StartsWith("List<", StringComparison.Ordinal) && t.EndsWith('>') => new ArrayType(MapCSharpType(t[5..^1])),
            _ => EraType.Any,
        };
        return nullable ? mapped.MakeNullable() : mapped;
    }

    private static string DeriveModuleName(string className)
    {
        string name = className;
        if (name.StartsWith("Era", StringComparison.Ordinal) && name.Length > 3 && char.IsUpper(name[3]))
            name = name[3..];
        if (name.EndsWith("Module", StringComparison.Ordinal) && name.Length > 6)
            name = name[..^6];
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

    private static string? ExtractBraceBody(string src, int openBraceIdx)
    {
        if (openBraceIdx < 0 || openBraceIdx >= src.Length || src[openBraceIdx] != '{') return null;
        int depth = 0;
        for (int i = openBraceIdx; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}')
            {
                depth--;
                if (depth == 0) return src[(openBraceIdx + 1)..i];
            }
        }

        return null;
    }

    private static int CountLinesUpTo(string src, int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < src.Length; i++)
        {
            if (src[i] == '\n') line++;
        }

        return line;
    }


    [GeneratedRegex(@"\[(EraModule|EraGlobal|EraHostType)(?:\s*\(\s*""([^""]+)""\s*\))?\s*\][\s\r\n]+public\s+(?:sealed\s+|static\s+)?partial\s+(?:class|record)\s+([A-Za-z_][A-Za-z0-9_]*)[^{]*\{")]
    private static partial Regex CSharpEraClassRegex();

    [GeneratedRegex(@"\[EraName\s*\(\s*""([^""]+)""\s*\)\]")]
    private static partial Regex CSharpEraNameAttrRegex();

    [GeneratedRegex(@"^public\s+(?:static\s+)?([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{\s*get\b")]
    private static partial Regex CSharpPublicPropRegex();

    [GeneratedRegex(@"^public\s+(?:static\s+)?(?:async\s+)?([A-Za-z_][A-Za-z0-9_<>,\.\[\]\?\s]*?)\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(([^)]*)\)")]
    private static partial Regex CSharpPublicMethodRegex();

    [GeneratedRegex(@"(?:RegisterGlobal|SetHostObject)\s*\(\s*""([A-Za-z_][A-Za-z0-9_]*)""\s*,\s*([A-Za-z_][A-Za-z0-9_]*)\.")]
    private static partial Regex CSharpHostGlobalBindRegex();

    [GeneratedRegex(@"(?:var|[A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*new\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex CSharpLocalNewHostRegex();

}
