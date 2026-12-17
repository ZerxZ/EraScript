using System.Text;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.CodeGen;
using EraScript.Kojo;
using EraScript.Packaging;
using EraScript.Runtime;
using EraScript.Runtime.Abstractions;
using EraScript.Serialization;
using EraScript.Workspace;
using Xunit;

namespace EraScript.Tests;

[EraSerializable]
internal sealed partial record EvolvableSaveV2(int Level, int Difficulty = 2)
{
    public required string Name { get; init; }
    public string Theme { get; init; } = "starlight";
    public int MaxSlots { get; init; } = 8;
    public ulong Mask { get; init; } = 7;
    public List<string> Badges { get; init; } = ["starter"];
    public int Bonus { get; set; } = 50;
}

/// <summary>
/// P5 存档、书签、离线包与序列化 DTO 的跨版本兼容边界契约测试。
/// </summary>
public sealed class SaveCompatibilityTests
{
    [Fact]
    public async Task StoryState_RestoresLegacySnapshot_KeepsRetiredFields_AndSeedsNewDefaultsAcrossBackends()
    {
        const string chapterV2 = """
            @STATE visits = 0
            @STATE ratio = 1.5
            @STATE unlocked_v2 = true
            @TALK
            @KOJO enter
                @SET visits = visits + 1
                mei: visits={visits} ratio={ratio} v2={unlocked_v2}
            """;

        // 旧版存档：缺少新增字段 unlocked_v2、保留已移除章节字段 retired_flag、ratio 原以整数保存
        const string legacyJson = """{"retired_flag":true,"visits":4,"ratio":2}""";
        var parsed = EraStorySnapshot.FromJson(legacyJson);

        // 零反射 ToJson 必须按序稳定输出且往返无损
        string canonical = EraStorySnapshot.ToJson(parsed);
        Assert.Equal("""{"ratio":2,"retired_flag":true,"visits":4}""", canonical);
        Assert.Equal(parsed, EraStorySnapshot.FromJson(canonical));

        // 1. EraRuntime + 4 大 EraEngine 后端一致验证：先读旧档再加载新版章节
        await VerifyOnSessionAsync(new EraRuntime(), isRuntime: true);
        foreach (var backend in KojoStageTests.Backends())
        {
            await VerifyOnSessionAsync(new EraEngine(backend), isRuntime: false);
        }

        async Task VerifyOnSessionAsync(IDisposable host, bool isRuntime)
        {
            using (host)
            {
                if (isRuntime)
                {
                    var rt = (EraRuntime)host;
                    rt.SetCharacter("mei", new Lua.LuaTable());
                    rt.StoryState.Restore(parsed);
                    await rt.LoadKojoAsync(chapterV2, "ch2.erk");
                    await rt.Hooks.InvokeAsync(rt.State, "Talk");
                    Assert.Equal("visits=5 ratio=2 v2=true", Assert.Single(rt.SayHistory).Text);
                    var next = rt.StoryState.Capture();
                    Assert.Equal(5, Convert.ToInt32(next["visits"]));
                    Assert.Equal(true, next["retired_flag"]);
                    Assert.Equal(true, next["unlocked_v2"]);
                }
                else
                {
                    var engine = (EraEngine)host;
                    engine.SetCharacter("mei", engine.Backend.CreateTable());
                    engine.StoryState.Restore(parsed);
                    await engine.LoadKojoAsync(chapterV2, "ch2.erk");
                    await engine.InvokeHooksAsync("Talk");
                    Assert.Equal("visits=5 ratio=2 v2=true", Assert.Single(engine.SayHistory).Text);
                    var next = engine.StoryState.Capture();
                    Assert.Equal(5, Convert.ToInt32(next["visits"]));
                    Assert.Equal(true, next["retired_flag"]);
                    Assert.Equal(true, next["unlocked_v2"]);
                }
            }
        }
    }

