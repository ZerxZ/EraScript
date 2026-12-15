using System.Globalization;
using EraScript.Attributes;

namespace EraScript.Kojo;

/// <summary>焦点是宿主识别的取景位置。静态画面只保存目标，不保存插值进度。</summary>
public sealed record EraStageCamera(string Anchor = "center", double Zoom = 1);

/// <summary>一次有时长的演出。Target 是背景键、角色键或镜头焦点。</summary>
public sealed record EraStageCue(EraKojoStageEffect Effect, string Target, string Preset, double Seconds)
{
    public EraStageCamera? Camera =>
        Effect == EraKojoStageEffect.FrameCamera && TryNumber(Preset, out double zoom) && zoom > 0
            ? new(Target, zoom) : null;

    internal static string InvalidArguments(EraKojoStageEffect effect) => effect switch
    {
        EraKojoStageEffect.ChangeScene => "需要背景键、过渡名和非负秒数。cut 只能取 0 秒。",
        EraKojoStageEffect.FrameCamera => "需要焦点、正数倍率和非负秒数。",
        _ => "需要角色键、预设名和非负秒数。"
    };

    internal static bool IsTimed(EraKojoStageEffect effect) =>
        effect is EraKojoStageEffect.ChangeScene or EraKojoStageEffect.AnimateCharacter
            or EraKojoStageEffect.FrameCamera or EraKojoStageEffect.MoveCharacter
            or EraKojoStageEffect.ChangeExpression or EraKojoStageEffect.ChangeAppearance;

    internal static EraStageCue Create(EraKojoStageEffect effect, string target, string? preset, string? seconds) =>
        Parse(effect, target, preset, seconds) ?? throw new ArgumentException(InvalidArguments(effect));

    internal static EraStageCue? Parse(EraKojoStageEffect effect, string? target, string? preset, string? seconds)
    {
        if (!IsTimed(effect) || !IsKey(target)) return null;
        bool scene = effect == EraKojoStageEffect.ChangeScene;
        bool camera = effect == EraKojoStageEffect.FrameCamera;
        if (scene) preset ??= "cut";
        if (camera)
        {
            preset ??= "1";
            if (!TryNumber(preset, out double zoom) || zoom <= 0) return null;
        }
        if (!IsKey(preset)) return null;

        bool cut = scene && preset == "cut";
        double duration = effect switch
        {
            EraKojoStageEffect.ChangeScene when cut => 0,
            EraKojoStageEffect.ChangeScene or EraKojoStageEffect.FrameCamera => 0.35,
            EraKojoStageEffect.ChangeExpression => 0.18,
            _ => 0.3
        };
        if (seconds != null && (!TryNumber(seconds, out duration) || (cut && duration != 0))) return null;
        return new(effect, target!, preset!, duration);
    }

    private static bool TryNumber(string text, out double number) =>
        double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number)
        && double.IsFinite(number);

    internal static bool IsKey(string? value) => !string.IsNullOrEmpty(value) &&
        value.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/');

    // 形参的实际值留到绑定后再校验，其余字面量仍应在编译时报告错误。
    internal static bool ValidTemplate(EraKojoStageEffect effect, string[] args)
    {
        if (!IsTimed(effect)) return true;
        string? Literal(int index, string? placeholder)
        {
            string? value = args.ElementAtOrDefault(index);
            return value?.Contains('{') == true ? placeholder : value;
        }
        return Parse(effect, Literal(0, "_"), Literal(1, effect == EraKojoStageEffect.FrameCamera ? "1" : "_"), Literal(2, null)) is not null;
    }
}
