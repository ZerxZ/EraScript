using System.Text;
using EraScript.Ast;
using EraScript.CodeGen;
using EraScript.Diagnostics;
using EraScript.FileSystem;
using EraScript.Kojo;
using EraScript.Workspace;

namespace EraScript.Packaging;

public sealed record EraBundleEntry(
    string VirtualPath,
    EraFileKind FileKind,
    string LuaCode,
    EraSourceMap SourceMap)
{
    public IReadOnlyList<KojoTextDecl> KojoTexts { get; init; } = [];
    public IReadOnlyList<string> FileTags { get; init; } = [];
    public IReadOnlyList<string> KojoFileTags { get => FileTags; init => FileTags = value; }
    public bool IsFragmentLibrary { get; init; }

    public IReadOnlyList<KojoTextDecl> GetVisibleKojoTexts(EraEventFilter filter) =>
        filter.Allows(KojoFileTags) ? KojoTexts : [];
}

/// <summary>
/// 零 JSON、零反射、100% NativeAOT 友好的离线预编译二进制包（<c>.erabundle</c>）与嵌入式 C# <c>ReadOnlySpan&lt;byte&gt;</c> 生成器：
/// 发布版可直接从内存加载已按拓扑顺序编译完毕的 Lua 代码与 <see cref="EraSourceMap"/>，实现零解析、零磁盘 IO 启动。
/// </summary>
public sealed class EraBundle
{
    private static readonly byte[] Magic = "ERAB"u8.ToArray();
    private const byte OriginalVersion = 1;
    private const byte TextVersion = 2;
    private const byte FragmentVersion = 3;
    private const byte FileTagVersion = 4;
    private readonly HashSet<string> _fragments;
    private readonly HashSet<string> _scripts;

    public EraBundle(string workspaceName, LuaTarget targetLua, IReadOnlyList<EraBundleEntry> entries)
    {
        WorkspaceName = workspaceName;
        TargetLua = targetLua;
        Entries = entries;
        _fragments = entries.Where(e => e.IsFragmentLibrary).Select(e => e.VirtualPath).ToHashSet(StringComparer.Ordinal);
        _scripts = entries.Where(e => e.FileKind == EraFileKind.Script).Select(e => e.VirtualPath).ToHashSet(StringComparer.Ordinal);
    }

    public string WorkspaceName { get; }
    public LuaTarget TargetLua { get; }
    public IReadOnlyList<EraBundleEntry> Entries { get; }

    /// <summary>按导入方在包内的位置解析，允许不同目录各有一份同名片段库。</summary>
    public string? ResolveFragment(string specifier, string from) =>
        _fragments.Count > 0 && specifier.EndsWith(".erk", StringComparison.OrdinalIgnoreCase)
            ? ImportCandidates.FindInProject(specifier, from, _fragments) : null;

    internal string? ResolveScript(string specifier, string from) =>
        _scripts.Count > 0 ? ImportCandidates.FindInProject(specifier, from, _scripts) : null;

    public static EraBundle FromBuildResult(EraWorkspaceBuildResult buildResult, LuaTarget targetLua = LuaTarget.Lua54)
    {
        ArgumentNullException.ThrowIfNull(buildResult);
        if (!buildResult.Success)
        {
            throw new InvalidOperationException($"工作台 '{buildResult.WorkspaceName}' 存在编译错误，无法打包 EraBundle。");
        }

        var list = new List<EraBundleEntry>(buildResult.Units.Count);
        foreach (var u in buildResult.Units)
        {
            list.Add(new EraBundleEntry(
                u.VirtualPath,
                u.FileKind,
                u.CompileResult.LuaCode,
                u.CompileResult.SourceMap)
            {
                IsFragmentLibrary = u.CompileResult.Ast is { IsFragmentLibrary: true },
                FileTags = u.CompileResult.FileTags,
                KojoTexts = u.CompileResult.KojoTexts.ToArray()
            });
        }

        return new EraBundle(buildResult.WorkspaceName, targetLua, list);
    }

