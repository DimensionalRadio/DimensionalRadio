using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Show;

/// <summary>
/// 演出的设置口。舞台窗口归 App，Core 只负责把当前套装参数安全地写回设置。
/// </summary>
public sealed class ShowRuntime
{
    private readonly RadioRuntime _runtime;

    public ShowRuntime(RadioRuntime runtime)
    {
        _runtime = runtime;
    }

    public ShowPreset Definition => Resolve(_runtime.Settings.ShowPresetId, _runtime.Settings);

    public IReadOnlyList<ShowPreset> Presets =>
        [.. ShowCatalog.BuiltIn, .. _runtime.Settings.ShowPresets];

    public ShowOptions Options => ShowOptions.From(_runtime.Settings);

    /// <summary>切到指定套装，并把它的参数铺到当前设置上。</summary>
    public ShowPreset Select(string id)
    {
        var settings = _runtime.Settings.Clone();
        var preset = Resolve(id, settings);

        settings.ShowPresetId = preset.Id;
        settings.ShowBackground = preset.Background;
        settings.ShowCover = preset.ShowCover;
        settings.ShowLyrics = preset.ShowLyrics;
        settings.ShowProgress = preset.ShowProgress;
        settings.ShowContentScale = preset.ContentScale;
        settings.ShowOpacity = preset.Opacity;
        settings.ShowBackgroundOpacity = preset.BackgroundOpacity;

        _runtime.UpdateSettings(settings);
        return preset;
    }

    public void Save(ShowOptions options)
    {
        var settings = _runtime.Settings.Clone();

        settings.ShowPresetId = options.PresetId;
        settings.ShowEnabled = options.Enabled;
        settings.ShowMonitor = Math.Max(0, options.MonitorIndex);
        settings.ShowBackground = options.Background;
        settings.ShowCover = options.ShowCover;
        settings.ShowLyrics = options.ShowLyrics;
        settings.ShowLyricsTranslation = options.ShowLyricsTranslation;
        settings.ShowLyricsRomanization = options.ShowLyricsRomanization;
        settings.ShowStageHeader = options.ShowStageHeader;
        settings.ShowProgress = options.ShowProgress;
        settings.ShowContentScale = Math.Clamp(options.ContentScale, 0.7, 1.3);
        settings.ShowOpacity = Math.Clamp(options.Opacity, 0.35, 1.0);
        settings.ShowBackgroundOpacity = Math.Clamp(options.BackgroundOpacity, 0.0, 1.0);
        settings.ShowEffectOpacity = Math.Clamp(options.EffectOpacity, 0.0, 1.0);
        settings.ShowSpectrumStyle = options.SpectrumStyle;
        settings.ShowBlockDesktop = options.BlockDesktop;

        var index = settings.ShowPresets.FindIndex(item => item.Id == options.PresetId);
        if (index >= 0)
        {
            settings.ShowPresets[index] = settings.ShowPresets[index] with
            {
                Background = options.Background,
                ShowCover = options.ShowCover,
                ShowLyrics = options.ShowLyrics,
                ShowProgress = options.ShowProgress,
                ContentScale = settings.ShowContentScale,
                Opacity = settings.ShowOpacity,
                BackgroundOpacity = settings.ShowBackgroundOpacity
            };
        }

        _runtime.UpdateSettings(settings);
    }

    private static ShowPreset Resolve(string id, RadioSettings settings)
    {
        var custom = settings.ShowPresets.FirstOrDefault(item => item.Id == id);
        if (custom is not null) return custom;

        return ShowCatalog.BuiltIn.FirstOrDefault(item => item.Id == id) ?? ShowCatalog.Default;
    }
}