    [Fact]
    public async Task StoryState_RejectsTypeMismatchedLegacySaveBeforeAndAfterChapterLoadWithoutCorruptingState()
    {
        const string chapter = """
            @STATE visits = 0
            @STATE flag = false
            @TALK
            @KOJO check
                @SET visits = visits + 1
            """;

        foreach (var backend in KojoStageTests.Backends())
        {
            using var engine = new EraEngine(backend);

            // 场景 A：先读入字段类型不兼容的旧档，再加载章节时报错且不破坏状态
            engine.StoryState.Restore(new Dictionary<string, object> { ["flag"] = "legacy_string" });
            var loadError = await Record.ExceptionAsync(async () => await engine.LoadKojoAsync(chapter, "ch.erk"));
            Assert.NotNull(loadError);

            // 场景 B：重新恢复合法存档、成功加载并执行后，再喂入坏存档必须原子回滚
            engine.StoryState.Restore(new Dictionary<string, object> { ["visits"] = 3L, ["flag"] = true });
            await engine.LoadKojoAsync(chapter, "ch.erk");
            await engine.InvokeHooksAsync("Talk");
            Assert.Equal(4, Convert.ToInt32(engine.StoryState.Capture()["visits"]));

            Assert.Throws<ArgumentException>(() => engine.StoryState.Restore(new Dictionary<string, object>
            {
                ["visits"] = 99L,
                ["flag"] = "bad_type"
            }));

            // 校验失败不得部分改写 visits
            var intact = engine.StoryState.Capture();
            Assert.Equal(4, Convert.ToInt32(intact["visits"]));
            Assert.Equal(true, intact["flag"]);
        }
    }

    [Fact]
    public void StageBookmark_RestoresLegacyPreCameraPreAppearanceJson_AndRejectsIncompatibleSaves()
    {
        // 旧版 v1 存档：不含 Camera 与 Appearance 字段，另带未来补丁扩展字段 SavedAt
        const string legacyJson = """
            {
              "Version": 1,
              "Scope": "cafe/opening",
              "Revision": "rev-1",
              "NextLine": 2,
              "SavedAt": "2026-01-01T00:00:00Z",
              "State": {
                "Actors": {
                  "aria": { "Expression": "smile", "Position": "left", "IsSpeaking": true }
                },
                "Text": "欢迎光临",
                "Background": "cafe_morning"
              }
            }
            """;

        Assert.True(EraStageBookmark.TryRead(legacyJson, "cafe/opening", "rev-1", lineCount: 5, out var restored));
        Assert.Equal(2, restored.NextLine);
        Assert.Equal("欢迎光临", restored.State.Text);
        Assert.Equal("center", restored.State.Camera.Anchor);
        Assert.Equal(1.0, restored.State.Camera.Zoom);
        Assert.Equal("default", restored.State.Actors["aria"].Appearance);
        Assert.Equal("smile", restored.State.Actors["aria"].Expression);

        // 版本不兼容、修订漂移、越界、显式 null Camera/Appearance、非法缩放、格式损坏均安全返回 false
        Assert.False(EraStageBookmark.TryRead(legacyJson.Replace("\"Version\": 1", "\"Version\": 2"), "cafe/opening", "rev-1", 5, out _));
        Assert.False(EraStageBookmark.TryRead(legacyJson.Replace("\"Version\": 1", "\"Version\": 0"), "cafe/opening", "rev-1", 5, out _));
        Assert.False(EraStageBookmark.TryRead(legacyJson, "cafe/opening", "rev-2", 5, out _));
        Assert.False(EraStageBookmark.TryRead(legacyJson, "cafe/other", "rev-1", 5, out _));
        Assert.False(EraStageBookmark.TryRead(legacyJson, "cafe/opening", "rev-1", lineCount: 1, out _));
        Assert.False(EraStageBookmark.TryRead("""{"Version":1,"Scope":"s","Revision":"r","NextLine":0,"State":{"Actors":{},"Text":"","Camera":null}}""", "s", "r", 1, out _));
        Assert.False(EraStageBookmark.TryRead("""{"Version":1,"Scope":"s","Revision":"r","NextLine":0,"State":{"Actors":{},"Text":"","Camera":{"Anchor":"center","Zoom":0}}}""", "s", "r", 1, out _));
        Assert.False(EraStageBookmark.TryRead("""{"Version":1,"Scope":"s","Revision":"r","NextLine":0,"State":{"Actors":{"aria":{"Expression":"smile","Appearance":null}},"Text":""}}""", "s", "r", 1, out _));
        Assert.False(EraStageBookmark.TryRead("{truncated", "s", "r", 1, out _));
        Assert.False(EraStageBookmark.TryRead(new string(' ', 1024 * 1024 + 1), "s", "r", 1, out _));
    }

