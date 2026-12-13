using System.IO;
using System.Text.Json;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.Views;

/// <summary>预设展开后的开关表。channel 拿它决定哪些效果参与本帧。</summary>
internal readonly record struct StagePresetProfile(
    bool Snow,
    bool Stardust,
    bool Firework,
    bool LyricBurst,
    PvOverlayModules Overlay,
    StageTemplateStyle? Template = null,
    PvShowStyle? Show = null)
{
    public static readonly StagePresetProfile Empty = new(false, false, false, false, PvOverlayModules.None);

    public static StagePresetProfile Of(StageFx preset) => preset switch
    {
        StageFx.Winter => new StagePresetProfile(true, false, false, false, PvOverlayModules.None),
        StageFx.NightLyric => new StagePresetProfile(false, true, false, false, PvOverlayModules.EdgeGlow),
        StageFx.PvEnergetic => new StagePresetProfile(false, false, true, false,
            PvOverlayModules.HudFrame | PvOverlayModules.SpeedLines | PvOverlayModules.ScanLines |
            PvOverlayModules.Shockwave | PvOverlayModules.EdgeGlow | PvOverlayModules.Sweep |
            PvOverlayModules.Ticks | PvOverlayModules.Spectrum),
        StageFx.Cyber => new StagePresetProfile(false, false, false, true,
            PvOverlayModules.PerspectiveGrid | PvOverlayModules.HudFrame | PvOverlayModules.ScanLines |
            PvOverlayModules.Shockwave | PvOverlayModules.Sweep | PvOverlayModules.Ticks |
            PvOverlayModules.SpeedLines),
        StageFx.Pop => new StagePresetProfile(false, false, false, true,
            PvOverlayModules.Halftone | PvOverlayModules.SpeedLines | PvOverlayModules.Shockwave),
        StageFx.Cinema => new StagePresetProfile(false, false, false, false,
            PvOverlayModules.Vignette | PvOverlayModules.Letterbox |
            PvOverlayModules.EdgeGlow | PvOverlayModules.Sweep),
        StageFx.Hysteric => new StagePresetProfile(false, false, false, false,
            PvOverlayModules.None, StageTemplateStyle.Hysteric),
        StageFx.PopStripes => new StagePresetProfile(false, false, false, false,
            PvOverlayModules.None, StageTemplateStyle.PopStripes),
        StageFx.Blueprint => new StagePresetProfile(false, false, false, true,
            PvOverlayModules.None, StageTemplateStyle.Blueprint),
        StageFx.Ruler => new StagePresetProfile(false, false, false, false,
            PvOverlayModules.None, StageTemplateStyle.Ruler),
        // 全息自带一圈环，D3D 只补边角那点 HUD 味和两侧星尘，中间留给封面和歌词
        StageFx.HoloScope => new StagePresetProfile(false, true, false, false,
            PvOverlayModules.HudFrame | PvOverlayModules.Ticks | PvOverlayModules.EdgeGlow,
            null, PvShowStyle.HoloScope),
        // 警戒线的带子、字、频谱都在 WPF 那边，D3D 只补一层扫描线、顶刻度、边光和重音拉伸线
        StageFx.CrimeScene => new StagePresetProfile(false, false, false, false,
            PvOverlayModules.ScanLines | PvOverlayModules.Ticks |
            PvOverlayModules.EdgeGlow | PvOverlayModules.SpeedLines),
        _ => Empty
    };

    /// <summary>
    /// WPF 那边已经常驻同类演出的曲目，D3D 这边不再叠一层，否则同一种东西会同时画两遍：
    /// snowhalation 的 WPF 两层飘雪、雨字曲的 WPF 斜雨、打上花火的 WPF 歌词菊花烟花。
    /// 关键词口径跟 ShowEffectLayer 的标题匹配保持一致。
    /// </summary>
    public static StagePresetProfile Reconcile(string title, StagePresetProfile profile)
    {
        if (string.IsNullOrWhiteSpace(title)) return profile;

        if (title.Contains("snowhalation", StringComparison.OrdinalIgnoreCase))
            profile = profile with { Snow = false };

        if (title.Contains("雨", StringComparison.Ordinal))
            profile = profile with { Stardust = false };

        if (title.Contains("打上花火", StringComparison.Ordinal))
            profile = profile with { Firework = false };

        return profile;
    }
}

/// <summary>
/// 按曲目挑预设。配置在 %LOCALAPPDATA%\DimensionalRadio\effects.json，形如
/// { "default": "NightLyric", "tracks": { "snowhalation": "Winter" } }
/// tracks 的 key 是标题包含匹配，不分大小写；没有配置文件或没命中就走 default，default 缺省是 None。
/// 套装自己带了特效时以套装为准，这份配置只在不带特效的套装里生效。
/// </summary>
internal sealed class StagePresetCatalog
{
    private readonly StageFx _fallback;
    private readonly List<KeyValuePair<string, StageFx>> _tracks;

    private StagePresetCatalog(StageFx fallback, List<KeyValuePair<string, StageFx>> tracks)
    {
        _fallback = fallback;
        _tracks = tracks;
    }

    public static StagePresetCatalog Load()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DimensionalRadio", "effects.json");

        if (!File.Exists(path))
        {
            RadioLog.Info("特效预设：没有 effects.json，全部按 None");
            return new StagePresetCatalog(StageFx.None, []);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;

            var fallback = StageFx.None;
            if (root.TryGetProperty("default", out var defaultNode) &&
                Enum.TryParse<StageFx>(defaultNode.GetString(), true, out var parsedDefault))
            {
                fallback = parsedDefault;
            }

            var tracks = new List<KeyValuePair<string, StageFx>>();
            if (root.TryGetProperty("tracks", out var trackNode) && trackNode.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in trackNode.EnumerateObject())
                {
                    if (Enum.TryParse<StageFx>(entry.Value.GetString(), true, out var preset) &&
                        preset != StageFx.None)
                    {
                        tracks.Add(new KeyValuePair<string, StageFx>(
                            entry.Name.ToLowerInvariant(), preset));
                    }
                }
            }

            RadioLog.Info($"特效预设：默认 {fallback}，曲目覆盖 {tracks.Count} 条");
            return new StagePresetCatalog(fallback, tracks);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("特效预设：effects.json 读不动，按 None 走", exception);
            return new StagePresetCatalog(StageFx.None, []);
        }
    }

    public StageFx Resolve(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return StageFx.None;

        var lower = title.ToLowerInvariant();
        foreach (var (key, preset) in _tracks)
            if (lower.Contains(key, StringComparison.Ordinal)) return preset;

        return _fallback;
    }
}
