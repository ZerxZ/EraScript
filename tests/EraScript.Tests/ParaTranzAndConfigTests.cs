using EraScript.Diagnostics;
using EraScript.Localization;
using EraScript.Runtime;
using Lua;
using Xunit;

namespace EraScript.Tests;

public sealed class ParaTranzAndConfigTests
{
    [Fact]
    public async Task DefaultsAndCharaConfig_MergesAddTalents_And_RegistersIntoConfigRegistry()
    {
        using var rt = new EraRuntime().UseCoreStd();
        rt.Compiler.Catalog.AddTalents("DUELIST", "SPELLCASTER", "DARK_MAGICIAN");

        string code = """
            defaults()
                set_starting_lp(8000)
                set_talents("DUELIST")

            chara("dark_magician_girl")
                set_id(101)
                set_name("黑魔导女孩")
                add_talents("SPELLCASTER", "DARK_MAGICIAN")
                set_greeting("师父叫我来帮忙啦！")
            """;

        await rt.ExecuteAsync(code, "characters/dmg.erc");

        var entry = rt.Configs.Find("chara", "dark_magician_girl");
        Assert.NotNull(entry);
        Assert.Equal(101, entry!.Data["id"].Read<double>());
        Assert.Equal(8000, entry.Data["starting_lp"].Read<double>());
        Assert.Equal("黑魔导女孩", entry.Data["name"].Read<string>());

        var talents = entry.Data["talents"].Read<LuaTable>();
        Assert.Equal(3, talents.ArrayLength);
        Assert.Equal("DUELIST", talents[1].Read<string>());
        Assert.Equal("SPELLCASTER", talents[2].Read<string>());
        Assert.Equal("DARK_MAGICIAN", talents[3].Read<string>());
    }

