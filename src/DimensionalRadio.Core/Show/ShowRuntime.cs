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
        var monitors = options.MonitorIndexes.Where(index => index >= 0).Distinct().Order().ToList();
        if (monitors.Count == 0) monitors.Add(0);
        settings.ShowMonitors = monitors;
        settings.ShowMonitor = monitors[0];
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
        settings.ShowVinylColor = ShowVinylColors.Normalize(options.VinylColor);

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

    /// <summary>新建一套自定义演出并写进设置，返回新套装，不负责切过去。</summary>
    public ShowPreset CreateCustom(string? name, ShowScene scene)
    {
        var settings = _runtime.Settings.Clone();
        var id = "custom-" + Guid.NewGuid().ToString("N")[..8];
        while (settings.ShowPresets.Any(item => item.Id == id) || ShowCatalog.BuiltIn.Any(item => item.Id == id))
            id = "custom-" + Guid.NewGuid().ToString("N")[..8];

        var preset = new ShowPreset(
            id,
            MakeCustomName(name, settings),
            "CUSTOM",
            "自定义版式",
            "#7FB6FF",
            ShowBackgroundSource.Glass,
            true,
            true,
            true,
            1.0,
            1.0,
            1.0,
            false,
            StageFx.None,
            StageLayout.Custom,
            scene.Clone());

        settings.ShowPresets.Add(preset);
        _runtime.UpdateSettings(settings);
        return preset;
    }

    /// <summary>编辑器自动保存时调用。只换同名套装，正在用的那套顺手同步显示参数。</summary>
    public bool UpdateCustom(ShowPreset preset)
    {
        var settings = _runtime.Settings.Clone();
        var index = settings.ShowPresets.FindIndex(item => item.Id == preset.Id);
        if (index < 0) return false;

        var updated = preset.IsBuiltIn ? preset with { IsBuiltIn = false } : preset;
        settings.ShowPresets[index] = updated;
        if (settings.ShowPresetId == updated.Id)
        {
            settings.ShowBackground = updated.Background;
            settings.ShowCover = updated.ShowCover;
            settings.ShowLyrics = updated.ShowLyrics;
            settings.ShowProgress = updated.ShowProgress;
            settings.ShowContentScale = updated.ContentScale;
            settings.ShowOpacity = updated.Opacity;
            settings.ShowBackgroundOpacity = updated.BackgroundOpacity;
        }

        _runtime.UpdateSettings(settings);
        return true;
    }

    /// <summary>删掉一套自定义演出；删的是当前套装就退回默认内置套装。</summary>
    public bool DeleteCustom(string id)
    {
        var settings = _runtime.Settings.Clone();
        var removed = settings.ShowPresets.RemoveAll(item => item.Id == id) > 0;
        if (!removed) return false;

        if (settings.ShowPresetId == id)
        {
            var preset = ShowCatalog.Default;
            settings.ShowPresetId = preset.Id;
            settings.ShowBackground = preset.Background;
            settings.ShowCover = preset.ShowCover;
            settings.ShowLyrics = preset.ShowLyrics;
            settings.ShowProgress = preset.ShowProgress;
            settings.ShowContentScale = preset.ContentScale;
            settings.ShowOpacity = preset.Opacity;
            settings.ShowBackgroundOpacity = preset.BackgroundOpacity;
        }

        _runtime.UpdateSettings(settings);
        return true;
    }

    private static string MakeCustomName(string? requested, RadioSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return requested.Trim();
        for (var index = 1; ; index++)
        {
            var name = $"自定义演出 {index}";
            if (settings.ShowPresets.All(item => !string.Equals(item.Name, name, StringComparison.Ordinal)))
                return name;
        }
    }

    private static ShowPreset Resolve(string id, RadioSettings settings)
    {
        var custom = settings.ShowPresets.FirstOrDefault(item => item.Id == id);
        if (custom is not null) return custom;

        return ShowCatalog.BuiltIn.FirstOrDefault(item => item.Id == id) ?? ShowCatalog.Default;
    }
}