    [Fact]
    public async Task DialogueCursor_ResumesMidLine_AndResetsOnStaleScriptOrInvalidBookmark()
    {
        using var vm = new EraRuntime();
        var player = new EraDialoguePlayer(vm.Backend);
        var original = player.Plan("第一段[-]第二段", new Lua.LuaTable { ["id"] = "line1" });
        var cursor = new EraDialogueCursor(original, "scene1");
        Assert.True(await cursor.PlayNextAsync((_, _) => ValueTask.CompletedTask)); // Voice
        Assert.True(await cursor.PlayNextAsync((_, _) => ValueTask.CompletedTask)); // Text "第一段"
        var bookmark = cursor.Capture();
        Assert.Equal("第一段", cursor.DisplayedText);

        // 相同计划（含原文 ContentKey）恢复到同一节拍
        var resumed = new EraDialogueCursor(original, "scene1", bookmark);
        Assert.True(resumed.Restored);
        Assert.Equal("第一段", resumed.DisplayedText);

        // 剧本正文改动后旧书签失效，安全重置到开头
        var revised = player.Plan("改写后的第一段[-]第二段", new Lua.LuaTable { ["id"] = "line1" });
        var reset = new EraDialogueCursor(revised, "scene1", bookmark);
        Assert.False(reset.Restored);
        Assert.Equal("", reset.DisplayedText);

        // 非法边界（NextStep == Count 但 Read == false、越界负数）安全重置
        Assert.False(new EraDialogueCursor(original, "scene1", new EraDialogueBookmark(bookmark.Key, original.Steps.Count, Read: false)).Restored);
        Assert.False(new EraDialogueCursor(original, "scene1", new EraDialogueBookmark(bookmark.Key, -1, Read: false)).Restored);
    }