    [Fact]
    public void ParaTranzExtractor_ExtractsDialogueAndConfigText_RoundTripsJson_And_ValidatesTags()
    {
        var compiler = new EraCompiler();
        string ercCode = """
            chara("dark_magician_girl")
                set_name("黑魔导女孩")
                set_desc("活泼开朗的魔导少女。")
            """;

        string ersCode = """
            @Talk(priority: 200)
            function morning_talk(dmg: Chara) {
                dmg.smile("早安，{player_name}！[shake]今天也要加油[/shake]哦！")
                nar("系统提示：获得 {dp} DP。")
            }
            """;

        var compiledErc = compiler.Compile(ercCode, "data/chara/dmg.erc");
        Assert.True(compiledErc.Success, string.Join("; ", compiledErc.Diagnostics));
        var compiled = compiler.Compile(ersCode, "scripts/dmg/morning.ers");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

        var entries = compiledErc.ParaTranzEntries.Concat(compiled.ParaTranzEntries).ToList();
        Assert.Equal(4, entries.Count);
        Assert.Contains(entries, e => e.Key == "chara.dark_magician_girl.name" && e.Original == "黑魔导女孩");
        Assert.Contains(entries, e => e.Key == "chara.dark_magician_girl.desc" && e.Original == "活泼开朗的魔导少女。");
        Assert.Contains(entries, e => e.Context.Contains("speaker: dmg | expr: smile") && e.Original.Contains("{player_name}"));
        Assert.Contains(entries, e => e.Context.Contains("speaker: nar") && e.Original.Contains("{dp}"));

        // JSON 序列化与反序列化往返一致
        string json = ParaTranzExtractor.ToJson(entries);
        var roundTripped = ParaTranzExtractor.FromJson(json);
        Assert.Equal(entries.Count, roundTripped.Count);
        Assert.Equal(entries[0].Original, roundTripped[0].Original);

        // 占位符 {name} 或句内标签 [...] 括号不匹配时，编译器自动发出 ERA302 / ERA303 告警
        string brokenTags = """
            function broken(dmg: Chara) {
                dmg.smile("多余右括号 } 与未闭合标签 [shake")
            }
            """;
        var brokenCompiled = compiler.Compile(brokenTags, "broken_tags.ers");
        Assert.True(brokenCompiled.Success);
        Assert.Contains(brokenCompiled.Diagnostics, d => d.Code == "ERA302" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(brokenCompiled.Diagnostics, d => d.Code == "ERA303" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void ParaTranzExtractor_IgnoresNonCharacterModuleCalls_And_DeduplicatesRepeatedKeys()
    {
        using var rt = new EraRuntime().UseCoreStd();
        rt.Compiler.Catalog.AddTalents("DUELIST", "SPELLCASTER", "DARK_MAGICIAN");
        string code = """
            class Logger {
                public log(msg: string) {}
            }

            function talk_and_compute(dmg: Chara) {
                const up = Str.upper("should_not_be_extracted")
                const has = Str.contains(up, "SHOULD")
                const logger = new Logger()
                logger.log("internal_debug_log")
                dmg.smile("重复台词")
                dmg.smile("重复台词")
            }
            """;

        var compiled = rt.Compiler.Compile(code, "scripts/filter_check.ers");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics));

        // 仅提取角色 dmg.smile 的 2 条台词，绝不把 Str.upper / Str.contains / logger.log 误提为词条
        Assert.Equal(2, compiled.ParaTranzEntries.Count);
        Assert.All(compiled.ParaTranzEntries, e => Assert.Equal("重复台词", e.Original));
        Assert.NotEqual(compiled.ParaTranzEntries[0].Key, compiled.ParaTranzEntries[1].Key);
        Assert.EndsWith("_2", compiled.ParaTranzEntries[1].Key);
    }

    [Fact]
    public void EraCompiler_InvalidatesCache_WhenHostTypeCatalogMutates()
    {
        var compiler = new EraCompiler();
        string code = """
            function check(dmg: Chara): bool {
                return dmg.talents.custom_star_talent
            }
            """;

        // 1. 首次编译：custom_star_talent 未注册，报错 ERA207
        var first = compiler.Compile(code, "cache_test.ers", useCache: true);
        Assert.False(first.Success);
        Assert.Contains(first.Diagnostics, d => d.Code == "ERA207");

        // 2. 动态向 Catalog 添加素質后再次编译同一份源码：必须感知 Catalog 版本变化而非命中过期缓存
        compiler.Catalog.AddTalents("custom_star_talent");
        var second = compiler.Compile(code, "cache_test.ers", useCache: true);
        Assert.True(second.Success, string.Join("; ", second.Diagnostics));
    }

    [Fact]
    public async Task LocalizationCodec_RoundTrips_Po_Csv_Tsv_GodotCsv_And_ValidatesTranslations()
    {
        var entries = new List<ParaTranzEntry>
        {
            new(
                "dmg.morning.001",
                "早安，{player_name}！\n[shake]\"今天，也要加油\"[/shake]\t哦！",
                "Good morning, {player_name}!\n[shake]\"Let's do our best, today\"[/shake]\t!",
                "speaker: dmg | expr: smile | file: scripts/dmg.ers:12",
                Stage: 1),
            new(
                "chara.dmg.name",
                "黑魔导女孩",
                "Dark Magician Girl",
                "chara: dmg | field: name",
                Stage: 2),
        };

        // 1. GNU Gettext .po 往返
        string po = LocalizationCodec.ToPo(entries, "en");
        Assert.Contains("msgctxt \"dmg.morning.001\"", po);
        Assert.Contains("#. speaker: dmg | expr: smile", po);
        var fromPo = LocalizationCodec.FromPo(po);
        Assert.Equal(2, fromPo.Count);
        Assert.Equal(entries[0].Key, fromPo[0].Key);
        Assert.Equal(entries[0].Original, fromPo[0].Original);
        Assert.Equal(entries[0].Translation, fromPo[0].Translation);
        Assert.Equal(entries[0].Context, fromPo[0].Context);
        Assert.Equal(1, fromPo[0].Stage);

        // 2. RFC 4180 .csv 往返（含换行、引号与逗号）
        string csv = LocalizationCodec.ToCsv(entries);
        var fromCsv = LocalizationCodec.FromCsv(csv);
        Assert.Equal(2, fromCsv.Count);
        Assert.Equal(entries[0].Original, fromCsv[0].Original);
        Assert.Equal(entries[0].Translation, fromCsv[0].Translation);
        Assert.Equal(2, fromCsv[1].Stage);

        // 3. .tsv 往返（含 \t 与 \n 转义）
        string tsv = LocalizationCodec.ToTsv(entries);
        var fromTsv = LocalizationCodec.FromTsv(tsv);
        Assert.Equal(2, fromTsv.Count);
        Assert.Equal(entries[0].Original, fromTsv[0].Original);
        Assert.Equal(entries[0].Translation, fromTsv[0].Translation);

        // 4. Godot 4 原生 CSV 往返
        string godotCsv = LocalizationCodec.ToGodotCsv(entries, "zh_CN", "en");
        Assert.StartsWith("keys,zh_CN,en", godotCsv);
        var fromGodot = LocalizationCodec.FromGodotCsv(godotCsv);
        Assert.Equal(2, fromGodot.Count);
        Assert.Equal("Dark Magician Girl", fromGodot[1].Translation);

        // 5. 译文占位符与标签一致性校验
        Assert.Empty(LocalizationCodec.ValidateTranslations(entries));
        var brokenTrans = new[]
        {
            entries[0] with { Translation = "Good morning! Missing placeholder and tag." }
        };
        var valDiags = LocalizationCodec.ValidateTranslations(brokenTrans);
        Assert.Contains(valDiags, d => d.Code == "ERA302");
        Assert.Contains(valDiags, d => d.Code == "ERA303");

        // 6. EraWorkspace 一键同时导出 JSON / PO / CSV / TSV / GodotCsv
        string outDir = Path.Combine(Path.GetTempPath(), $"erascript_i18n_{Guid.NewGuid():N}");
        try
        {
            var ws = Workspace.EraWorkspace.Create("i18n_pack", new Workspace.EraWorkspaceOptions
            {
                OutputDirectory = outDir,
            });
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.ParaTranzJson);
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GettextPo);
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.Csv);
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.Tsv);
            ws.Options.ExportLocalizationFormats.Add(LocalizationFormat.GodotCsv);
            ws.AddBuildString("data/dmg.erc", """
                chara("dmg")
                    set_name("黑魔导女孩")
                """);
            ws.AddBuildString("talk.ers", """
                function hi(dmg: Chara) { dmg.smile("你好，{player_name}！") }
                """);

            var report = await ws.BuildAsync();
            Assert.True(report.Success);
            Assert.NotNull(report.ExportedLocalizationPaths);
            Assert.Equal(5, report.ExportedLocalizationPaths!.Count);
            foreach (var (_, path) in report.ExportedLocalizationPaths)
            {
                Assert.True(File.Exists(path), $"应导出本地化文件: {path}");
            }
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }
}
