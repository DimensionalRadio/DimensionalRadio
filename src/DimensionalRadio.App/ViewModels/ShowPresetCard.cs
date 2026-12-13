using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.ViewModels;

/// <summary>演出库卡片，只放界面要显示的东西。</summary>
public sealed partial class ShowPresetCard : ObservableObject
{
    public ShowPresetCard(ShowPreset preset, bool isActive)
    {
        Id = preset.Id;
        Name = preset.Name;
        EnglishName = preset.EnglishName;
        Description = preset.Description;
        KindText = preset.IsBuiltIn ? "内置" : "自定义";
        ComponentText = BuildComponentText(preset);
        HasCover = preset.ShowCover;
        HasLyrics = preset.ShowLyrics;
        HasProgress = preset.ShowProgress;
        IsVinyl = preset.Id == "vinyl-session";
        IsClassic = preset.Layout == StageLayout.Classic;
        IsHolo = preset.Layout == StageLayout.Holo;
        IsCrime = preset.Layout == StageLayout.Crime;
        IsPop = preset.Layout == StageLayout.Pop;
        AccentBrush = BuildAccentBrush(preset.Accent);
        PreviewBrush = BuildPreviewBrush(preset.Accent);
        IsActive = isActive;
    }

    public string Id { get; }
    public string Name { get; }
    public string EnglishName { get; }
    public string Description { get; }
    public string KindText { get; }
    public string ComponentText { get; }
    public bool HasCover { get; }
    public bool HasLyrics { get; }
    public bool HasProgress { get; }
    public bool IsVinyl { get; }
    public bool IsClassic { get; }
    public bool IsHolo { get; }
    public bool IsCrime { get; }
    public bool IsPop { get; }
    public Brush AccentBrush { get; }
    public Brush PreviewBrush { get; }

    [ObservableProperty] private bool _isActive;

    private static string BuildComponentText(ShowPreset preset)
    {
        var parts = new List<string>(4);

        if (preset.Id == "vinyl-session")
        {
            if (preset.ShowCover) parts.Add("封面与唱片");
            if (preset.ShowLyrics) parts.Add("多行歌词");
            if (preset.ShowProgress) parts.Add("频谱");
        }
        else
        {
            if (preset.ShowCover) parts.Add("封面");
            if (preset.ShowLyrics) parts.Add("歌词");
            if (preset.ShowProgress) parts.Add("进度");
        }

        var fx = FxName(preset.StageFx);
        if (fx.Length > 0) parts.Add(fx);

        return parts.Count == 0 ? "仅背景" : string.Join(" · ", parts);
    }

    private static string FxName(StageFx fx) => fx switch
    {
        StageFx.Winter => "飘雪",
        StageFx.NightLyric => "星尘",
        StageFx.PvEnergetic => "机能",
        StageFx.Cyber => "赛博",
        StageFx.Pop => "网点",
        StageFx.Cinema => "电影",
        StageFx.Hysteric => "歇斯底里",
        StageFx.PopStripes => "彩条",
        StageFx.Blueprint => "蓝图",
        StageFx.Ruler => "戒尺",
        StageFx.HoloScope => "全息",
        StageFx.CrimeScene => "警戒线",
        _ => string.Empty
    };

    private static Brush BuildAccentBrush(string value)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(value);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0x7F, 0xB6, 0xFF));
        }
    }

    private static Brush BuildPreviewBrush(string value)
    {
        try
        {
            var accent = (Color)ColorConverter.ConvertFromString(value);
            var brush = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(1, 1)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0B, 0x10, 0x1B), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, accent.R, accent.G, accent.B), 1));
            brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0x10, 0x16, 0x24));
        }
    }
}