    [Fact]
    public async Task EraBundle_LoadsLegacyV1V2V3AndCurrentV4AcrossRuntimes_AndRejectsCorruptPayloads()
    {
        var compiled = new EraCompiler().Compile("legacy_answer = 42", "scripts/answer.ers");
        Assert.True(compiled.Success);

        // 分别构造真实线格式的 v1 / v2 / v3 历史二进制包，并验证新运行时可无损读取和执行
        foreach (byte legacyVersion in new byte[] { 1, 2, 3 })
        {
            byte[] raw = WriteLegacyBundle(legacyVersion, "legacy_ws", LuaTarget.Lua54, "scripts/answer.ers", compiled.LuaCode);
            var bundle = EraBundle.FromBytes(raw);
            Assert.Equal("legacy_ws", bundle.WorkspaceName);
            Assert.Equal(LuaTarget.Lua54, bundle.TargetLua);
            var entry = Assert.Single(bundle.Entries);
            Assert.Equal("scripts/answer.ers", entry.VirtualPath);
            Assert.Empty(entry.FileTags);
            if (legacyVersion == 1) Assert.Empty(entry.KojoTexts);
            else Assert.Equal("旧台词", Assert.Single(entry.KojoTexts).Text);
            Assert.Equal(legacyVersion >= 3, entry.IsFragmentLibrary);

            using var rt = new EraRuntime();
            await rt.LoadBundleAsync(bundle);
            var exports = rt.GetGlobal("legacy_answer");
            Assert.Equal(42, Convert.ToInt32(exports.Read<double>()));

            foreach (var backend in KojoStageTests.Backends())
            {
                using var engine = new EraEngine(backend);
                await engine.LoadBundleAsync(bundle);
                Assert.Equal(42, Convert.ToInt32(engine.Backend.GetGlobal("legacy_answer")));
            }
        }

        // 确认损坏头、未知版本、非法枚举、负数/超大计数、截断与末尾垃圾字节全部抛出 InvalidDataException
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes("NOPE\x01\x00"u8));
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes("ERAB\x00\x04\x00\x00\x00\x00\x00"u8));
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes("ERAB\x63\x04\x00\x00\x00\x00\x00"u8));

        // 非法 LuaTarget (0xFF)
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes(BuildRawHeader(version: 1, target: 0xFF, ws: "w", count: 0)));
        // 超大恶意条目计数（不应触发 OOM，必须抛出 InvalidDataException）
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes(BuildRawHeader(version: 1, target: (byte)LuaTarget.Lua54, ws: "w", count: int.MaxValue)));
        // 负数条目计数
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes(BuildRawHeader(version: 1, target: (byte)LuaTarget.Lua54, ws: "w", count: -1)));

        // 截断的有效包与追加末尾垃圾字节的有效包
        byte[] validV1 = WriteLegacyBundle(1, "ws", LuaTarget.Lua54, "a.ers", "return {}");
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes(validV1.AsSpan(0, validV1.Length - 2)));
        Assert.Throws<InvalidDataException>(() => EraBundle.FromBytes([.. validV1, 0xDE, 0xAD]));
    }

    [Fact]
    public void EraSerializable_LegacyTableWithMissingFieldsAndExtraKeys_PreservesNewDefaultsAcrossAllBackends()
    {
        foreach (var backend in KojoStageTests.Backends())
        {
            using (backend)
            {
                // 模拟旧版 v1 存档表：只含 level / name 和已废弃字段 old_removed_key，缺少全部 v2 新增字段
                var legacyTable = backend.CreateTable(new Dictionary<string, object?>
                {
                    ["level"] = 12,
                    ["name"] = "aria",
                    ["old_removed_key"] = "ignored_safely"
                });

                var loaded = EraSerializer.Deserialize<EvolvableSaveV2>(legacyTable, backend);
                Assert.Equal(12, loaded.Level);
                Assert.Equal(2, loaded.Difficulty);
                Assert.Equal("aria", loaded.Name);
                Assert.Equal("starlight", loaded.Theme);
                Assert.Equal(8, loaded.MaxSlots);
                Assert.Equal(7UL, loaded.Mask);
                Assert.Equal(["starter"], loaded.Badges);
                Assert.Equal(50, loaded.Bonus);

                // 当新字段确实存在于存档中时，正常覆写默认值并完整往返
                var updated = loaded with { Theme = "midnight", MaxSlots = 16, Mask = ulong.MaxValue, Badges = ["ace", "vip"], Bonus = 99 };
                var roundTripped = EraSerializer.Deserialize<EvolvableSaveV2>(EraSerializer.Serialize(updated, backend), backend);
                Assert.Equal("midnight", roundTripped.Theme);
                Assert.Equal(16, roundTripped.MaxSlots);
                Assert.Equal(ulong.MaxValue, roundTripped.Mask);
                Assert.Equal(["ace", "vip"], roundTripped.Badges);
                Assert.Equal(99, roundTripped.Bonus);
            }
        }
    }

    private static byte[] BuildRawHeader(byte version, byte target, string ws, int count)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("ERAB"u8);
        bw.Write(version);
        bw.Write(target);
        bw.Write(ws);
        bw.Write(count);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] WriteLegacyBundle(byte version, string wsName, LuaTarget target, string vPath, string luaCode)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write("ERAB"u8);
        bw.Write(version);
        bw.Write((byte)target);
        bw.Write(wsName);
        bw.Write(1);
        bw.Write(vPath);
        bw.Write((byte)EraFileKind.Script);
        bw.Write(luaCode);
        bw.Write(1);
        bw.Write(1);
        bw.Write(1);
        bw.Write(1);
        bw.Write(0);
        if (version >= 2)
        {
            bw.Write(1);
            bw.Write("hello");
            bw.Write("旧台词");
            bw.Write(1);
            bw.Write(1);
            bw.Write(3);
        }
        if (version >= 3) bw.Write(true);
        bw.Flush();
        return ms.ToArray();
    }
}
