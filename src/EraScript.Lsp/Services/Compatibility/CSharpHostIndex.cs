using System.Text;
using System.Text.RegularExpressions;
using EraScript.Semantics;

namespace EraScript.Lsp.Services.Compatibility;

/// <summary>仅为没有显式宿主目录的源码提供兼容推断。此处不负责读取文件或安装运行时绑定。</summary>
internal sealed partial class CSharpHostIndex
{
    private readonly Dictionary<string, EraType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EraType> _globals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string FilePath, int Line)> _locations = new(StringComparer.Ordinal);
    private readonly record struct Binding(string Name, string Type, bool Inferred);

    internal static CSharpHostIndex Build(IEnumerable<string> paths, Func<string, string?> read, CancellationToken cancellationToken)
    {
        var index = new CSharpHostIndex();
        var bindings = new List<Binding>();
        // 每个文件只读一次。类型声明可能在排序靠后的文件，等全部声明收齐再解析实例。
        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (read(path) is not { Length: > 0 } source) continue;
            index.ReadDeclarations(path, source);
            ReadBindings(source, bindings);
        }

        foreach (var binding in bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!index._types.TryGetValue(binding.Type, out var type)) continue;
            if (binding.Inferred && index._globals.ContainsKey(binding.Name)) continue;
            index._globals[binding.Name] = type;
            if (index._locations.TryGetValue(binding.Type, out var location))
                index._locations[binding.Name] = location;
        }

        return index;
    }

    internal bool TryGetLocation(string name, out (string FilePath, int Line) location) =>
        _locations.TryGetValue(name, out location);

    internal void RegisterMissing(HostTypeCatalog catalog)
    {
        foreach (var (name, type) in _types)
            if (!catalog.NamedTypes.ContainsKey(name)) catalog.RegisterType(name, type);
        foreach (var (name, type) in _globals)
            if (!catalog.Globals.ContainsKey(name)) catalog.RegisterGlobal(name, type);
    }

    private void ReadDeclarations(string csPath, string src)
    {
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
                _globals[modName] = new HostObjectType(modName, members);
                _locations[modName] = (csPath, lineNum);
            }
            else if (attrKind == "EraGlobal")
            {
                if (className == "EraBuildDslGlobals") continue;
                foreach (var (k, v) in members)
                {
                    if (v is FunctionType)
                    {
                        _globals[k] = v;
                        _locations[k] = (csPath, lineNum);
                    }
                }
            }
            else if (attrKind == "EraHostType")
            {
                string typeName = explicitName ?? className;
                _types[typeName] = new HostObjectType(typeName, members);
                _locations[typeName] = (csPath, lineNum);
            }
        }
    }

    private static void ReadBindings(string src, List<Binding> bindings)
    {
        if (!src.Contains("RegisterGlobal", StringComparison.Ordinal) &&
            !src.Contains("SetHostObject", StringComparison.Ordinal) &&
            !src.Contains("ToLuaTable", StringComparison.Ordinal))
        {
            return;
        }

        foreach (Match match in CSharpHostGlobalBindRegex().Matches(src))
            bindings.Add(new(match.Groups[1].Value, match.Groups[2].Value, Inferred: false));

        foreach (Match match in CSharpLocalNewHostRegex().Matches(src))
        {
            string name = match.Groups[1].Value;
            if (src.Contains($"\"{name}\"", StringComparison.Ordinal))
                bindings.Add(new(name, match.Groups[2].Value, Inferred: true));
        }
    }

    private static Dictionary<string, EraType> ParseCSharpMembers(string body)
    {
        var members = new Dictionary<string, EraType>(StringComparer.Ordinal);
        string[] lines = EraLspWorkspace.SplitLines(body);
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
