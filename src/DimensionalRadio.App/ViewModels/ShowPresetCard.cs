using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.ViewModels;

/// <summary>自定义套装卡片缩略图里的一个小色块，坐标已经换算到 216×121.5。</summary>
public sealed class ShowThumbBlock
{
    public double Left { get; init; }
    public double Top { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double CornerRadius { get; init; }
    public Brush Fill { get; init; } = Brushes.White;
}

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
        var metaParts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(preset.Author)) metaParts.Add(preset.Author.Trim());
        if (!string.IsNullOrWhiteSpace(preset.Version))
        {
            var ver = preset.Version.Trim();
            metaParts.Add(ver.StartsWith('v') || ver.StartsWith('V') ? ver : $"v{ver}");
        }
        MetaText = string.Join(" · ", metaParts);
        HasCover = preset.ShowCover;
        HasLyrics = preset.ShowLyrics;
        HasProgress = preset.ShowProgress;
        IsVinyl = preset.Id == "vinyl-session";
        IsClassic = preset.Layout == StageLayout.Classic;
        IsHolo = preset.Layout == StageLayout.Holo;
        IsCrime = preset.Layout == StageLayout.Crime;
        IsPop = preset.Layout == StageLayout.Pop;
        IsCustom = preset.Layout == StageLayout.Custom && preset.Scene is not null;
        ThumbBlocks = IsCustom ? BuildThumbBlocks(preset.Scene!) : [];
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
    public string MetaText { get; }
    public bool HasMetaText => !string.IsNullOrWhiteSpace(MetaText);
    public bool HasCover { get; }
    public bool HasLyrics { get; }
    public bool HasProgress { get; }
    public bool IsVinyl { get; }
    public bool IsClassic { get; }
    public bool IsHolo { get; }
    public bool IsCrime { get; }
    public bool IsPop { get; }
    public bool IsCustom { get; }
    public IReadOnlyList<ShowThumbBlock> ThumbBlocks { get; }
    public Brush AccentBrush { get; }
    public Brush PreviewBrush { get; }

    [ObservableProperty] private bool _isActive;

    private static IReadOnlyList<ShowThumbBlock> BuildThumbBlocks(ShowScene scene)
    {
        const double scale = 216.0 / 1600.0;
        var blocks = new List<ShowThumbBlock>();
        foreach (var element in scene.Elements)
        {
            if (!element.IsVisible) continue;
            // 元素可以比舞台更大，缩略图先收进卡片，再算位置；否则 Clamp 的上限会变成负数直接炸掉。
            var width = Math.Min(216, Math.Max(2, element.Width * scale));
            var height = Math.Min(121.5, Math.Max(2, element.Height * scale));
            var (r, g, b, alpha) = element.Kind switch
            {
                ShowElementKind.Cover => (0x7F, 0xB6, 0xFF, 0xC8),
                ShowElementKind.Title => (0xFF, 0xFF, 0xFF, 0xB8),
                ShowElementKind.Artist => (0xFF, 0xFF, 0xFF, 0x58),
                ShowElementKind.Lyrics => (0xFF, 0xFF, 0xFF, 0x70),
                ShowElementKind.MediaText => (0xFF, 0xFF, 0xFF, 0x80),
                ShowElementKind.Progress => (0x7F, 0xB6, 0xFF, 0xD8),
                ShowElementKind.Spectrum => (0x7F, 0xB6, 0xFF, 0x68),
                ShowElementKind.ShowTitle => (0xFF, 0xFF, 0xFF, 0xB0),
                ShowElementKind.PlaybackStatus => (0xFF, 0xFF, 0xFF, 0x78),
                ShowElementKind.Text => (0xFF, 0xFF, 0xFF, 0x78),
                ShowElementKind.Clock => (0xFF, 0xFF, 0xFF, 0xC8),
                ShowElementKind.Date => (0xFF, 0xFF, 0xFF, 0x60),
                ShowElementKind.Rectangle => (0x7F, 0xB6, 0xFF, 0x70),
                ShowElementKind.Image => (0x7F, 0xB6, 0xFF, 0x9C),
                ShowElementKind.LyricsPanel => (0xFF, 0xFF, 0xFF, 0x88),
                ShowElementKind.VinylRecord => (0xF0, 0xEC, 0xF8, 0xD8),
                ShowElementKind.HoloRing => (0xB9, 0xAE, 0xFF, 0x9C),
                ShowElementKind.Glow => (0x7F, 0xB6, 0xFF, 0x42),
                ShowElementKind.WarningTape => (0xF5, 0xC8, 0x00, 0xC8),
                ShowElementKind.BrandLogo => (0x6E, 0x78, 0xFF, 0xE6),
                _ => (0xFF, 0xFF, 0xFF, 0x60)
            };
            blocks.Add(new ShowThumbBlock
            {
                Left = Math.Clamp(element.X * scale, 0, 216 - width),
                Top = Math.Clamp(element.Y * scale, 0, 121.5 - height),
                Width = width,
                Height = height,
                CornerRadius = Math.Min(height, 6) / 2,
                Fill = Frozen(new SolidColorBrush(Color.FromArgb((byte)alpha, (byte)r, (byte)g, (byte)b)))
            });
        }
        return blocks;
    }

    private static string BuildComponentText(ShowPreset preset)
    {
        if (preset.Layout == StageLayout.Custom && preset.Scene is not null)
        {
            var count = preset.Scene.Elements.Count(element => element.IsVisible);
            return count == 0 ? "自定义版式 · 空画布" : $"自定义版式 · {count} 个元素";
        }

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

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Brush BuildAccentBrush(string value)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(value);
            return Frozen(new SolidColorBrush(color));
        }
        catch
        {
            return Frozen(new SolidColorBrush(Color.FromRgb(0x7F, 0xB6, 0xFF)));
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
            return Frozen(new SolidColorBrush(Color.FromRgb(0x10, 0x16, 0x24)));
        }
    }
}