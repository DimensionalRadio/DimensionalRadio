using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Show;

/// <summary>演出背景从哪儿来。</summary>
public enum ShowBackgroundSource
{
    /// <summary>透出桌面壁纸，演出只叠内容。</summary>
    Wallpaper,

    /// <summary>用当前封面生成一层模糊氛围。</summary>
    Artwork,

    /// <summary>深色玻璃底，不依赖壁纸。</summary>
    Glass
}

/// <summary>一套演出的完整配置。内置套装只读，用户副本可改。</summary>
public sealed record ShowPreset(
    string Id,
    string Name,
    string EnglishName,
    string Description,
    string Accent,
    ShowBackgroundSource Background,
    bool ShowCover,
    bool ShowLyrics,
    bool ShowProgress,
    double ContentScale,
    double Opacity,
    double BackgroundOpacity = 1.0,
    bool IsBuiltIn = true,
    StageFx StageFx = StageFx.None,
    StageLayout Layout = StageLayout.Classic,
    ShowScene? Scene = null,
    string? Author = null,
    string? Version = null);

/// <summary>演出的可调项，页面和设置文件之间只搬这一份。</summary>
public sealed record ShowOptions(
    string PresetId,
    bool Enabled,
    IReadOnlyList<int> MonitorIndexes,
    ShowBackgroundSource Background,
    bool ShowCover,
    bool ShowLyrics,
    bool ShowProgress,
    double ContentScale,
    double Opacity,
    double BackgroundOpacity,
    string SpectrumStyle,
    bool BlockDesktop,
    double EffectOpacity = 1.0,
    bool ShowLyricsTranslation = true,
    bool ShowLyricsRomanization = true,
    bool ShowStageHeader = true,
    string VinylColor = ShowVinylColors.Default)
{
    public static ShowOptions From(RadioSettings settings) => new(
        settings.ShowPresetId,
        settings.ShowEnabled,
        settings.EffectiveShowMonitors(),
        settings.ShowBackground,
        settings.ShowCover,
        settings.ShowLyrics,
        settings.ShowProgress,
        settings.ShowContentScale,
        settings.ShowOpacity,
        settings.ShowBackgroundOpacity,
        settings.ShowSpectrumStyle,
        settings.ShowBlockDesktop,
        settings.ShowEffectOpacity,
        settings.ShowLyricsTranslation,
        settings.ShowLyricsRomanization,
        settings.ShowStageHeader,
        ShowVinylColors.Normalize(settings.ShowVinylColor));
}

/// <summary>内置套装。以后外部套装接插件时，这里换成注册表即可。</summary>
public static class ShowCatalog
{
    public static ShowPreset StarTrail { get; } = new(
        "star-trail",
        "星轨",
        "STAR TRAIL",
        "封面、歌词和进度组成的桌面演出",
        "#7FB6FF",
        ShowBackgroundSource.Artwork,
        true,
        true,
        true,
        1.3,
        1.0);

    public static ShowPreset VinylSession { get; } = new(
        "vinyl-session",
        "唱片",
        "VINYL SESSION",
        "方形封面、白胶、多行歌词与实时频谱",
        "#E7C6FF",
        ShowBackgroundSource.Glass,
        true,
        true,
        true,
        1.0,
        1.0,
        1.0);

    public static ShowPreset HoloScope { get; } = new(
        "holo-scope",
        "全息",
        "HOLO SCOPE",
        "发光大环、放射频谱与切句扩散，配色跟随封面变化",
        "#5B6BFF",
        ShowBackgroundSource.Glass,
        true,
        true,
        true,
        1.0,
        1.0,
        1.0,
        true,
        StageFx.HoloScope,
        StageLayout.Holo);

    public static ShowPreset CrimeScene { get; } = new(
        "crime-scene",
        "警戒线",
        "CRIME SCENE",
        "斜向警戒带、右侧证物框与分段频谱，鼓点触发 ALERT",
        "#F5C800",
        ShowBackgroundSource.Glass,
        true,
        true,
        true,
        1.0,
        1.0,
        1.0,
        true,
        StageFx.CrimeScene,
        StageLayout.Crime);

    public static ShowPreset PopStripes { get; } = new(
        "pop-stripes",
        "波普",
        "POP STRIPES",
        "斜切彩条、错位色块与硬边排版，鼓点推动色块弹跳",
        "#2563EB",
        ShowBackgroundSource.Wallpaper,
        true,
        true,
        true,
        1.0,
        1.0,
        1.0,
        true,
        StageFx.PopStripes,
        StageLayout.Pop);

    public static IReadOnlyList<ShowPreset> BuiltIn { get; } =
        [StarTrail, VinylSession, HoloScope, CrimeScene, PopStripes];

    public static ShowPreset Default => StarTrail;
}