    public byte[] ToBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(Magic);
        // 仅声明了文件级标签的项目需要 v4，其余保持原有布局。
        byte version = Entries.Any(e => e.FileTags.Count > 0) ? FileTagVersion
            : _fragments.Count > 0 ? FragmentVersion
            : Entries.Any(e => e.KojoTexts.Count != 0) ? TextVersion
            : OriginalVersion;
        bw.Write(version);
        bw.Write((byte)TargetLua);
        bw.Write(WorkspaceName);
        bw.Write(Entries.Count);

        foreach (var entry in Entries)
        {
            bw.Write(entry.VirtualPath);
            bw.Write((byte)entry.FileKind);
            bw.Write(entry.LuaCode);

            var lines = entry.SourceMap.LineMappings;
            bw.Write(lines.Count);
            foreach (var (luaLine, span) in lines.OrderBy(kv => kv.Key))
            {
                bw.Write(luaLine);
                bw.Write(span.Line);
                bw.Write(span.Column);
            }

            var idents = entry.SourceMap.IdentifierMappings;
            bw.Write(idents.Count);
            foreach (var (mangled, orig) in idents.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                bw.Write(mangled);
                bw.Write(orig);
            }

            if (version >= TextVersion) WriteKojoTexts(bw, entry.KojoTexts);
            if (version >= FragmentVersion) bw.Write(entry.IsFragmentLibrary);
            if (version >= FileTagVersion)
            {
                bw.Write(entry.FileTags.Count);
                foreach (string tag in entry.FileTags) bw.Write(tag);
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static EraBundle FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 6 ||
            bytes[0] != Magic[0] || bytes[1] != Magic[1] || bytes[2] != Magic[2] || bytes[3] != Magic[3])
        {
            throw new InvalidDataException("无效的 EraBundle 二进制头（期望魔数 ERAB）。");
        }

        using var ms = new MemoryStream(bytes.ToArray(), writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        try
        {
            _ = br.ReadBytes(4); // Magic
            byte ver = br.ReadByte();
            if (ver is < OriginalVersion or > FileTagVersion)
            {
                throw new InvalidDataException($"不支持的 EraBundle 格式版本: {ver}（当前支持 {OriginalVersion} 到 {FileTagVersion}）。");
            }

            var target = (LuaTarget)br.ReadByte();
            if (!Enum.IsDefined(target))
            {
                throw new InvalidDataException($"无效的 EraBundle LuaTarget 值: {(byte)target}。");
            }

            string wsName = br.ReadString();
            int count = ReadBoundedCount(br, ms, "条目数量");

            var entries = new List<EraBundleEntry>(Math.Min(count, 256));
            for (int i = 0; i < count; i++)
            {
                string vPath = br.ReadString();
                var kind = (EraFileKind)br.ReadByte();
                if (!Enum.IsDefined(kind))
                {
                    throw new InvalidDataException($"{vPath} 的文件类型无效: {(byte)kind}。");
                }

                string luaCode = br.ReadString();

                var map = new EraSourceMap(vPath);
                int lineCount = ReadBoundedCount(br, ms, $"{vPath} 的行号映射数量", minBytesPerItem: 12);
                for (int l = 0; l < lineCount; l++)
                {
                    int luaLine = br.ReadInt32();
                    int srcLine = br.ReadInt32();
                    int srcCol = br.ReadInt32();
                    map.AddMapping(luaLine, new SourceSpan(vPath, srcLine, srcCol, 0));
                }

                int identCount = ReadBoundedCount(br, ms, $"{vPath} 的标识符映射数量", minBytesPerItem: 2);
                for (int m = 0; m < identCount; m++)
                {
                    string mangled = br.ReadString();
                    string orig = br.ReadString();
                    map.AddIdentifierMapping(mangled, orig);
                }

                entries.Add(new EraBundleEntry(vPath, kind, luaCode, map)
                {
                    KojoTexts = ver >= TextVersion ? ReadKojoTexts(br, ms, vPath) : [],
                    IsFragmentLibrary = ver >= FragmentVersion && br.ReadBoolean(),
                    FileTags = ver >= FileTagVersion ? ReadFileTags(br, ms, vPath) : []
                });
            }

            if (ms.Position != ms.Length)
            {
                throw new InvalidDataException($"EraBundle 末尾存在 {ms.Length - ms.Position} 字节未解析的残留数据。");
            }

            return new EraBundle(wsName, target, entries);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("EraBundle 二进制数据不完整或已截断。", ex);
        }
    }

    private static int ReadBoundedCount(BinaryReader reader, Stream stream, string label, int minBytesPerItem = 1)
    {
        int count = reader.ReadInt32();
        long remaining = stream.Length - stream.Position;
        if (count < 0 || (long)count * minBytesPerItem > remaining)
        {
            throw new InvalidDataException($"EraBundle 的{label}无效: {count}。");
        }
        return count;
    }

    private static IReadOnlyList<string> ReadFileTags(BinaryReader reader, Stream stream, string path)
    {
        int count = ReadBoundedCount(reader, stream, $"{path} 的 @FILE_TAGS 数量");
        if (count == 0) return [];
        var tags = new List<string>(Math.Min(count, 64));
        for (int i = 0; i < count; i++)
        {
            string tag = reader.ReadString();
            if (string.IsNullOrWhiteSpace(tag) || tag.Any(char.IsControl))
                throw new InvalidDataException($"{path} 的 @FILE_TAGS 内容无效。");
            tags.Add(tag);
        }
        return tags.AsReadOnly();
    }

    private static void WriteKojoTexts(BinaryWriter writer, IReadOnlyList<KojoTextDecl> texts)
    {
        writer.Write(texts.Count);
        foreach (var text in texts)
        {
            writer.Write(text.Key);
            writer.Write(text.Text);
            writer.Write(text.Span.Line);
            writer.Write(text.Span.Column);
            writer.Write(text.Span.Length);
        }
    }

    private static IReadOnlyList<KojoTextDecl> ReadKojoTexts(BinaryReader reader, Stream stream, string path)
    {
        int count = ReadBoundedCount(reader, stream, $"{path} 的 @TEXT 数量", minBytesPerItem: 14);
        if (count == 0) return [];

        var texts = new List<KojoTextDecl>(Math.Min(count, 64));
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString();
            string text = reader.ReadString();
            var span = new SourceSpan(path, reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
            texts.Add(new KojoTextDecl(key, text, span));
        }
        return texts;
    }

    /// <summary>
    /// 生成零分配、零反射嵌入式 C# 源码（通过 C# 编译器直接内联为 PE <c>.rdata</c> 段的 <c>ReadOnlySpan&lt;byte&gt;</c>）。
    /// </summary>
    public static string GenerateEmbeddedCSharpSource(
        ReadOnlySpan<byte> bundleBytes,
        string namespaceName = "EraScript.Embedded",
        string className = "EmbeddedEraBundle")
    {
        var sb = new StringBuilder(bundleBytes.Length * 5 + 256);
        sb.AppendLine("// <auto-generated by EraBundle />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using EraScript.Packaging;");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(namespaceName))
        {
            sb.Append("namespace ").Append(namespaceName).AppendLine(";");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine("    public static ReadOnlySpan<byte> Data =>");
        sb.AppendLine("    [");

        const int perRow = 16;
        for (int i = 0; i < bundleBytes.Length; i += perRow)
        {
            sb.Append("        ");
            int end = Math.Min(bundleBytes.Length, i + perRow);
            for (int j = i; j < end; j++)
            {
                sb.Append("0x").Append(bundleBytes[j].ToString("X2")).Append(", ");
            }

            sb.AppendLine();
        }

        sb.AppendLine("    ];");
        sb.AppendLine();
        sb.AppendLine("    public static EraBundle Load() => EraBundle.FromBytes(Data);");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
