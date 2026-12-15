using EraScript.Attributes;
using EraScript.Kojo;
using EraScript.Runtime;

namespace EraScript.Example;

/// <summary>
/// Roslyn 源生成器示例（<c>[EraModule]</c>）：
/// 自动推导模块名为 <c>CafeApi</c>，所有兼容 public 方法自动转为 <c>snake_case</c>
/// （并自动剥离 <c>Async</c> 后缀），同时生成零反射的 <c>InstallToLua</c> / <c>RegisterToCatalog</c>。
/// </summary>
[EraModule]
public sealed partial class CafeApiModule
{
    public int CalcDrinkScore(int baseScore, int skillBonus, double moodMultiplier = 1.0) =>
        (int)Math.Clamp(Math.Round((baseScore + skillBonus) * moodMultiplier), 0, 100);

    /// <summary>
    /// 异步宿主方法：在 <c>.ers</c> 中无需写 <c>await</c>，LuaCSharp 裸机会自动挂起并在完成后恢复！
    /// 导出名为 <c>CafeApi.brew_drink(drink_name, aroma_level)</c>。
    /// </summary>
    public async ValueTask<string> BrewDrinkAsync(string drinkName, int aromaLevel, CancellationToken ct)
    {
        await Task.Delay(15, ct);
        return $"{drinkName}（香气指数 {aromaLevel}）";
    }

    [EraIgnore]
    public void InternalReset()
    {
    }
}

/// <summary>
/// Roslyn 源生成器示例（<c>[EraGlobal]</c>）：
/// 导出全局舞台演出函数：<c>bgm(track)</c>、<c>sfx(sound)</c>、<c>camera_zoom(zoom)</c>。
/// </summary>
[EraGlobal]
public sealed partial class CafeStageGlobals
{
    public List<string> Timeline { get; } = [];
    internal EraDialogueBacklog Backlog { get; } = new();

    public void Bgm(string track) => Timeline.Add($"BGM => {track}");

    public void Sfx(string sound) => Timeline.Add($"SFX => {sound}");

    public void CameraZoom(double zoom) => Timeline.Add($"CAMERA => {zoom:F2}x");
}

/// <summary>
/// Roslyn 源生成器示例（<c>[EraHostType]</c>）：
/// 自动导出 <c>GuestProfile</c> 类型与实时双向写回的代理表，
/// 在 <c>.ers</c> 中直接执行 <c>guest.coins += ...</c> 会实时同步回 C# 实例属性。
/// </summary>
[EraHostType]
public sealed partial class GuestProfile
{
    public string Name { get; set; } = "旅人";
    public int Coins { get; set; } = 300;
    public int Reputation { get; set; } = 10;
    public int Visits { get; set; }

    [EraIgnore]
    public string InternalSessionToken { get; set; } = "secret-local-token";

    public int EarnReputation(int delta)
    {
        Reputation += delta;
        return Reputation;
    }

    [EraName("spend_coins")]
    public bool TrySpend(int amount)
    {
        if (Coins < amount) return false;
        Coins -= amount;
        return true;
    }
}

/// <summary>仅收集此示例程序集内声明的绑定。宿主仍显式选择安装时机并提供实例。</summary>
[EraRegistry]
public static partial class CafeRegistry
{
    internal static (CafeStageGlobals Stage, GuestProfile Guest) Install(EraRuntime rt)
    {
        RegisterToCatalog(rt.Compiler.Catalog);
        var stage = new CafeStageGlobals();
        InstallToLua(rt.State, new CafeApiModule(), stage);
        new CafeCaptions(stage.Timeline).InstallToBackend(rt.Backend);
        new CafeCast(stage.Timeline).InstallToBackend(rt.Backend);
        new EraSceneCommands(cue => stage.Timeline.Add($"演出 {cue.Target} · {cue.Preset} · {cue.Seconds}s"))
            .InstallToBackend(rt.Backend);

        var guest = new GuestProfile { Name = "星野", Coins = 300, Reputation = 10 };
        CafeDialogue.Install(rt, guest, stage);
        rt.SetGlobal("guest", guest.ToLuaTable());
        rt.Compiler.Catalog.RegisterGlobal("guest", rt.Compiler.Catalog.NamedTypes["GuestProfile"]);
        return (stage, guest);
    }
}
